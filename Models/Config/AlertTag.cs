using System.Text.Json.Serialization;

namespace VkToDiscordReplication.Models.Config;

internal sealed class AlertTag
{
    [JsonPropertyName("placeholder")]
    public string Placeholder { get; set; } = "";

    [JsonPropertyName("text")]
    public string Text { get; set; } = "";
}
