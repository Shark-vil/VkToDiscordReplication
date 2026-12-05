using System.Text.Json;
using System.Text.RegularExpressions;
using Microsoft.Extensions.Logging;
using VkToDiscordReplication.Helpers;
using VkToDiscordReplication.Models;
using VkToDiscordReplication.Models.VKAPI.Attachments;
using VkToDiscordReplication.Models.VKAPI.LongPollUpdate;
using VkToDiscordReplication.Service;

namespace VkToDiscordReplication.Module;

internal sealed class VkPostRenderer(BotProfile bot, string source)
{
    private static readonly ILogger Logger = LoggerService.GetLogger(nameof(VkPostRenderer));
    private static readonly Regex StoryLinks = new(
        @"https?://(?:m\.|www\.)?vk\.(?:com|ru)/story(-?\d+_\d+)(?!\d)", RegexOptions.IgnoreCase);
    private static readonly Regex ArticleLinks = new(
        @"https?://(?:m\.|www\.)?vk\.(?:com|ru)/@[^\s<>\])]+", RegexOptions.IgnoreCase);
    private readonly DiscordEmbedBuilder _builder = new(source, bot.GroupName, bot.GroupAvatarUrl, bot.EmbedColor);
    private readonly List<VkMedia> _media = new();
    private readonly HashSet<string> _stories = new();
    private readonly HashSet<string> _articles = new();
    private readonly HashSet<string> _posts = new() { source };
    private readonly List<GetLongPollUpdateItemObject> _reposts = new();

    internal DiscordEmbedBuilder Builder => _builder;
    internal IReadOnlyList<VkMedia> Media => _media;

    internal static string PostUrl(GetLongPollUpdateItemObject post, long defaultOwner) =>
        $"https://vk.com/wall{(post.OwnerId != 0 ? post.OwnerId : defaultOwner)}_{post.Id}";

    internal static string StoryUrl(JsonElement story) =>
        $"https://vk.com/story{story.Number("owner_id")}_{story.Number("id")}";

    internal async Task AddPostAsync(GetLongPollUpdateItemObject post)
    {
        string text = post.Text ?? "";
        var attachments = post.Attachments ?? [];
        var history = post.CopyHistory ?? [];
        _builder.AddText(DiscordEmbedBuilder.Limit(Format(text), history.Count > 0 ? 1450 : 3200, "…"));
        if (history.Count == 0 && post.PostType == "copy")
            _builder.AddText("\n\n> **Репост** · VK не передал данные оригинала.");

        foreach (var original in history)
            AddRepostQuote(original, 1);
        foreach (var attachment in attachments)
            await AddAttachmentAsync(attachment, source, post.OwnerId != 0 ? post.OwnerId : post.FromId);
        foreach (var original in _reposts)
        {
            string url = PostUrl(original, original.FromId);
            foreach (var attachment in original.Attachments ?? [])
                await AddAttachmentAsync(attachment, url, original.OwnerId != 0 ? original.OwnerId : original.FromId);
            await AddStoryLinksAsync(original.Text ?? "");
        }

        await AddStoryLinksAsync(text);
        foreach (Match match in ArticleLinks.Matches(text).Cast<Match>().Take(3))
        {
            string url = match.Value.TrimEnd('.', ',', '!', '?');
            if (_articles.Add(url))
                AddLink("📰 Статья VK", "Читать в VK", url);
        }
    }

    private void AddRepostQuote(GetLongPollUpdateItemObject post, int depth)
    {
        string url = PostUrl(post, post.FromId);
        // shortcut: show up to three reposts per publication, keep the source links for the full chain.
        if (depth > 3 || _reposts.Count >= 3 || !_posts.Add(url))
            return;
        _reposts.Add(post);

        string author = post.FromId switch
        {
            > 0 => $"Автор VK {post.FromId}",
            < 0 => $"Сообщество VK {-post.FromId}",
            _ => "Оригинал в VK"
        };
        _builder.AddText($"\n\n> **Репост** · [{author}]({url})");
        string quote = DiscordEmbedBuilder.Limit(Format(post.Text ?? ""), depth == 1 ? 1150 : 500, "…");
        if (quote.Length > 0)
            foreach (string line in quote.Split('\n'))
                _builder.AddText($"\n> {line.TrimEnd('\r')}");
        foreach (var original in post.CopyHistory ?? [])
            AddRepostQuote(original, depth + 1);
    }

