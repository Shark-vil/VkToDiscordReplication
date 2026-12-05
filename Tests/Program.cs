using System.Diagnostics;
using System.Net;
using System.Net.Sockets;
using System.Text;
using System.Text.Json;
using VkToDiscordReplication.Helpers;
using VkToDiscordReplication.Models;
using VkToDiscordReplication.Models.VKAPI.LongPollUpdate;
using VkToDiscordReplication.Module;
using VkToDiscordReplication.Service;

const string configVariable = "VKTODISCORD_CONFIG_PATH";
var directory = Directory.CreateTempSubdirectory("VkToDiscord-checks-");
string? previousConfig = Environment.GetEnvironmentVariable(configVariable);
try
{
    string config = Path.Combine(directory.FullName, "config.json");
    Environment.SetEnvironmentVariable(configVariable, config);
    await ConfigService.GetConfigAsync();
    Check(File.Exists(config), "bootstrap config");
    await File.WriteAllTextAsync(config, """
        {
            // Old configuration
            "custom_extension": true,
            "groups": [{"group_id":"42", "discord_upload_limit_mib":7, "unknown":123}, {"group_id":"43"}],
        }
        """);
    var upgraded = await ConfigService.GetConfigAsync();
    Check(upgraded.Groups[0].DiscordUploadLimitMiB == 7 && upgraded.Groups[1].DiscordUploadLimitMiB == 20,
        "preserve existing settings and add defaults per group");
    string migrated = await File.ReadAllTextAsync(config);
    using (var json = JsonDocument.Parse(migrated))
    {
        Check(json.RootElement.GetProperty("custom_extension").GetBoolean(), "preserve unknown root key");
        Check(json.RootElement.GetProperty("groups")[0].GetProperty("unknown").GetInt32() == 123, "preserve unknown group key");
        Check(json.RootElement.GetProperty("groups")[1].TryGetProperty("yt_dlp_proxy", out _), "persist new proxy setting");
    }
    await ConfigService.GetConfigAsync();
    Check(migrated == await File.ReadAllTextAsync(config), "migration is idempotent");

    using var feed = JsonDocument.Parse("""
        {"items":[{"type":"stories","owner_id":-42,"stories":[{"owner_id":-42,"id":2,"type":"photo"}]},
        {"grouped":[{"stories":[{"owner_id":-42,"id":3,"type":"video"}]}]}]}
        """);
    Check(VkApiService.ReadStories(feed.RootElement).Select(story => story.Number("id")).SequenceEqual([2L, 3L]),
        "flat and grouped stories");
    Check(!UrlHelper.IsVkMedia(new Uri("https://vk.com.evil.example/a"))
        && !UrlHelper.IsVkMedia(new Uri("https://127.0.0.1/a")), "reject unrelated media hosts");
    using (var sink = new MemoryStream())
        Check(!await HttpService.CopyLimitedAsync(new MemoryStream(new byte[5]), sink, 4, CancellationToken.None)
            && sink.Length <= 4, "stream cap without Content-Length");

    var post = JsonSerializer.Deserialize<GetLongPollUpdateItemObject>("""
        {"id":5, "owner_id":-42, "from_id":21, "copy_history":[{"id":7,"owner_id":-44,"from_id":23,
          "text":"Первая строка\nВторая строка","attachments":[
            {"type":"video","video":{"owner_id":-44,"id":8,"duration":600,
                "image":[{"url":"https://example.com/video.jpg","width":800}]}},
            {"type":"doc","doc":{"ext":"GIF","owner_id":-44,"id":9,"size":31000000}},
            {"type":"article","article":{"url":"https://vk.com/@test-title","title":"Статья с обложкой",
                "photo":{"sizes":[{"url":"https://example.com/cover.jpg","width":800}]}}}
          ]}]}
        """)!;
    var bot = new BotProfile(upgraded.Groups[0]) { GroupName = "Проверка" };
    string source = VkPostRenderer.PostUrl(post, -42);
    var renderer = new VkPostRenderer(bot, source);
    await renderer.AddPostAsync(post);
    var embed = renderer.Builder.Build("alert", []);
    string body = embed.Embeds![0].Description!;
    Check(source == "https://vk.com/wall-42_5" && body.Contains("wall-44_7"), "wall owner rather than author");
    Check(body.Contains("> Первая строка\n> Вторая строка"), "one embed with a multi-line repost quote");
    Check(body.Contains("Статья с обложкой") && embed.Embeds[0].Image?.Url == "https://example.com/cover.jpg", "article card");
    Check(renderer.Media.Count == 2 && renderer.Media.Any(media => media.IsGif), "media inside repost");

    int port;
    using (var start = new TcpListener(IPAddress.Loopback, 0))
    {
        start.Start();
        port = ((IPEndPoint)start.LocalEndpoint).Port;
    }
    using var listener = new HttpListener();
    listener.Prefixes.Add($"http://127.0.0.1:{port}/");
    listener.Start();
    bot.Config.DiscordWebhook = $"http://127.0.0.1:{port}/hook?thread_id=55&wait=false";

    var publish = DiscordService.PublishPostAsync(bot, post);
    string first = await AcceptAsync(listener, 413, "multipart/form-data");
    Check(first.Contains("attachment://preview-1.png") && first.Contains("attachment://preview-2.png"),
        "video and GIF placeholders when duration or size exceeds limit");
    string fallback = await AcceptAsync(listener, 200, "application/json");
    Check(await publish && fallback.Contains("video-44_8") && fallback.Contains("doc-44_9"),
        "rejected upload preserves the post and canonical source links");

    var retry = DiscordService.SendWebhookAsync(bot, embed, []);
    await AcceptAsync(listener, 429, "application/json", """{"retry_after":0.01}""");
    await AcceptAsync(listener, 200, "application/json");
    Check(await retry == null, "retry 429");

    var bad = DiscordService.SendWebhookAsync(bot, embed, []);
    await AcceptAsync(listener, 400, "application/json");
    Check(await bad == HttpStatusCode.BadRequest, "a rejected Discord message is not a success");

    await CheckStoryPollingAsync(bot, listener, directory.FullName);

    if (args.Contains("--media"))
    {
        string media = Path.Combine(directory.FullName, "sample.mp4");
        using var ffmpeg = Process.Start(new ProcessStartInfo("ffmpeg",
            $"-nostdin -loglevel error -f lavfi -i color=blue:s=320x240:d=1 -c:v libx264 -pix_fmt yuv420p \"{media}\"")
            { UseShellExecute = false })!;
        await ffmpeg.WaitForExitAsync();
        Check(ffmpeg.ExitCode == 0, "generate a local MP4 fixture");
        var service = new MediaService(directory.FullName, bot.Config);
        string? preview = await service.PreviewAsync(renderer.Media[0], null, media);
        Check(preview != null && MediaService.PhotoExtension(preview) == ".jpg", "generate a real Play-overlay preview");
    }

    Console.WriteLine("Replication checks passed.");
}
finally
{
    Environment.SetEnvironmentVariable(configVariable, previousConfig);
    directory.Delete(recursive: true);
}

