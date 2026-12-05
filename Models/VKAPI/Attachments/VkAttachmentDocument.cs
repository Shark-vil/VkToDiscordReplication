using System.Text.Json.Serialization;

using System.Text.Json;

namespace VkToDiscordReplication.Models.VKAPI.Attachments
{
    internal class VkAttachmentDocument
    {
        [JsonPropertyName("title")]
        public string Title { get; set; } = string.Empty;

        [JsonPropertyName("url")]
        public string Url { get; set; } = string.Empty;

        [JsonPropertyName("ext")]
        public string Ext { get; set; } = string.Empty;

        [JsonPropertyName("size")]
        public long Size { get; set; }

        [JsonPropertyName("owner_id")]
        public long OwnerId { get; set; }

        [JsonPropertyName("id")]
        public long Id { get; set; }

        [JsonPropertyName("preview")]
        public JsonElement Preview { get; set; }
    }

}
