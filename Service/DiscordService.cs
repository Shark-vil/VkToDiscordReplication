using System.Net;
using System.Net.Http.Headers;
using System.Text;
using System.Text.Json;
using System.Text.Json.Serialization;
using Microsoft.Extensions.Logging;
using VkToDiscordReplication.Helpers;
using VkToDiscordReplication.Models;
using VkToDiscordReplication.Models.Discord;
using VkToDiscordReplication.Models.VKAPI.LongPollUpdate;
using VkToDiscordReplication.Module;

namespace VkToDiscordReplication.Service;

internal static class DiscordService
{
    private static readonly ILogger Logger = LoggerService.GetLogger(nameof(DiscordService));
    private static readonly JsonSerializerOptions JsonOptions = new() { DefaultIgnoreCondition = JsonIgnoreCondition.WhenWritingNull };

    private sealed record PreparedMedia(VkMedia Media, string? File, string? Thumbnail, string? Preview);
    internal sealed record Upload(string Path, string Name);

    internal static async Task<bool> PublishPostAsync(BotProfile bot, GetLongPollUpdateItemObject post)
    {
        string url = VkPostRenderer.PostUrl(post, -long.Parse(bot.Config.GroupId));
        var renderer = new VkPostRenderer(bot, url);
        await renderer.AddPostAsync(post);
        return await PublishAsync(bot, renderer, bot.Config.AlertText ?? "");
    }

    internal static async Task<bool> PublishStoryAsync(BotProfile bot, JsonElement story)
    {
        var renderer = new VkPostRenderer(bot, VkPostRenderer.StoryUrl(story));
        await renderer.AddStoryAsync(story);
        return await PublishAsync(bot, renderer, "");
    }

