using System.Globalization;

namespace VkToDiscordReplication.Helpers
{
    internal static class ColorHelper
    {
        internal static int? ConvertHexToInt(string? hex)
        {
            hex = hex?.TrimStart('#');
            if (hex?.Length == 3)
                hex = $"{hex[0]}{hex[0]}{hex[1]}{hex[1]}{hex[2]}{hex[2]}";
            return int.TryParse(hex, NumberStyles.HexNumber, CultureInfo.InvariantCulture, out int color)
                && color is >= 0 and <= 0xffffff ? color : null;
        }
    }
}
