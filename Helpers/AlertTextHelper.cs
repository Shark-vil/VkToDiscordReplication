using System.Text.RegularExpressions;
using VkToDiscordReplication.Models.Config;

namespace VkToDiscordReplication.Helpers;

internal static class AlertTextHelper
{
    internal static string Render(string? template, Dictionary<string, AlertTag>? tags, IEnumerable<string?> postTexts)
    {
        string source = string.Join("\n", postTexts);
        var matches = new HashSet<string>(Regex.Matches(source, @"(?<![\p{L}\p{N}_])#([\p{L}\p{N}_]+)")
            .Select(match => match.Groups[1].Value), StringComparer.OrdinalIgnoreCase);
        var replacements = new Dictionary<string, string>(StringComparer.Ordinal);
        foreach (var (tag, mapping) in tags ?? new())
        {
            if (mapping == null || string.IsNullOrWhiteSpace(mapping.Placeholder))
                continue;
            replacements.TryAdd(mapping.Placeholder, "");
            if (matches.Contains(tag.TrimStart('#')))
                replacements[mapping.Placeholder] = mapping.Text ?? "";
        }

        return Regex.Replace(template ?? "", @"\{\{([^{}]+)\}\}|\{([^{}]+)\}", match =>
            replacements.GetValueOrDefault(match.Groups[1].Success ? match.Groups[1].Value : match.Groups[2].Value, "")).Trim();
    }
}
