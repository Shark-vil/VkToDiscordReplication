using System.Buffers;
using VkToDiscordReplication.Helpers;

namespace VkToDiscordReplication.Service;

internal static class HttpService
{
    private static readonly HttpClient Client = new() { Timeout = TimeSpan.FromSeconds(60) };
    private static readonly HttpClient VkMediaClient = new(new HttpClientHandler
    {
        AllowAutoRedirect = false,
        UseCookies = false
    });

    static HttpService() => Client.DefaultRequestHeaders.UserAgent.ParseAdd("Mozilla/5.0");

    internal static async Task<string> GetAsync(string url, TimeSpan? requestTimeout = null)
    {
        using var timeout = new CancellationTokenSource(requestTimeout ?? TimeSpan.FromSeconds(60));
        return await Client.GetStringAsync(url, timeout.Token);
    }

    internal static async Task<HttpResponseMessage> PostAsync(string url, HttpContent content)
    {
        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(60));
        return await Client.PostAsync(url, content, timeout.Token);
    }

    internal static async Task<bool> DownloadVkMediaAsync(string url, string path, long limit, CancellationToken token)
    {
        if (!Uri.TryCreate(url, UriKind.Absolute, out var uri))
            return false;

        try
        {
            for (int redirects = 0; redirects < 5 && UrlHelper.IsVkMedia(uri); redirects++)
            {
                using var request = new HttpRequestMessage(HttpMethod.Get, uri);
                request.Headers.UserAgent.ParseAdd("Mozilla/5.0");
                using var response = await VkMediaClient.SendAsync(request, HttpCompletionOption.ResponseHeadersRead, token);
                if ((int)response.StatusCode is >= 300 and < 400 && response.Headers.Location is { } location)
                {
                    uri = new Uri(uri, location);
                    continue;
                }

                if (!response.IsSuccessStatusCode || response.Content.Headers.ContentLength > limit)
                    return false;

                await using var input = await response.Content.ReadAsStreamAsync(token);
                await using var output = File.Create(path);
                return await CopyLimitedAsync(input, output, limit, token);
            }
        }
        catch (Exception ex) when (ex is HttpRequestException or IOException or UnauthorizedAccessException or OperationCanceledException)
        {
            return false;
        }
        return false;
    }

    internal static async Task<bool> CopyLimitedAsync(Stream input, Stream output, long limit, CancellationToken token)
    {
        byte[] buffer = ArrayPool<byte>.Shared.Rent(64 * 1024);
        try
        {
            int count;
            while ((count = await input.ReadAsync(buffer, token)) != 0)
            {
                if (count > limit)
                    return false;
                await output.WriteAsync(buffer.AsMemory(0, count), token);
                limit -= count;
            }
            return true;
        }
        finally
        {
            ArrayPool<byte>.Shared.Return(buffer);
        }
    }
}