static void Check(bool success, string name)
{
    if (!success)
        throw new InvalidOperationException("Failed: " + name);
}

static async Task CheckStoryPollingAsync(BotProfile bot, HttpListener listener, string stateDirectory)
{
    using var feed = JsonDocument.Parse("""
        [
          {"owner_id":-42,"id":1,"clickable_stickers":{"clickable_stickers":[{"type":"post","post_owner_id":-42,"post_id":100}]}},
          {"owner_id":-42,"id":2,"clickable_stickers":{"clickable_stickers":[{"type":"post","post_owner_id":-42,"post_id":101}]}},
          {"owner_id":-42,"id":3,"clickable_stickers":{"clickable_stickers":[{"type":"post","post_owner_id":-44,"post_id":100}]}},
          {"owner_id":-42,"id":4,"link":{"url":"https://vk.com/wall-42_100","text":"Ссылка"}}
        ]
        """);
    var clock = new TestClock();
    int fetches = 0;
    var stories = new StoryService(bot.Config.DiscordWebhook, clock, _ =>
    {
        fetches++;
        return Task.FromResult<IReadOnlyList<JsonElement>>(feed.RootElement.Items().ToArray());
    });

    clock.Advance(TimeSpan.FromSeconds(299));
    await stories.CheckIfDueAsync(bot, 42);
    Check(fetches == 0, "wait five minutes before the first story check");

    var post = new GetLongPollUpdateItemObject { Id = 100, FromId = 19, Text = "A confirmed wall post" };
    var publishing = stories.PublishWallPostAsync(bot, 42, post);
    clock.Advance(TimeSpan.FromSeconds(1));
    var dueWhilePublishing = stories.CheckIfDueAsync(bot, 42);
    await AcceptAsync(listener, 200, "application/json");
    Check(await publishing, "confirm wall post in Discord");
    await dueWhilePublishing;
    Check(fetches == 0, "an in-flight post blocks polling and confirmation resets the timer");

    clock.Advance(TimeSpan.FromSeconds(299));
    var rejected = stories.PublishWallPostAsync(bot, 42, new() { Id = 101, Text = "A rejected wall post" });
    await AcceptAsync(listener, 400, "application/json");
    Check(!await rejected, "a rejected post stays out of delivery history");
    await stories.CheckIfDueAsync(bot, 42);
    Check(fetches == 0, "wait five full minutes after a confirmed wall post");

    clock.Advance(TimeSpan.FromSeconds(1));
    var poll = stories.CheckIfDueAsync(bot, 42);
    foreach (int id in new[] { 2, 3, 4 })
    {
        string payload = await AcceptAsync(listener, 200, "application/json");
        Check(payload.Contains($"story-42_{id}"), "keep unknown posts, different owners, and ordinary links");
    }
    await poll.WaitAsync(TimeSpan.FromSeconds(5));
    Check(fetches == 1, "poll when the idle period expires");
    var ledger = Directory.EnumerateFiles(stateDirectory, "wall-posts-*.txt").Single();
    Check((await File.ReadAllLinesAsync(ledger)).Where(line => line.Length > 0).SequenceEqual(["-42_100;"]),
        "persist exact confirmed post identity");

    clock.Advance(TimeSpan.FromSeconds(299));
    await stories.CheckIfDueAsync(bot, 42);
    Check(fetches == 1, "leave at least five minutes between story requests");
    clock.Advance(TimeSpan.FromSeconds(1));
    await stories.CheckIfDueAsync(bot, 42);
    Check(fetches == 2, "resume polling after five minutes");

    using var afterRestart = JsonDocument.Parse("""
        [{"owner_id":-42,"id":5,"clickable_stickers":{"clickable_stickers":[{"type":"post","post_owner_id":-42,"post_id":100}]}}]
        """);
    var restarted = new StoryService(bot.Config.DiscordWebhook, clock, _ =>
        Task.FromResult<IReadOnlyList<JsonElement>>(afterRestart.RootElement.Items().ToArray()));
    clock.Advance(TimeSpan.FromMinutes(5));
    await restarted.CheckIfDueAsync(bot, 42).WaitAsync(TimeSpan.FromSeconds(5));
    var storyState = Directory.EnumerateFiles(stateDirectory, "stories-*.json").Single();
    using var saved = JsonDocument.Parse(await File.ReadAllTextAsync(storyState));
    Check(saved.RootElement.TryGetProperty("5", out _), "skip stories referencing posts confirmed before restart");
}

