using System.Net;
using System.Net.Http.Headers;
using System.Text;
using System.Text.Json;
using System.Text.Json.Serialization;
using Microsoft.Extensions.Logging;
using VkToDiscordReplication.Helpers;
using VkToDiscordReplication.Models.Discord;

namespace VkToDiscordReplication.Service;

internal static class DiscordService
{
    private static readonly ILogger Logger = LoggerService.GetLogger(nameof(DiscordService));
    private static readonly JsonSerializerOptions JsonOptions = new() { DefaultIgnoreCondition = JsonIgnoreCondition.WhenWritingNull };

    internal const long RequestFileBudget = 24 * 1024 * 1024;
    internal const int MaxFiles = 10;
    internal sealed record Upload(string Path, string Name);

    internal static long FileLimit(int limitMiB) => Math.Clamp(limitMiB, 1, 24) * 1024L * 1024L;

    internal static bool IsUploadRejection(HttpStatusCode? status) => status is
        HttpStatusCode.BadRequest or HttpStatusCode.RequestEntityTooLarge or HttpStatusCode.UnsupportedMediaType or HttpStatusCode.UnprocessableEntity;

    // A null status means Discord confirmed the message; zero is a request without a response.
    internal static async Task<HttpStatusCode?> SendWebhookAsync(string webhook, string source,
        DiscordEmbed embed, IReadOnlyList<Upload> files)
    {
        string url = UrlHelper.SetQueryFromUrl(webhook, new() { { "wait", "true" } });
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
                Logger.LogWarning("[{Source}] Discord request failed ({Error})", source, ex.GetType().Name);
                status = 0;
                if (attempt < 2)
                    await Task.Delay(TimeSpan.FromSeconds(attempt + 1));
            }
        }
        Logger.LogWarning("[{Source}] Discord rejected the message (HTTP {Status})", source, (int)status);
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
                content.Headers.ContentType = new MediaTypeHeaderValue(Path.GetExtension(file.Name).ToLowerInvariant() switch
                {
                    ".mp4" => "video/mp4",
                    ".webm" => "video/webm",
                    ".gif" => "image/gif",
                    ".png" => "image/png",
                    ".webp" => "image/webp",
                    ".jpg" or ".jpeg" => "image/jpeg",
                    ".mp3" => "audio/mpeg",
                    ".m4a" => "audio/mp4",
                    ".ogg" or ".oga" or ".opus" => "audio/ogg",
                    ".pdf" => "application/pdf",
                    _ => "application/octet-stream"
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
