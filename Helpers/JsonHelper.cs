using System.Text.Json;

namespace VkToDiscordReplication.Helpers;

internal static class JsonHelper
{
    internal static JsonElement Get(this JsonElement value, string name) =>
        value.ValueKind == JsonValueKind.Object && value.TryGetProperty(name, out var item) ? item : default;

    internal static string? String(this JsonElement value, string name) =>
        value.Get(name) is { ValueKind: JsonValueKind.String } item ? item.GetString() : null;

    internal static long Number(this JsonElement value, string name) =>
        value.Get(name) is { ValueKind: JsonValueKind.Number } item && item.TryGetInt64(out long number) ? number : 0;

    internal static bool Flag(this JsonElement value, string name) =>
        value.Get(name).ValueKind == JsonValueKind.True || value.Number(name) == 1;

    internal static IEnumerable<JsonElement> Items(this JsonElement value) =>
        value.ValueKind == JsonValueKind.Array ? value.EnumerateArray() : Enumerable.Empty<JsonElement>();

    internal static string? Image(this JsonElement sizes) => sizes.Items()
        .OrderByDescending(item => item.Number("width"))
        .Select(item => UrlHelper.WebUrl(item.String("url") ?? item.String("src")))
        .FirstOrDefault(url => url != null);

}