    private async Task AddAttachmentAsync(VkAttachment attachment, string postUrl, long ownerId)
    {
        attachment.Extra.TryGetValue(attachment.Type ?? "", out var data);
        switch (attachment.Type)
        {
            case "photo" when attachment.Photo is { } photo:
                var sizes = photo.Sizes ?? [];
                var image = sizes.Count == 0 ? photo.OrigPhoto : sizes.OrderBy(item => item.Width).ElementAt(sizes.Count / 2);
                _builder.AddImage(image?.Url ?? photo.OrigPhoto?.Url);
                if (photo.OrigPhoto?.Url is { } original)
                    AddLink("🖼️ Фото", "Оригинал", original);
                break;
            case "audio" when attachment.Audio is { } audio:
                AddLink("🎵 Музыка", $"{audio.Artist} — {audio.Title}", $"https://vk.com/audio{audio.ReleaseAudioId}");
                break;
            case "poll" when attachment.Poll is { } poll:
                AddLink("📊 Опрос", poll.Question, $"https://vk.com/poll{ownerId}_{poll.Id}");
                break;
            case "doc" when attachment.Document is { } document:
                string docUrl = document.OwnerId != 0 && document.Id != 0
                    ? $"https://vk.com/doc{document.OwnerId}_{document.Id}"
                    : UrlHelper.WebUrl(document.Url) ?? postUrl;
                string? thumbnail = document.Preview.Get("photo").Get("sizes").Image()
                    ?? UrlHelper.WebUrl(document.Preview.Get("video").String("src"));
                string extension = document.Ext?.ToLowerInvariant() ?? "";
                if (extension == "gif")
                    AddMedia(new VkMedia("GIF", docUrl, thumbnail, [document.Url], Size: document.Size, IsGif: true));
                else if (extension == "webm")
                    AddMedia(new VkMedia("Видео", docUrl, thumbnail, [document.Url], Size: document.Size, IsWebm: true));
                else
                {
                    AddLink("📄 Документ", document.Title, UrlHelper.WebUrl(document.Url) ?? docUrl);
                    if (extension is "png" or "jpg" or "jpeg" or "webp")
                        _builder.AddImage(document.Url);
                }
                break;
            case "video":
            case "clip":
                string id = MediaId(data);
                string mediaPath = attachment.Type == "clip" ? "clip" : "video";
                AddVideo(data, attachment.Type == "clip" ? "Клип" : "Видео",
                    id.Length == 0 ? postUrl : $"https://vk.com/{mediaPath}{id}", canExtract: id.Length > 0);
                break;
            case "story":
                if (MediaId(data).Length > 0)
                    await AddStoryAsync(data, lookup: true);
                else
                    AddLink("📖 История VK", "Открыть запись", postUrl);
                break;
            case "article":
            case "link":
                string? url = UrlHelper.WebUrl(data.String("url") ?? data.String("view_url") ?? data.Get("link").String("url"));
                bool article = attachment.Type == "article"
                    || url != null && Uri.TryCreate(url, UriKind.Absolute, out var uri)
                    && UrlHelper.IsVkPage(uri) && uri.AbsolutePath.StartsWith("/@", StringComparison.Ordinal);
                if (article && url != null && !_articles.Add(url))
                    break;
                AddLink(article ? "📰 Статья VK" : "🔗 Ссылка", data.String("title") ?? (article ? "Читать в VK" : url), url ?? postUrl);
                if (data.String("description") is { Length: > 0 } description)
                    _builder.AddText("\n" + DiscordEmbedBuilder.Limit(description, 300, "…"));
                _builder.AddImage(data.Get("photo").Get("sizes").Image() ?? data.Get("image").Image()
                    ?? data.Get("photo").String("url") ?? data.String("image_url"));
                if (url != null)
                    await AddStoryLinksAsync(url);
                break;
            case "album":
            case "video_playlist":
                string albumId = MediaId(data);
                string kind = attachment.Type == "album" ? "🖼️ Фотоальбом" : "🎞️ Видеоплейлист";
                string path = attachment.Type == "album" ? "https://vk.com/album" : "https://vkvideo.ru/playlist/";
                AddLink(kind, data.String("title"), albumId.Length == 0 ? postUrl : path + albumId);
                _builder.AddImage(data.Get("thumb").Get("sizes").Image() ?? data.Get("image").Image());
                break;
            default:
                AddLink("📎 Вложение", attachment.Type, postUrl);
                break;
        }
    }