    private static async Task<bool> PublishAsync(BotProfile bot, VkPostRenderer renderer, string alert)
    {
        if (renderer.Media.Count == 0)
            return await SendWebhookAsync(bot, renderer.Builder.Build(alert, []), []) is null;

        DirectoryInfo? temp = null;
        try
        {
            temp = Directory.CreateTempSubdirectory("VkToDiscord-");
            var service = new MediaService(temp.FullName, bot.Config);
            var prepared = new List<PreparedMedia>();
            using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(75));
            long available = MediaService.RequestFileBudget - 2 * 1024 * 1024;
            // shortcut: the first nine media get previews, remaining items retain their source links.
            foreach (var media in renderer.Media.Take(9))
            {
                var (file, thumbnail) = await service.DownloadAsync(media, available, timeout.Token);
                if (file != null)
                    available -= new FileInfo(file).Length;
                string? preview = file == null && !media.IsPhoto
                    ? await service.PreviewAsync(media, thumbnail, null) : null;
                prepared.Add(new PreparedMedia(media, file, thumbnail, preview));
            }

            var (embed, files) = RenderMedia(renderer, alert, prepared, previewsOnly: false);
            var status = await SendWebhookAsync(bot, embed, files);
            if (IsUploadRejection(status) && prepared.Any(item => item.File != null))
            {
                for (int i = 0; i < prepared.Count; i++)
                {
                    var item = prepared[i];
                    if (item.File != null && !item.Media.IsPhoto)
                        prepared[i] = item with { Preview = await service.PreviewAsync(item.Media, item.Thumbnail, item.File) };
                }
                (embed, files) = RenderMedia(renderer, alert, prepared, previewsOnly: true);
                status = await SendWebhookAsync(bot, embed, files);
            }

            if (IsUploadRejection(status) && files.Count != 0)
                status = await SendWebhookAsync(bot, renderer.Builder.Build(alert, []), []);

            return status is null;
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            Logger.LogWarning("[{Group}] Media preparation failed ({Error})", bot.IdFromLog, ex.GetType().Name);
            return await SendWebhookAsync(bot, renderer.Builder.Build(alert, []), []) is null;
        }
        finally
        {
            try { temp?.Delete(recursive: true); }
            catch (IOException) { Logger.LogWarning("Temporary media could not be removed"); }
            catch (UnauthorizedAccessException) { Logger.LogWarning("Temporary media could not be removed"); }
        }
    }

    private static (DiscordEmbed, List<Upload>) RenderMedia(VkPostRenderer renderer, string alert,
        IReadOnlyList<PreparedMedia> prepared, bool previewsOnly)
    {
        var embeds = new List<DiscordEmbedItem>();
        var uploads = new List<Upload>();
        long remaining = MediaService.RequestFileBudget - 512 * 1024;
        if (!previewsOnly)
            remaining -= prepared.Where(item => item.File != null).Sum(item => new FileInfo(item.File!).Length);
        for (int i = 0; i < prepared.Count; i++)
        {
            var item = prepared[i];
            string? image = null;
            if (!previewsOnly && item.File != null)
            {
                string prefix = item.Media.IsPhoto ? "story" : item.Media.IsGif ? "animation" : "video";
                string extension = item.Media.IsPhoto ? MediaService.PhotoExtension(item.File)! : Path.GetExtension(item.File);
                var upload = new Upload(item.File, $"{prefix}-{i + 1}{extension}");
                uploads.Add(upload);
                if (item.Media.IsPhoto)
                    image = "attachment://" + upload.Name;
            }
            else if (item.Media.IsPhoto)
            {
                image = item.Thumbnail;
            }
            else if (item.Preview is { } preview)
            {
                var upload = uploads.Find(file => file.Path == preview);
                if (upload == null && uploads.Count < MediaService.MaxFiles)
                {
                    long bytes = new FileInfo(preview).Length;
                    if (bytes <= remaining)
                    {
                        upload = new Upload(preview, $"preview-{i + 1}{Path.GetExtension(preview)}");
                        uploads.Add(upload);
                        remaining -= bytes;
                    }
                }
                if (upload != null)
                    image = "attachment://" + upload.Name;
            }

            if (image != null)
                embeds.Add(new DiscordEmbedItem
                {
                    Title = item.Media.Label + " · открыть в VK",
                    Url = item.Media.Url,
                    Image = new DiscordEmbedImage { Url = image }
                });
        }
        return (renderer.Builder.Build(alert, embeds), uploads);
    }

    private static bool IsUploadRejection(HttpStatusCode? status) => status is
        HttpStatusCode.BadRequest or HttpStatusCode.RequestEntityTooLarge or HttpStatusCode.UnsupportedMediaType or HttpStatusCode.UnprocessableEntity;

    // A null status means Discord confirmed the message; zero is a request without a response.
    internal static async Task<HttpStatusCode?> SendWebhookAsync(BotProfile bot, DiscordEmbed embed, IReadOnlyList<Upload> files)
    {
        string url = UrlHelper.SetQueryFromUrl(bot.Config.DiscordWebhook, new() { { "wait", "true" } });
        HttpStatusCode status = 0;
        for (int attempt = 0; attempt < 3; attempt++)
        {
            try
            {
                using var content = BuildContent(embed, files);
                using var response = await HttpService.PostAsync(url, content);
                if (response.IsSuccessStatusCode)
                    return null;

                status = response.StatusCode;
                if (attempt == 2)
                    break;
                if (status == HttpStatusCode.TooManyRequests)
                {
                    TimeSpan delay = await RetryDelayAsync(response);
                    if (delay > TimeSpan.FromMinutes(1))
                        break;
                    await Task.Delay(delay > TimeSpan.Zero ? delay : TimeSpan.FromSeconds(1));
                }
                else if ((int)status >= 500)
                    await Task.Delay(TimeSpan.FromSeconds(attempt + 1));
                else
                    break;
            }
            catch (Exception ex) when (ex is HttpRequestException or OperationCanceledException or IOException)
            {
                Logger.LogWarning("[{Group}] Discord request failed ({Error})", bot.IdFromLog, ex.GetType().Name);
                return (HttpStatusCode)0;
            }
        }
        Logger.LogWarning("[{Group}] Discord rejected the message (HTTP {Status})", bot.IdFromLog, (int)status);
        return status;
    }

    private static async Task<TimeSpan> RetryDelayAsync(HttpResponseMessage response)
    {
        if (response.Headers.RetryAfter?.Delta is { } delta)
            return delta;
        if (response.Headers.RetryAfter?.Date is { } date)
            return date - DateTimeOffset.UtcNow;

        try
        {
            using var json = JsonDocument.Parse(await response.Content.ReadAsStringAsync());
            if (json.RootElement.Get("retry_after") is { ValueKind: JsonValueKind.Number } retry
                && retry.TryGetDouble(out double seconds) && double.IsFinite(seconds))
                return TimeSpan.FromSeconds(Math.Clamp(seconds, 0, 61));
        }
        catch (JsonException) { }
        return TimeSpan.FromSeconds(2);
    }

    private static HttpContent BuildContent(DiscordEmbed embed, IReadOnlyList<Upload> files)
    {
        if (files.Count == 0)
            return new StringContent(JsonSerializer.Serialize(embed, JsonOptions), Encoding.UTF8, "application/json");

        var multipart = new MultipartFormDataContent();
        try
        {
            var payload = new
            {
                content = embed.Content,
                embeds = embed.Embeds,
                attachments = files.Select((file, i) => new { id = i, filename = file.Name })
            };
            multipart.Add(new StringContent(JsonSerializer.Serialize(payload, JsonOptions), Encoding.UTF8, "application/json"), "payload_json");
            for (int i = 0; i < files.Count; i++)
            {
                var file = files[i];
                var content = new StreamContent(File.OpenRead(file.Path));
                content.Headers.ContentType = new MediaTypeHeaderValue(Path.GetExtension(file.Name) switch
                {
                    ".mp4" => "video/mp4",
                    ".webm" => "video/webm",
                    ".gif" => "image/gif",
                    ".png" => "image/png",
                    ".webp" => "image/webp",
                    _ => "image/jpeg"
                });
                multipart.Add(content, $"files[{i}]", file.Name);
            }
            return multipart;
        }
        catch
        {
            multipart.Dispose();
            throw;
        }
    }
}
