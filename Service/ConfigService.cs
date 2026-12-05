using System.Text.Json;
using System.Text.Json.Nodes;
using VkToDiscordReplication.Models.Config;

namespace VkToDiscordReplication.Service
{
    internal static class ConfigService
    {
        private static readonly JsonSerializerOptions WriteOptions = new() { WriteIndented = true };
        private static readonly JsonDocumentOptions ReadOptions = new()
        {
            CommentHandling = JsonCommentHandling.Skip,
            AllowTrailingCommas = true
        };

        internal static string ConfigPath => Path.GetFullPath(
            Environment.GetEnvironmentVariable("VKTODISCORD_CONFIG_PATH") is { Length: > 0 } path
                ? path : Path.Combine(AppContext.BaseDirectory, "config.json"));

        internal static async Task<AppConfigData> GetConfigAsync()
        {
            string path = ConfigPath;
            string? existing = File.Exists(path) ? await File.ReadAllTextAsync(path) : null;
            var defaults = JsonSerializer.SerializeToNode(new AppConfigData())!.AsObject();
            var original = existing == null ? null : JsonNode.Parse(existing, documentOptions: ReadOptions)?.AsObject()
                ?? throw new JsonException("Expected a JSON configuration object.");
            var config = original?.DeepClone().AsObject() ?? defaults;

            string vkKey = !config.ContainsKey("vk") && config.ContainsKey("groups") ? "groups" : "vk";
            if (!config.ContainsKey(vkKey))
                config["vk"] = config["telegram"] is JsonArray { Count: > 0 }
                    ? new JsonArray() : defaults["vk"]!.DeepClone();
            if (!config.ContainsKey("telegram"))
                config["telegram"] = new JsonArray();
            if (config["telegram"] is not JsonArray telegram || telegram.Any(item => item is not JsonObject))
                throw new JsonException("Expected a telegram array of objects.");

            var groupDefaults = JsonSerializer.SerializeToNode(new AppConfigDataItem())!.AsObject();
            if (config[vkKey] is not JsonArray vkGroups)
                throw new JsonException($"Expected an array for {vkKey}.");
            foreach (JsonNode? item in vkGroups)
            {
                var group = item?.AsObject() ?? throw new JsonException("Expected a group object.");
                foreach (var property in groupDefaults)
                    if (!group.ContainsKey(property.Key))
                        group[property.Key] = property.Value?.DeepClone();
            }

            var parsed = config.Deserialize<AppConfigData>()!;
            if (vkKey == "groups")
                parsed.Vk = vkGroups.Deserialize<AppConfigDataItem[]>()!;
            if (!JsonNode.DeepEquals(original, config))
                await WriteAtomicallyAsync(path, config.ToJsonString(WriteOptions));
            return parsed;
        }

        internal static async Task WriteAtomicallyAsync(string path, string content)
        {
            Directory.CreateDirectory(Path.GetDirectoryName(path)!);
            string temporary = $"{path}.{Guid.NewGuid():N}.tmp";
            try
            {
                var options = new FileStreamOptions { Mode = FileMode.CreateNew, Access = FileAccess.Write };
                if (!OperatingSystem.IsWindows())
                    options.UnixCreateMode = UnixFileMode.UserRead | UnixFileMode.UserWrite;

                await using (var writer = new StreamWriter(temporary, options))
                    await writer.WriteAsync(content);
                File.Move(temporary, path, overwrite: true);
            }
            finally
            {
                File.Delete(temporary);
            }
        }
    }
}
