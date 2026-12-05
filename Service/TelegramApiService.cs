using System.Net;
using System.Net.Http.Json;
using System.Text.Json;
using System.Text.Json.Serialization;
using VkToDiscordReplication.Helpers;

namespace VkToDiscordReplication.Service;

internal sealed class TelegramApiService(string token, HttpClient? client = null)
{
    internal const long DownloadLimit = 20 * 1024 * 1024;
    private static readonly HttpClient Client = new(new HttpClientHandler
    {
        AllowAutoRedirect = false,
        UseCookies = false
    }) { Timeout = TimeSpan.FromSeconds(45) };
    private static readonly JsonSerializerOptions JsonOptions = new() { DefaultIgnoreCondition = JsonIgnoreCondition.WhenWritingNull };

    internal static bool IsBotToken(string? value) =>
        value?.Split(':', 2) is [var id, var key] && id.Length > 0 && id.All(char.IsAsciiDigit)
        && key.Length > 0 && key.All(ch => char.IsAsciiLetterOrDigit(ch) || ch is '-' or '_');

    internal Task<JsonElement> GetChatAsync(string channel, CancellationToken token) =>
        CallAsync("getChat", new { chat_id = long.TryParse(channel, out long id) ? (object)id : channel }, token);

    internal async Task<JsonElement[]> GetUpdatesAsync(long? offset, int timeout, CancellationToken token)
    {
        var updates = await CallAsync("getUpdates", new { offset, timeout, allowed_updates = new[] { "channel_post" } }, token);
        if (updates.ValueKind != JsonValueKind.Array)
            throw new JsonException("Expected a Telegram updates array.");
        return updates.EnumerateArray().ToArray();
    }

    internal async Task<bool> DownloadAsync(string fileId, string path, long limit, CancellationToken cancellationToken)
    {
        using var timeout = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
        timeout.CancelAfter(TimeSpan.FromSeconds(20));
        JsonElement file;
        try
        {
            file = await CallAsync("getFile", new { file_id = fileId }, timeout.Token);
        }
        catch (TelegramApiException ex) when (ex.Code is 400 or 404)
        {
            return false;
        }
        if (file.String("file_path")?.Split('/') is not { Length: > 0 } segments ||
            segments.Any(segment => segment is "" or "." or "..") || file.Number("file_size") > limit)
            return false;

        string filePath = string.Join('/', segments.Select(Uri.EscapeDataString));
        using var response = await (client ?? Client).GetAsync($"https://api.telegram.org/file/bot{token}/{filePath}",
            HttpCompletionOption.ResponseHeadersRead, timeout.Token);
        if (response.StatusCode is HttpStatusCode.BadRequest or HttpStatusCode.Forbidden or HttpStatusCode.NotFound or HttpStatusCode.Gone ||
            response.Content.Headers.ContentLength > limit)
            return false;
        response.EnsureSuccessStatusCode();

        await using var input = await response.Content.ReadAsStreamAsync(timeout.Token);
        await using var output = File.Create(path);
        return await HttpService.CopyLimitedAsync(input, output, limit, timeout.Token) && output.Length > 0;
    }

    private async Task<JsonElement> CallAsync(string method, object parameters, CancellationToken cancellationToken)
    {
        using var response = await (client ?? Client).PostAsJsonAsync($"https://api.telegram.org/bot{token}/{method}",
            parameters, JsonOptions, cancellationToken);
        if ((int)response.StatusCode >= 500)
            response.EnsureSuccessStatusCode();
        await using var stream = await response.Content.ReadAsStreamAsync(cancellationToken);
        using var body = await JsonDocument.ParseAsync(stream, cancellationToken: cancellationToken);
        if (!response.IsSuccessStatusCode || !body.RootElement.Flag("ok"))
        {
            long code = body.RootElement.Number("error_code");
            throw new TelegramApiException(code > 0 ? code : (int)response.StatusCode,
                body.RootElement.Get("parameters").Number("retry_after"));
        }

        var result = body.RootElement.Get("result");
        return result.ValueKind != JsonValueKind.Undefined ? result.Clone() : throw new JsonException("Missing Telegram result.");
    }
}

internal sealed class TelegramApiException(long code, long retryAfter) : Exception
{
    internal long Code { get; } = code;
    internal TimeSpan RetryDelay { get; } = TimeSpan.FromSeconds(Math.Clamp(retryAfter, 0, 3600));
}
