using Microsoft.Extensions.Logging;
using VkToDiscordReplication.Models.Config;
using VkToDiscordReplication.Service;

namespace VkToDiscordReplication;

internal sealed class App
{
    private readonly ILogger<App> _logger = LoggerService.GetLogger<App>();

    internal async Task RunAsync()
    {
        AppConfigData config;
        try
        {
            config = await ConfigService.GetConfigAsync();
        }
        catch (Exception ex)
        {
            _logger.LogError("Error initializing config ({Error})", ex.GetType().Name);
            return;
        }

        var vk = new VkReplicationService();
        var tasks = config.Vk.Select(vk.RunAsync).ToList();
        var telegramBots = new HashSet<long>();
        foreach (var link in config.Telegram)
        {
            if (!long.TryParse(link.BotToken?.Split(':', 2)[0], out long botId) || botId <= 0 ||
                !TelegramApiService.IsBotToken(link.BotToken))
            {
                _logger.LogError("Telegram bot_token must be a BotFather token");
                continue;
            }
            if (!telegramBots.Add(botId))
            {
                _logger.LogError("Telegram bot {BotId} can only be used for one link", botId);
                continue;
            }
            tasks.Add(new TelegramReplicationService(link, new TelegramApiService(link.BotToken), botId).RunAsync());
        }
        await Task.WhenAll(tasks);
    }
}
