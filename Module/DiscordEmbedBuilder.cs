using System.Text;
using VkToDiscordReplication.Helpers;
using VkToDiscordReplication.Models.Discord;

namespace VkToDiscordReplication.Module;

internal sealed class DiscordEmbedBuilder
{
    private readonly DiscordEmbedItem _main;
    private readonly List<DiscordEmbedItem> _images = new();
    private readonly StringBuilder _text = new();

    internal DiscordEmbedBuilder(string url, string author, string? avatar, int? color, string? title = null)
    {
        _main = new DiscordEmbedItem
        {
            Url = url,
            Color = color,
            Title = title == null ? null : Limit(title, 256),
            Author = new DiscordEmbedAuthor { Name = Limit(author, 256), IconUrl = UrlHelper.WebUrl(avatar), Url = url }
        };
    }

    internal void AddText(string text) => _text.Append(text);

    internal void AddImage(string? image)
    {
        if (UrlHelper.WebUrl(image) is not { } url)
            return;

        if (_main.Image == null)
            _main.Image = new DiscordEmbedImage { Url = url };
        else if (_images.Count < 9 && _main.Image.Url != url && !_images.Any(item => item.Image!.Url == url))
            _images.Add(new DiscordEmbedItem { Url = url, Image = new DiscordEmbedImage { Url = url } });
    }

    internal DiscordEmbed Build(string alert, IReadOnlyList<DiscordEmbedItem> previews)
    {
        _main.Description = _text.Length == 0 ? null : Limit(_text.ToString(), 4096, "…");
        return new DiscordEmbed
        {
            Content = Limit(alert, 2000),
            Embeds = [_main, .. previews.Take(9), .. _images.Take(Math.Max(0, 9 - previews.Count))]
        };
    }

    internal static string Limit(string text, int limit, string suffix = "")
    {
        if (text.Length <= limit)
            return text;
        int length = limit - suffix.Length;
        if (length > 0 && char.IsHighSurrogate(text[length - 1]))
            length--;
        return text[..length] + suffix;
    }
}
