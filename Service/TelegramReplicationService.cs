using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using Microsoft.Extensions.Logging;
using VkToDiscordReplication.Helpers;
using VkToDiscordReplication.Models.Config;

namespace VkToDiscordReplication.Service;

internal sealed class TelegramReplicationService(TelegramLinkConfig link, TelegramApiService api, long botId)
{
    private static readonly ILogger Logger = LoggerService.GetLogger(nameof(TelegramReplicationService));

    private sealed class DeliveryState
    {
        public long StartedAt { get; set; }
        public long? Offset { get; set; }
        public long OffsetAt { get; set; }
        public List<JsonElement> Pending { get; set; } = [];
    }

    internal async Task RunAsync(CancellationToken token = default)
    {
        string? channel = link.Channel?.Trim();
        if (string.IsNullOrEmpty(channel) || UrlHelper.WebUrl(link.DiscordWebhook) == null)
        {
            Logger.LogError("[Telegram {BotId}] channel and discord_webhook are required", botId);
            return;
        }

        long startedAt = DateTimeOffset.UtcNow.ToUnixTimeSeconds();
        try
        {
            var chat = await RetryAsync(() => api.GetChatAsync(channel, token), token);
            long channelId = chat.Number("id");
            if (chat.String("type") != "channel" || channelId >= 0)
            {
                Logger.LogError("[Telegram {BotId}] Configured chat is not a channel", botId);
                return;
            }

            var identity = FormattableString.Invariant($"{botId}:{channelId}");
            var key = Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(identity)))[..16];
            var path = Path.Combine(Path.GetDirectoryName(ConfigService.ConfigPath)!, $"telegram-{key}.json");
            var state = await RetryAsync(async () =>
            {
                if (!File.Exists(path))
                {
                    var initial = new DeliveryState { StartedAt = startedAt };
                    await ConfigService.WriteAtomicallyAsync(path, JsonSerializer.Serialize(initial));
                    return initial;
                }

                var saved = JsonSerializer.Deserialize<DeliveryState>(await File.ReadAllTextAsync(path, token));
                if (saved is not { StartedAt: > 0, Pending: not null })
                    throw new JsonException("Invalid Telegram delivery state.");
                return saved;
            }, token);

            Logger.LogInformation("[Telegram {BotId}] Listening to channel {ChannelId}", botId, channelId);
            var publisher = new TelegramPostPublisher(link, api, channelId);
            while (!token.IsCancellationRequested)
            {
                if (state.Pending.Count == 0)
                    await RetryAsync(() => ReceiveAsync(state, path, channelId, 30, token), token);

                if (state.Pending.Any(post => post.String("media_group_id") != null))
                {
                    // shortcut: allow three short polls for late album items, then publish the items received.
                    for (int attempt = 0; attempt < 3 && state.Pending.Count < 200; attempt++)
                    {
                        if (!await RetryAsync(() => ReceiveAsync(state, path, channelId, 1, token), token))
                            break;
                    }
                }

                while (state.Pending.Count > 0)
                {
                    token.ThrowIfCancellationRequested();
                    var first = state.Pending[0];
                    string? album = first.String("media_group_id");
                    JsonElement[] posts = album == null ? [first] : state.Pending
                        .Where(post => post.String("media_group_id") == album)
                        .OrderBy(post => post.Number("message_id")).ToArray();

                    while (!await RetryAsync(() => publisher.PublishAsync(posts, token), token))
                    {
                        Logger.LogWarning("[Telegram {BotId}] Discord delivery of post {PostId} failed, retrying",
                            botId, first.Number("message_id"));
                        await Task.Delay(TimeSpan.FromSeconds(10), token);
                    }

                    if (album == null)
                        state.Pending.RemoveAt(0);
                    else
                        state.Pending.RemoveAll(post => post.String("media_group_id") == album);
                    await SaveAsync(path, state, token);
                }
            }
        }
        catch (OperationCanceledException) when (token.IsCancellationRequested) { }
    }

    private async Task<bool> ReceiveAsync(DeliveryState state, string path, long channelId, int timeout, CancellationToken token)
    {
        long now = DateTimeOffset.UtcNow.ToUnixTimeSeconds();
        // After a long gap Telegram can restart its update IDs at a lower value.
        long? offset = now - state.OffsetAt < 2 * 24 * 60 * 60 ? state.Offset : null;
        var updates = await api.GetUpdatesAsync(offset, timeout, token);
        if (updates.Length == 0)
        {
            if (state.Offset.HasValue)
            {
                state.Offset = null;
                await SaveAsync(path, state, token);
            }
            return false;
        }

        var seen = state.Pending.Select(post => post.Number("message_id")).ToHashSet();
        foreach (var update in updates.OrderBy(update => update.Number("update_id")))
        {
            var post = update.Get("channel_post");
            if (post.Get("chat").Number("id") == channelId && post.Number("date") >= state.StartedAt
                && post.Number("message_id") is > 0 and var messageId
                && !post.Flag("has_protected_content") && seen.Add(messageId))
                state.Pending.Add(post);
        }

        // Telegram can acknowledge an update as soon as the next request advances the offset.
        state.Offset = updates.Max(update => update.Number("update_id")) + 1;
        state.OffsetAt = DateTimeOffset.UtcNow.ToUnixTimeSeconds();
        await SaveAsync(path, state, token);
        return true;
    }

    private Task<bool> SaveAsync(string path, DeliveryState state, CancellationToken token) =>
        RetryAsync(async () =>
        {
            await ConfigService.WriteAtomicallyAsync(path, JsonSerializer.Serialize(state));
            return true;
        }, token);

    private async Task<T> RetryAsync<T>(Func<Task<T>> action, CancellationToken token)
    {
        while (true)
        {
            token.ThrowIfCancellationRequested();
            try
            {
                return await action();
            }
            catch (TelegramApiException ex)
            {
                Logger.LogWarning("[Telegram {BotId}] Bot API error {Code}, retrying", botId, ex.Code);
                await Task.Delay(ex.RetryDelay > TimeSpan.Zero ? ex.RetryDelay :
                    TimeSpan.FromSeconds(ex.Code is 401 or 403 or 409 ? 30 : 5), token);
            }
            catch (OperationCanceledException) when (token.IsCancellationRequested)
            {
                throw;
            }
            catch (Exception ex) when (ex is HttpRequestException or JsonException or
                OperationCanceledException or IOException or UnauthorizedAccessException)
            {
                Logger.LogWarning("[Telegram {BotId}] {Error}, retrying", botId, ex.GetType().Name);
                await Task.Delay(TimeSpan.FromSeconds(5), token);
            }
        }
    }
}
