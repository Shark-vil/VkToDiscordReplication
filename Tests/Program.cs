using System.Diagnostics;
using System.Net;
using System.Net.Sockets;
using System.Text;
using System.Text.Json;
using VkToDiscordReplication.Models.Config;
using VkToDiscordReplication.Helpers;
using VkToDiscordReplication.Models;
using VkToDiscordReplication.Models.VKAPI.LongPollServer;
using VkToDiscordReplication.Models.VKAPI.LongPollUpdate;
using VkToDiscordReplication.Module;
using VkToDiscordReplication.Service;

const string configVariable = "VKTODISCORD_CONFIG_PATH";
var directory = Directory.CreateTempSubdirectory("VkToDiscord-checks-");
string? previousConfig = Environment.GetEnvironmentVariable(configVariable);
try
{
    var wallState = new VkWallPollingService.State { StartedAt = 100, Delivered = [20] };
    wallState = JsonSerializer.Deserialize<VkWallPollingService.State>(JsonSerializer.Serialize(wallState))!;
    using var wallPosts = JsonDocument.Parse("""
        [{"id":30,"date":99},{"id":20,"date":101},{"id":10,"date":102},{"id":0,"date":103}]
        """);
    Check(wallPosts.RootElement.EnumerateArray().Where(post => VkWallPollingService.ShouldPublish(post, wallState))
        .Select(post => post.Number("id")).SequenceEqual([10L]),
        "wall polling skips old and persisted delivered posts but accepts newly published scheduled posts with lower IDs");
    var alertTags = new Dictionary<string, AlertTag>
    {
        ["e"] = new() { Placeholder = "everyone", Text = "@everyone" }
    };
    Check(AlertTextHelper.Render(" {{everyone}} post {{missing}} ", alertTags, ["hello #E!"]) == "@everyone post",
        "tag enables alert placeholder");
    Check(AlertTextHelper.Render(" {{everyone}} post ", alertTags, ["#example"]) == "post",
        "partial tag does not enable alert");
    Check(AlertTextHelper.Render(" {everyone} {missing} post ", alertTags, ["hello #e"]) == "@everyone  post",
        "single-brace placeholders support matching and missing tags");
    Check(AlertTextHelper.Render(" {everyone} post ", alertTags, ["no tag"]) == "post",
        "single-brace placeholder is removed without a tag");
    string config = Path.Combine(directory.FullName, "config.json");
    Environment.SetEnvironmentVariable(configVariable, config);
    await ConfigService.GetConfigAsync();
    using (var json = JsonDocument.Parse(await File.ReadAllTextAsync(config)))
        Check(json.RootElement.GetProperty("vk").GetArrayLength() == 1
            && !json.RootElement.TryGetProperty("groups", out _), "bootstrap config with canonical VK key");
    await File.WriteAllTextAsync(config, """
        {
            // Old configuration
            "custom_extension": true,
            "groups": [{"group_id":"42", "discord_upload_limit_mib":7, "unknown":123}, {"group_id":"43"}],
        }
        """);
    var upgraded = await ConfigService.GetConfigAsync();
    Check(upgraded.Telegram.Length == 0, "existing VK configuration needs no Telegram settings");
    Check(upgraded.Vk[0].DiscordUploadLimitMiB == 7 && upgraded.Vk[1].DiscordUploadLimitMiB == 20,
        "preserve existing settings and add defaults per group");
    string migrated = await File.ReadAllTextAsync(config);
    using (var json = JsonDocument.Parse(migrated))
    {
        Check(json.RootElement.GetProperty("custom_extension").GetBoolean(), "preserve unknown root key");
        Check(json.RootElement.GetProperty("groups")[0].GetProperty("unknown").GetInt32() == 123, "preserve unknown group key");
        Check(json.RootElement.GetProperty("groups")[1].TryGetProperty("yt_dlp_proxy", out _), "persist new proxy setting");
        Check(!json.RootElement.TryGetProperty("vk", out _), "preserve legacy config layout");
    }
    await ConfigService.GetConfigAsync();
    Check(migrated == await File.ReadAllTextAsync(config), "migration is idempotent");

    await File.WriteAllTextAsync(config, """{"vk":[{"group_id":"42"}]}""");
    var canonical = await ConfigService.GetConfigAsync();
    Check(canonical.Vk.Single().GroupId == "42" && canonical.Vk.Single().DiscordUploadLimitMiB == 20,
        "read the canonical VK key with defaults");

    await File.WriteAllTextAsync(config, """{"groups":[{"group_id":"42"}],"vk":[]}""");
    Check((await ConfigService.GetConfigAsync()).Vk.Length == 0, "an explicit empty VK array takes precedence");

    await File.WriteAllTextAsync(config, """
        {"telegram":[{"bot_token":"123:test", "channel":"@example", "discord_webhook":"https://example.com/hook"}]}
        """);
    var telegramOnly = await ConfigService.GetConfigAsync();
    Check(telegramOnly.Vk.Length == 0 && telegramOnly.Telegram.Single().DiscordUploadLimitMiB == 20,
        "Telegram-only configuration with default upload limit");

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
    var bot = new BotProfile(upgraded.Vk[0]) { GroupName = "Проверка" };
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

    var publish = VkPostPublisher.PublishPostAsync(bot, post);
    string first = await AcceptAsync(listener, 413, "multipart/form-data");
    Check(first.Contains("attachment://preview-1.png") && first.Contains("attachment://preview-2.png"),
        "video and GIF placeholders when duration or size exceeds limit");
    string fallback = await AcceptAsync(listener, 200, "application/json");
    Check(await publish && fallback.Contains("video-44_8") && fallback.Contains("doc-44_9"),
        "rejected upload preserves the post and canonical source links");

    var retry = DiscordService.SendWebhookAsync(bot.Config.DiscordWebhook, bot.IdFromLog, embed, []);
    await AcceptAsync(listener, 429, "application/json", """{"retry_after":0.01}""");
    await AcceptAsync(listener, 200, "application/json");
    Check(await retry == null, "retry 429");

    var bad = DiscordService.SendWebhookAsync(bot.Config.DiscordWebhook, bot.IdFromLog, embed, []);
    await AcceptAsync(listener, 400, "application/json");
    Check(await bad == HttpStatusCode.BadRequest, "a rejected Discord message is not a success");

    var disconnected = DiscordService.SendWebhookAsync(bot.Config.DiscordWebhook, bot.IdFromLog, embed, []);
    var interrupted = await listener.GetContextAsync().WaitAsync(TimeSpan.FromSeconds(5));
    using (var reader = new StreamReader(interrupted.Request.InputStream))
        await reader.ReadToEndAsync();
    interrupted.Response.StatusCode = 200;
    interrupted.Response.ContentLength64 = 100;
    await interrupted.Response.OutputStream.WriteAsync(new byte[] { 123 });
    interrupted.Response.Abort();
    await AcceptAsync(listener, 200, "application/json");
    Check(await disconnected == null, "retry a disconnected webhook request as the old VK publisher did");

    await CheckStoryPollingAsync(bot, listener, directory.FullName);
    await CheckVkLongPollAsync(listener, bot.Config.DiscordWebhook);
    await CheckTelegramAsync(listener, telegramOnly.Telegram.Single(), bot.Config.DiscordWebhook, directory.FullName);

    if (args.Contains("--media"))
    {
        string media = Path.Combine(directory.FullName, "sample.mp4");
        using var ffmpeg = Process.Start(new ProcessStartInfo("ffmpeg",
            $"-nostdin -loglevel error -f lavfi -i color=blue:s=320x240:d=1 -c:v libx264 -pix_fmt yuv420p \"{media}\"")
            { UseShellExecute = false })!;
        await ffmpeg.WaitForExitAsync();
        Check(ffmpeg.ExitCode == 0, "generate a local MP4 fixture");
        var service = new VkMediaService(directory.FullName, bot.Config);
        string? preview = await service.PreviewAsync(renderer.Media[0], null, media);
        Check(preview != null && VkMediaService.PhotoExtension(preview) == ".jpg", "generate a real Play-overlay preview");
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
    var stories = new VkStoryService(bot.Config.DiscordWebhook, clock, _ =>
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
    var restarted = new VkStoryService(bot.Config.DiscordWebhook, clock, _ =>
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

static async Task CheckVkLongPollAsync(HttpListener listener, string webhook)
{
    using var settings = JsonDocument.Parse("""
        {"response":{"is_enabled":true,"api_version":"5.150","events":{"wall_post_new":0}}}
        """);
    int sessions = 0;
    var service = new VkReplicationService(_ => Task.FromResult(new GetLongPollServerItem
    {
        Server = listener.Prefixes.Single() + "vk",
        Key = (++sessions).ToString(),
        Ts = (sessions * 100).ToString()
    }), _ => Task.FromResult(settings.RootElement));
    var run = service.RunAsync(new AppConfigDataItem
    {
        GroupId = "42",
        AccessToken = "test",
        CustomName = "VK test",
        CustomAvatar = "https://example.com/avatar.png",
        DiscordWebhook = webhook
    });

    await PollAsync("1", "100", """{"ts":"101","updates":[]}""");
    await PollAsync("1", "101", """{"failed":2}""");
    await PollAsync("2", "101", """
        {"ts":"102","updates":[
          {"type":"wall_post_new","object":{"id":43,"owner_id":-42,"text":"Post queued during key renewal"}}
        ]}
        """);
    string post = await AcceptAsync(listener, 200, "application/json");
    Check(post.Contains("wall-42_43") && post.Contains("Post queued during key renewal"),
        "publish the queued wall post after key renewal");
    await PollAsync("2", "102", """{"failed":3}""");
    await PollAsync("3", "300", """{"failed":1,"ts":"301"}""");
    await PollAsync("3", "301", """{"failed":4}""");
    await run.WaitAsync(TimeSpan.FromSeconds(5));

    async Task PollAsync(string key, string ts, string response)
    {
        var context = await listener.GetContextAsync().WaitAsync(TimeSpan.FromSeconds(5));
        var query = context.Request.QueryString;
        Check(context.Request.Url?.AbsolutePath == "/vk" && query["act"] == "a_check"
            && query["key"] == key && query["ts"] == ts && query["version"] == "3",
            $"Long Poll requests key {key} with cursor {ts}");
        byte[] bytes = Encoding.UTF8.GetBytes(response);
        context.Response.ContentLength64 = bytes.Length;
        await context.Response.OutputStream.WriteAsync(bytes);
        context.Response.Close();
    }
}

static async Task CheckTelegramAsync(HttpListener listener, TelegramLinkConfig link, string webhook, string stateDirectory)
{
    link.DiscordWebhook = webhook;
    using var cancellation = new CancellationTokenSource(TimeSpan.FromSeconds(15));
    var ready = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
    long date = DateTimeOffset.UtcNow.ToUnixTimeSeconds() + 60;
    const string chat = """{"id":-1001234567890,"title":"Source channel","type":"channel"}""";
    int downloads = 0, polls = 0;
    using var client = new HttpClient(new TelegramTestHandler(async (request, token) =>
    {
        var uri = request.RequestUri!;
        Check(uri.Host == "api.telegram.org", "Telegram requests stay on the API host");
        if (uri.AbsolutePath.StartsWith("/file/", StringComparison.Ordinal))
        {
            downloads++;
            return new HttpResponseMessage(HttpStatusCode.OK) { Content = new ByteArrayContent([1, 2, 3]) };
        }

        using var args = JsonDocument.Parse(await request.Content!.ReadAsStringAsync(token));
        if (uri.AbsolutePath.EndsWith("/getChat", StringComparison.Ordinal))
        {
            Check(args.RootElement.String("chat_id") == "@example", "resolve a configured Telegram channel");
            return TelegramResponse(chat);
        }
        if (uri.AbsolutePath.EndsWith("/getFile", StringComparison.Ordinal))
        {
            string? id = args.RootElement.String("file_id");
            Check(id is "photo" or "document", "download only eligible files");
            return TelegramResponse($$$"""{"file_path":"media/{{{id}}}","file_size":3}""");
        }

        Check(args.RootElement.Get("allowed_updates").Items().Single().GetString() == "channel_post",
            "subscribe to new channel posts only");
        long offset = args.RootElement.Number("offset");
        switch (++polls)
        {
            case 1:
                Check(offset == 0 && args.RootElement.Number("timeout") == 30, "first Telegram long poll");
                return TelegramResponse($$$"""
                    [
                      {"update_id":10,"channel_post":{"date":1,"message_id":1,"chat":{{{chat}}},"text":"Old post"}},
                      {"update_id":11,"edited_channel_post":{"date":{{{date}}},"message_id":2,"chat":{{{chat}}},"text":"Edited post"}},
                      {"update_id":12,"channel_post":{"date":{{{date}}},"message_id":3,"chat":{"id":-100987},"text":"Other channel"}},
                      {"update_id":13,"channel_post":{"date":{{{date}}},"message_id":4,"chat":{{{chat}}},"media_group_id":"album",
                        "caption":"🙂 Read","caption_entities":[{"offset":3,"length":4,"type":"text_link","url":"https://example.com/link"}],
                        "photo":[{"file_id":"too-large","width":900,"file_size":22000000},{"file_id":"photo","width":400,"file_size":3}]}},
                      {"update_id":14,"channel_post":{"date":{{{date}}},"message_id":5,"chat":{{{chat}}},"text":"Protected",
                        "has_protected_content":true}}
                    ]
                    """);
            case 2:
                Check(offset == 15 && args.RootElement.Number("timeout") == 1, "look for the rest of the album");
                return TelegramResponse($$$"""
                    [
                      {"update_id":15,"channel_post":{"date":{{{date}}},"message_id":6,"chat":{{{chat}}},"media_group_id":"album",
                        "document":{"file_id":"document","file_name":"report.pdf","file_size":3} }},
                      {"update_id":16,"channel_post":{"date":{{{date}}},"message_id":9,"chat":{{{chat}}},"media_group_id":"album",
                        "photo":[{"file_id":"photo","width":400,"file_size":3}] }},
                      {"update_id":17,"channel_post":{"date":{{{date}}},"message_id":10,"chat":{{{chat}}},"media_group_id":"album",
                        "photo":[{"file_id":"photo","width":400,"file_size":3}],"has_media_spoiler":true }},
                      {"update_id":18,"channel_post":{"date":{{{date}}},"message_id":7,"chat":{{{chat}}},
                        "poll":{"question":"Choose","options":[{"text":"First"},{"text":"Second"}]} }},
                      {"update_id":19,"channel_post":{"date":{{{date}}},"message_id":8,"chat":{{{chat}}},
                        "video":{"file_id":"oversize","file_size":30000000} }}
                    ]
                    """);
            case 3:
                Check(offset == 20, "acknowledge only the durably queued updates");
                var stateFile = Directory.EnumerateFiles(stateDirectory, "telegram-*.json").Single();
                using (var saved = JsonDocument.Parse(await File.ReadAllTextAsync(stateFile, token)))
                    Check(saved.RootElement.Get("Pending").Items().Count() == 6, "persist album and standalone posts before acknowledgment");
                return TelegramResponse("[]");
            default:
                Check(offset == 0, "clear the acknowledged offset during idle polling");
                ready.TrySetResult();
                await Task.Delay(Timeout.InfiniteTimeSpan, token);
                throw new InvalidOperationException();
        }
    }));

    var service = new TelegramReplicationService(link, new TelegramApiService(link.BotToken, client), 123);
    var run = service.RunAsync(cancellation.Token);
    string album = await AcceptAsync(listener, 413, "multipart/form-data");
    Check(album.Contains("telegram-2-report.pdf") && album.Contains("SPOILER_telegram-4.jpg"),
        "upload the document and spoiler photo as regular attachments");
    using (var payload = JsonDocument.Parse(album.Split('\n').Single(line => line.StartsWith("{\"content\":", StringComparison.Ordinal))))
    {
        var embeds = payload.RootElement.GetProperty("embeds");
        Check(embeds.GetArrayLength() == 2 && embeds[0].Get("image").String("url") == "attachment://telegram-1.jpg"
            && embeds[1].Get("image").String("url") == "attachment://telegram-3.jpg",
            "put the first photo inside the caption embed and show the next photo in the same message");
        Check(embeds[0].String("description")!.Contains("[Read](https://example.com/link)")
            && embeds[0].String("url") == "https://t.me/c/1234567890/4",
            "preserve links and caption with a private-post URL");
    }

    string fallback = await AcceptAsync(listener, 200, "application/json");
    Check(fallback.Contains("https://t.me/c/1234567890/4") && fallback.Contains("[Read](https://example.com/link)")
        && !fallback.Contains("attachment://"), "upload rejection preserves the caption and source link without broken images");
    string poll = await AcceptAsync(listener, 200, "application/json");
    Check(poll.Contains("Choose") && poll.Contains("First") && poll.Contains("Second"), "publish Telegram poll as text");
    string video = await AcceptAsync(listener, 400, "application/json");
    Check(video.Contains("https://t.me/c/1234567890/8") && downloads == 4, "oversize files use source links only");
    cancellation.Cancel();
    await run;

    using var afterRestart = new CancellationTokenSource(TimeSpan.FromSeconds(15));
    var restarted = new TelegramReplicationService(link, new TelegramApiService(link.BotToken, client), 123);
    var resumed = restarted.RunAsync(afterRestart.Token);
    string replayed = await AcceptAsync(listener, 200, "application/json");
    Check(replayed.Contains("https://t.me/c/1234567890/8"), "restart retries the failed post and skips delivered posts");
    await ready.Task.WaitAsync(afterRestart.Token);
    afterRestart.Cancel();
    await resumed;
}

static HttpResponseMessage TelegramResponse(string result) => new(HttpStatusCode.OK)
{
    Content = new StringContent("{\"ok\":true,\"result\":" + result + "}", Encoding.UTF8, "application/json")
};

sealed class TelegramTestHandler(Func<HttpRequestMessage, CancellationToken, Task<HttpResponseMessage>> send) : HttpMessageHandler
{
    protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken) =>
        send(request, cancellationToken);
}

sealed class TestClock : TimeProvider
{
    private long _ticks;
    public override long TimestampFrequency => TimeSpan.TicksPerSecond;
    public override long GetTimestamp() => _ticks;
    public override DateTimeOffset GetUtcNow() => DateTimeOffset.UnixEpoch.AddTicks(_ticks);
    internal void Advance(TimeSpan duration) => _ticks += duration.Ticks;
}