static async Task<string> AcceptAsync(HttpListener listener, int status, string type, string response = "{}")
{
    var context = await listener.GetContextAsync().WaitAsync(TimeSpan.FromSeconds(15));
    Check(context.Request.ContentType?.StartsWith(type, StringComparison.Ordinal) == true, "correct webhook content type");
    Check(context.Request.QueryString.GetValues("wait")?.SequenceEqual(["true"]) == true
        && context.Request.QueryString["thread_id"] == "55", "request confirmation while preserving the thread");
    using var reader = new StreamReader(context.Request.InputStream, Encoding.UTF8);
    string request = await reader.ReadToEndAsync();
    context.Response.StatusCode = status;
    byte[] bytes = Encoding.UTF8.GetBytes(response);
    context.Response.ContentLength64 = bytes.Length;
    await context.Response.OutputStream.WriteAsync(bytes);
    context.Response.Close();
    return request;
}

sealed class TestClock : TimeProvider
{
    private long _ticks;
    public override long TimestampFrequency => TimeSpan.TicksPerSecond;
    public override long GetTimestamp() => _ticks;
    public override DateTimeOffset GetUtcNow() => DateTimeOffset.UnixEpoch.AddTicks(_ticks);
    internal void Advance(TimeSpan duration) => _ticks += duration.Ticks;
}
