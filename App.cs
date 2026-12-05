using Microsoft.Extensions.Logging;
using System.Collections.Concurrent;
using VkToDiscordReplication.Helpers;
using VkToDiscordReplication.Models;
using VkToDiscordReplication.Models.Config;
using VkToDiscordReplication.Models.VKAPI.GetById;
using VkToDiscordReplication.Models.VKAPI.LongPollUpdate;
using VkToDiscordReplication.Service;

namespace VkToDiscordReplication
{
    internal class App
    {
        private static List<Task> _botsTasks = new List<Task>();
        private ILogger<App> _logger;
        private readonly ConcurrentDictionary<string, StoryService> _storiesByWebhook = new(StringComparer.Ordinal);

        public App()
        {
            _logger = LoggerService.GetLogger<App>();
        }

        internal async Task RunAsync()
        {
            AppConfigData configGroups;
            try
            {
                configGroups = await ConfigService.GetConfigAsync();
            }
            catch (Exception ex)
            {
                _logger.LogError("Error initializing config: {0}", ex);
                return;
            }

            _logger.LogInformation("Initialization of bots");

            foreach (AppConfigDataItem config in configGroups.Groups)
                _botsTasks.Add(Task.Run(() => RunBot(config)));

            await Task.WhenAll(_botsTasks);
        }

        internal async Task RunBot(AppConfigDataItem config)
        {
            var bot = new BotProfile(config);
            bot.EmbedColor = ColorHelper.ConvertHexToInt(config.EmbedColor);

            if (string.IsNullOrWhiteSpace(config.AccessToken))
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

            var stories = _storiesByWebhook.GetOrAdd(config.DiscordWebhook, webhook => new StoryService(webhook));
            await RunWallAsync(bot, groupId, stories);
        }

        private async Task RunWallAsync(BotProfile bot, long groupId, StoryService stories)
        {
            while (true)
            {
                await stories.CheckIfDueAsync(bot, groupId);
                if (bot.ServerUpdateRequired && !await UpdateLongPollServerAsync(bot))
                {
                    _logger.LogWarning("[{0}] Failed to get LongPoll server", bot.IdFromLog);
                    await Task.Delay(TimeSpan.FromSeconds(5));
                    continue;
                }

                if (bot.LongPollServer == null)
                    throw new NullReferenceException(nameof(bot.LongPollServer));

                GetLongPollUpdateResponse? updateData = await CheckUpdatesAsync(bot);
                if (updateData != null)
                {
                    if (!string.IsNullOrEmpty(updateData.Ts) && bot.LongPollServer.Ts != updateData.Ts)
                    {
                        _logger.LogInformation("[{0}] TS updated, old - \"{1}\", new - \"{2}\"", bot.IdFromLog, bot.LongPollServer.Ts, updateData.Ts);
                        bot.LongPollServer.Ts = updateData.Ts;
                    }

                    switch (updateData.Failed)
                    {
                        case 1:
                            _logger.LogWarning("[{0}] If the event history is out of date or partially lost, the application can retrieve events further using the new ts value from the response.", bot.IdFromLog);
                            continue;
                        case 2:
                        case 3:
                            bot.ServerUpdateRequired = true;
                            _logger.LogWarning("[{0}] The server session is out of date and needs to be refreshed.", bot.IdFromLog);
                            continue;
                        case 4:
                            _logger.LogError($"[{{0}}] An invalid version number was passed in the version parameter.", bot.IdFromLog);
                            return;
                    }
                }

                if (updateData == null || updateData.Updates == null || updateData.Updates.Count == 0)
                    continue;

                foreach (GetLongPollUpdateItem update in updateData.Updates)
                {
                    if (update.Type != "wall_post_new" || update.Object is not { } post
                        || (string.IsNullOrWhiteSpace(post.Text) && (post.Attachments?.Count ?? 0) == 0
                            && (post.CopyHistory?.Count ?? 0) == 0 && post.PostType != "copy"))
                        continue;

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

        private async Task<bool> UpdateLongPollServerAsync(BotProfile bot)
        {
            try
            {
                bot.LongPollServer = await VkApiService.GetLongPollServerAsync(bot);
                bot.ServerUpdateRequired = false;
                _logger.LogInformation("[{Group}] Connected to VK Long Poll", bot.IdFromLog);
                return true;
            }
            catch (Exception ex)
            {
                _logger.LogError("[{Group}] Error getting Long Poll server ({Error})", bot.IdFromLog, ex.GetType().Name);
                return false;
            }
        }

        private async Task<GetLongPollUpdateResponse?> CheckUpdatesAsync(BotProfile bot)
        {
            if (bot.LongPollServer == null)
                throw new NullReferenceException(nameof(bot.LongPollServer));

            try
            {
                return await VkApiService.GetLongPollUpdateAsync(bot.LongPollServer);
            }
            catch (Exception ex)
            {
                _logger.LogError("[{Group}] Error receiving updates ({Error})", bot.IdFromLog, ex.GetType().Name);
            }

            return null;
        }
    }
}
