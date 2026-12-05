using System.Text.Json.Serialization;

namespace VkToDiscordReplication.Models.Config;

internal sealed class TelegramLinkConfig
{
    [JsonPropertyName("bot_token")]
    public string BotToken { get; set; } = "";

    [JsonPropertyName("channel")]
    public string Channel { get; set; } = "";

    [JsonPropertyName("discord_webhook")]
    public string DiscordWebhook { get; set; } = "";

    [JsonPropertyName("embed_color")]
    public string EmbedColor { get; set; } = "";

    [JsonPropertyName("custom_name")]
    public string CustomName { get; set; } = "";

    [JsonPropertyName("custom_avatar")]
    public string CustomAvatar { get; set; } = "";

    [JsonPropertyName("alert_text")]
    public string AlertText { get; set; } = "";

    [JsonPropertyName("alert_tags")]
    public Dictionary<string, AlertTag> AlertTags { get; set; } = new();

    [JsonPropertyName("discord_upload_limit_mib")]
    public int DiscordUploadLimitMiB { get; set; } = 20;
}
