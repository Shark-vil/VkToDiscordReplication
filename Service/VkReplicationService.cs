using Microsoft.Extensions.Logging;
using System.Collections.Concurrent;
using System.Text.Json;
using VkToDiscordReplication.Helpers;
using VkToDiscordReplication.Models;
using VkToDiscordReplication.Models.Config;
using VkToDiscordReplication.Models.VKAPI.GetById;
using VkToDiscordReplication.Models.VKAPI.LongPollServer;
using VkToDiscordReplication.Models.VKAPI.LongPollUpdate;

namespace VkToDiscordReplication.Service
{
    internal sealed class VkReplicationService(
        Func<BotProfile, Task<GetLongPollServerItem>>? getLongPollServer = null,
        Func<BotProfile, Task<JsonElement>>? getLongPollSettings = null)
    {
        private readonly ILogger<VkReplicationService> _logger = LoggerService.GetLogger<VkReplicationService>();
        private readonly ConcurrentDictionary<string, VkStoryService> _storiesByWebhook = new(StringComparer.Ordinal);

        internal async Task RunAsync(AppConfigDataItem config)
        {
            var bot = new BotProfile(config);
            bot.EmbedColor = ColorHelper.ConvertHexToInt(config.EmbedColor);

            if (config.ReceiveMode is not ("longpoll" or "poll"))
            {
                _logger.LogError("receive_mode must be longpoll or poll");
                return;
            }

            if (string.IsNullOrWhiteSpace(config.ReceiveMode == "poll" ? config.WallAccessToken : config.AccessToken))
            {
                _logger.LogError("AccessToken not set");
                return;
            }

            if (!long.TryParse(config.GroupId, out long groupId) || groupId <= 0)
            {
                _logger.LogError("GroupId must be a positive number");
                return;
            }
            if (UrlHelper.WebUrl(config.DiscordWebhook) == null)
            {
                _logger.LogError("DiscordWebhook not set");
                return;
            }

            await InitBotInfoAsync(bot);

            _logger.LogInformation("Starting a group bot - {0}", bot.IdFromLog);

            var stories = _storiesByWebhook.GetOrAdd(config.DiscordWebhook, webhook => new VkStoryService(webhook));
            if (config.ReceiveMode == "poll")
            {
                await new VkWallPollingService().RunAsync(bot, groupId, stories);
                return;
            }
            await Task.WhenAll(RunWallAsync(bot, groupId, stories), LogLongPollSettingsAsync(bot));
        }

        private async Task LogLongPollSettingsAsync(BotProfile bot)
        {
            try
            {
                var result = await (getLongPollSettings ?? VkApiService.GetLongPollSettingsAsync)(bot);
                var settings = result.Get("response");
                var events = settings.Get("events");
                if (events.ValueKind != JsonValueKind.Object)
                {
                    _logger.LogWarning("[{Group}] Could not read VK Long Poll settings (VK error {Code})",
                        bot.IdFromLog, result.Get("error").Number("error_code"));
                    return;
                }

                bool enabled = settings.Flag("is_enabled");
                bool wallPosts = events.Flag("wall_post_new");
                _logger.Log(enabled && wallPosts ? LogLevel.Information : LogLevel.Warning,
                    "[{Group}] VK Long Poll settings: enabled={Enabled}, wall_post_new={WallPosts}, events API={Version}",
                    bot.IdFromLog, enabled, wallPosts, settings.String("api_version") ?? "unknown");
            }
            catch (Exception ex) when (ex is HttpRequestException or JsonException or OperationCanceledException)
            {
                _logger.LogWarning("[{Group}] Could not read VK Long Poll settings ({Error})", bot.IdFromLog, ex.GetType().Name);
            }
        }

        private async Task RunWallAsync(BotProfile bot, long groupId, VkStoryService stories)
        {
            GetLongPollServerItem? server = null;
            string? resumeTs = null;
            while (true)
            {
                await stories.CheckIfDueAsync(bot, groupId);
                server ??= await UpdateLongPollServerAsync(bot, resumeTs);
                if (server == null)
                {
                    await Task.Delay(TimeSpan.FromSeconds(5));
                    continue;
                }

                GetLongPollUpdateResponse? updateData = await CheckUpdatesAsync(bot, server);
                if (updateData == null)
                    continue;

                switch (updateData.Failed)
                {
                    case 1:
                        if (!string.IsNullOrEmpty(updateData.Ts))
                            server.Ts = updateData.Ts;
                        _logger.LogWarning("[{Group}] VK Long Poll event history expired (failed=1)", bot.IdFromLog);
                        continue;
                    case 2:
                    case 3:
                        // Only an expired key allows resuming at the previous cursor.
                        resumeTs = updateData.Failed == 2 ? server.Ts : null;
                        server = null;
                        _logger.LogWarning("[{Group}] Refreshing VK Long Poll session (failed={Code})", bot.IdFromLog, updateData.Failed);
                        continue;
                    case 4:
                        _logger.LogError("[{Group}] VK Long Poll rejected the protocol version (failed=4)", bot.IdFromLog);
                        return;
                }

                if (!string.IsNullOrEmpty(updateData.Ts))
                    server.Ts = updateData.Ts;

                foreach (GetLongPollUpdateItem update in updateData.Updates ?? [])
                {
                    if (update.Type != "wall_post_new")
                        continue;

                    if (update.Object is not { Id: > 0 } post
                        || (string.IsNullOrWhiteSpace(post.Text) && (post.Attachments?.Count ?? 0) == 0
                            && (post.CopyHistory?.Count ?? 0) == 0 && post.PostType != "copy"))
                    {
                        _logger.LogWarning("[{Group}] Skipped VK wall_post_new with missing post ID or content", bot.IdFromLog);
                        continue;
                    }

                    _logger.LogInformation("[{Group}] Received VK post {Post} from Long Poll", bot.IdFromLog, post.Id);
                    try
                    {
                        if (await stories.PublishWallPostAsync(bot, groupId, post))
                            _logger.LogInformation("[{Group}] Replicated VK post {Post}", bot.IdFromLog, post.Id);
                    }
                    catch (Exception ex)
                    {
                        _logger.LogError("[{Group}] VK post {Post} failed ({Error})", bot.IdFromLog, post.Id, ex.GetType().Name);
                    }
                }
            }
        }

        private async Task InitBotInfoAsync(BotProfile bot)
        {
            AppConfigDataItem config = bot.Config;

            if (string.IsNullOrWhiteSpace(config.CustomName) || string.IsNullOrWhiteSpace(config.CustomAvatar))
            {
                try
                {
                    GetByIdGroupItem? groupInfo = await VkApiService.GetByIdAsync(bot);
                    if (groupInfo != null && groupInfo.Photo50 != null && groupInfo.Name != null)
                    {
                        if (string.IsNullOrWhiteSpace(config.CustomName))
                            bot.GroupName = groupInfo.Name;

                        if (string.IsNullOrWhiteSpace(config.CustomAvatar))
                            bot.GroupAvatarUrl = groupInfo.Photo50;
                    }
                }
                catch (Exception ex)
                {
                    _logger.LogError("[{Group}] Error retrieving group data ({Error})", bot.IdFromLog, ex.GetType().Name);
                }
            }

            if (string.IsNullOrWhiteSpace(bot.GroupName))
                bot.GroupName = string.IsNullOrWhiteSpace(config.CustomName) ? config.CustomNameDefault : config.CustomName;

            if (string.IsNullOrWhiteSpace(bot.GroupAvatarUrl))
                bot.GroupAvatarUrl = string.IsNullOrWhiteSpace(config.CustomAvatar) ? config.CustomAvatarDefault : config.CustomAvatar;
        }

        private async Task<GetLongPollServerItem?> UpdateLongPollServerAsync(BotProfile bot, string? resumeTs)
        {
            try
            {
                var server = await (getLongPollServer ?? VkApiService.GetLongPollServerAsync)(bot);
                if (resumeTs != null)
                    server.Ts = resumeTs;
                _logger.LogInformation("[{Group}] Connected to VK Long Poll", bot.IdFromLog);
                return server;
            }
            catch (Exception ex)
            {
                _logger.LogError("[{Group}] Error getting Long Poll server ({Error})", bot.IdFromLog, ex.GetType().Name);
                return null;
            }
        }

        private async Task<GetLongPollUpdateResponse?> CheckUpdatesAsync(BotProfile bot, GetLongPollServerItem server)
        {
            try
            {
                var timer = System.Diagnostics.Stopwatch.StartNew();
                var response = await VkApiService.GetLongPollUpdateAsync(server);
                _logger.LogInformation(
                    "[{Group}] VK Long Poll response after {Seconds:F1}s: ts={OldTs}->{NewTs}, failed={Failed}, events={Count}, types={Types}",
                    bot.IdFromLog, timer.Elapsed.TotalSeconds, server.Ts, response?.Ts,
                    response?.Failed, response?.Updates?.Count ?? 0,
                    string.Join(", ", response?.Updates?.Select(update => update.Type).Distinct() ?? []));
                return response;
            }
            catch (OperationCanceledException)
            {
                _logger.LogWarning("[{Group}] VK Long Poll timed out after 35s; retrying the same ts={Ts}", bot.IdFromLog, server.Ts);
            }
            catch (JsonException ex)
            {
                _logger.LogError("[{Group}] Invalid VK Long Poll JSON at {Path}; retrying ts={Ts}", bot.IdFromLog, ex.Path, server.Ts);
            }
            catch (Exception ex)
            {
                _logger.LogError("[{Group}] Error receiving updates ({Error})", bot.IdFromLog, ex.GetType().Name);
            }

            return null;
        }
    }
}
