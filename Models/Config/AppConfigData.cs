using System.Text.Json.Serialization;

namespace VkToDiscordReplication.Models.Config
{
    internal class AppConfigData
    {
        [JsonPropertyName("vk")]
        public AppConfigDataItem[] Vk { get; set; } = [ new AppConfigDataItem() ];

        [JsonPropertyName("telegram")]
        public TelegramLinkConfig[] Telegram { get; set; } = [];
    }
}