    internal async Task AddStoryAsync(JsonElement story, bool lookup = false, string? id = null)
    {
        id ??= MediaId(story);
        if (id.Length == 0 || !_stories.Add(id))
            return;
        string url = "https://vk.com/story" + id;
        if (lookup && !story.Flag("is_expired") && !story.Flag("is_deleted")
            && story.Get("photo").ValueKind != JsonValueKind.Object && story.Get("video").ValueKind != JsonValueKind.Object)
        {
            try { story = (await VkApiService.GetStoriesAsync(bot, id)).FirstOrDefault(); }
            catch (Exception ex) when (ex is HttpRequestException or JsonException or InvalidOperationException or OperationCanceledException)
            {
                Logger.LogWarning("[{Group}] Story {Story} could not be retrieved ({Error})", bot.IdFromLog, id, ex.GetType().Name);
            }
        }

        if (story.Flag("is_expired") || story.Flag("is_deleted") || story.ValueKind != JsonValueKind.Object)
            AddLink("📖 История VK", "История недоступна", url);
        else if (story.Get("video") is { ValueKind: JsonValueKind.Object } video)
            AddVideo(video, "Видеоистория", url, canExtract: false);
        else if (story.Get("photo").Get("sizes").Image() is { } photo)
            AddMedia(new VkMedia("Фотоистория", url, photo, [photo], IsPhoto: true));
        else if (story.String("type") == "video")
            AddVideo(default, "Видеоистория", url, canExtract: false);
        else
            AddLink("📖 История VK", "Открыть в VK", url);
        if (UrlHelper.WebUrl(story.Get("link").String("url")) is { } link)
            AddLink("🔗 Ссылка из истории", story.Get("link").String("text"), link);
    }

    private async Task AddStoryLinksAsync(string text)
    {
        // shortcut: resolve up to three distinct links per post, expand if longer story lists become common.
        foreach (Match match in StoryLinks.Matches(text).Cast<Match>().Take(3))
            if (_stories.Count < 3)
                await AddStoryAsync(default, lookup: true, id: match.Groups[1].Value);
    }

    private void AddVideo(JsonElement video, string label, string url, bool canExtract)
    {
        var files = video.Get("files");
        bool live = video.Flag("live") || video.Flag("is_upcoming");
        string[] links = live ? [] : new[] { "mp4_720", "mp4_480", "mp4_360", "mp4_240", "mp4_1080", "mp4_144" }
            .Select(key => files.String(key)).OfType<string>().ToArray();
        string? thumbnail = video.Get("image").Image() ?? video.Get("first_frame").Image()
            ?? UrlHelper.WebUrl(video.String("photo_800") ?? video.String("photo_320"));
        AddMedia(new VkMedia(label, url, thumbnail, links, video.Number("duration"),
            CanExtract: canExtract && !live));
    }

    private void AddMedia(VkMedia media)
    {
        if (_media.Any(item => item.Url == media.Url && item.Label == media.Label))
            return;
        AddLink(media.IsPhoto ? "📖 " + media.Label : "▶ " + media.Label, "Открыть в VK", media.Url);
        _media.Add(media);
    }

    private void AddLink(string label, string? title, string url)
    {
        string text = string.IsNullOrWhiteSpace(title) ? "Открыть" : title.Trim();
        text = DiscordEmbedBuilder.Limit(text, 150, "…").Replace("\r", "").Replace("\n", " ")
            .Replace("[", "\\[").Replace("]", "\\]");
        _builder.AddText($"\n- {label} · [{text}]({UrlHelper.MarkdownUrl(url) ?? source})");
    }

    private static string MediaId(JsonElement value) =>
        value.Number("id") is not 0 and var id && value.Number("owner_id") is not 0 and var owner
            ? $"{owner}_{id}" : "";

    private static string Format(string text) => TextHelper.VkTagsToDiscord(TextHelper.VkDomainsToDiscord(text));
}
