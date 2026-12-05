using System.Text;
using System.Text.Json;
using Microsoft.Extensions.Logging;
using VkToDiscordReplication.Helpers;
using VkToDiscordReplication.Models.Config;
using VkToDiscordReplication.Models.Discord;
using VkToDiscordReplication.Module;

namespace VkToDiscordReplication.Service;

internal sealed class TelegramPostPublisher(TelegramLinkConfig link, TelegramApiService api, long channelId)
{
    private static readonly ILogger Logger = LoggerService.GetLogger(nameof(TelegramPostPublisher));
    private readonly string _source = FormattableString.Invariant($"Telegram {channelId}");

    private static readonly (string Key, string Label, string Extension)[] MediaTypes =
    [
        ("photo", "Фото", ".jpg"),
        ("animation", "Анимация", ".mp4"),
        ("video", "Видео", ".mp4"),
        ("video_note", "Видеосообщение", ".mp4"),
        ("audio", "Аудио", ".mp3"),
        ("voice", "Голосовое сообщение", ".ogg"),
        ("sticker", "Стикер", ".webp"),
        ("document", "Документ", "")
    ];

    internal async Task<bool> PublishAsync(IReadOnlyList<JsonElement> posts, CancellationToken token)
    {
        var first = posts[0];
        var chat = first.Get("chat");
        string url = PostUrl(channelId, chat.String("username"), first.Number("message_id"));
        string author = string.IsNullOrWhiteSpace(link.CustomName) ? chat.String("title") ?? "Telegram" : link.CustomName;
        var builder = new DiscordEmbedBuilder(url, author, link.CustomAvatar,
            ColorHelper.ConvertHexToInt(link.EmbedColor), "Открыть в Telegram");
        var text = posts.Select(RenderText).Where(part => part.Length > 0).ToList();
        var media = posts.SelectMany(post => MediaTypes
            .Where(type => post.Get(type.Key).ValueKind is JsonValueKind.Array or JsonValueKind.Object)
            .Take(1).Select(type => (Post: post, type.Key, type.Label, type.Extension))).ToArray();
        if (text.Count == 0 && media.Length == 0)
            return true;

        if (text.Count > 0)
            builder.AddText(string.Join("\n\n", text));

        string alert = AlertTextHelper.Render(link.AlertText, link.AlertTags,
            posts.SelectMany(post => new[] { post.String("text"), post.String("caption") }));
        var files = new List<DiscordService.Upload>();
        var photos = new List<DiscordEmbedItem>();
        DirectoryInfo? temporary = null;
        try
        {
            long available = DiscordService.RequestFileBudget - 512 * 1024;
            long fileLimit = Math.Min(DiscordService.FileLimit(link.DiscordUploadLimitMiB), TelegramApiService.DownloadLimit);
            foreach (var item in media)
            {
                token.ThrowIfCancellationRequested();
                string itemUrl = PostUrl(channelId, chat.String("username"), item.Post.Number("message_id"));
                long limit = Math.Min(available, fileLimit);
                var file = item.Post.Get(item.Key);
                if (item.Key == "photo")
                    file = file.Items().Where(photo => photo.Number("file_size") <= limit)
                        .OrderByDescending(photo => photo.Number("width")).FirstOrDefault();

                if (limit > 0 && files.Count < DiscordService.MaxFiles &&
                    file.Number("file_size") <= limit && file.String("file_id") is { Length: > 0 } id)
                {
                    temporary ??= Directory.CreateTempSubdirectory("TelegramToDiscord-");
                    string path = Path.Combine(temporary.FullName, Guid.NewGuid().ToString("N"));
                    bool spoiler = item.Post.Flag("has_media_spoiler");
                    string name = FileName(file, item.Extension, files.Count + 1, spoiler);
                    if (await TryDownloadAsync(id, path, limit, token))
                    {
                        files.Add(new DiscordService.Upload(path, name));
                        available -= new FileInfo(path).Length;
                        if (item.Key == "photo" && !spoiler)
                            photos.Add(new DiscordEmbedItem
                            {
                                Url = itemUrl,
                                Image = new DiscordEmbedImage { Url = "attachment://" + name }
                            });
                        continue;
                    }
                }

                builder.AddText($"\n[{item.Label} в Telegram]({itemUrl})");
            }

            var embed = builder.Build(alert, photos.Skip(1).ToArray());
            if (photos.Count > 0)
                embed.Embeds![0].Image = photos[0].Image;

            var status = await DiscordService.SendWebhookAsync(link.DiscordWebhook, _source, embed, files);
            if (files.Count > 0 && DiscordService.IsUploadRejection(status))
            {
                embed.Embeds![0].Image = null;
                status = await DiscordService.SendWebhookAsync(link.DiscordWebhook, _source, builder.Build(alert, []), []);
            }
            return status is null;
        }
        finally
        {
            try { temporary?.Delete(recursive: true); }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
            {
                Logger.LogWarning("[{Source}] Temporary media could not be removed", _source);
            }
        }
    }

    private async Task<bool> TryDownloadAsync(string id, string path, long limit, CancellationToken token)
    {
        try { return await api.DownloadAsync(id, path, limit, token); }
        catch (OperationCanceledException) when (!token.IsCancellationRequested) { return false; }
    }

    internal static string PostUrl(long channelId, string? username, long postId) =>
        string.IsNullOrEmpty(username)
            ? FormattableString.Invariant($"https://t.me/c/{-(channelId + 1_000_000_000_000L)}/{postId}")
            : FormattableString.Invariant($"https://t.me/{Uri.EscapeDataString(username)}/{postId}");

    private static string FileName(JsonElement file, string extension, int index, bool spoiler)
    {
        if (file.String("mime_type") is "image/gif") extension = ".gif";
        else if (file.String("mime_type") is "audio/mp4") extension = ".m4a";
        else if (file.String("mime_type") is "audio/ogg") extension = ".ogg";
        else if (file.Flag("is_video")) extension = ".webm";
        else if (file.Flag("is_animated")) extension = ".tgs";

        string original = file.String("file_name") ?? "";
        int separator = original.LastIndexOfAny(['/', '\\']);
        original = original[(separator + 1)..];
        int dot = original.LastIndexOf('.');
        if (dot >= 0 && original.Length - dot is > 1 and <= 12 && original[(dot + 1)..].All(char.IsAsciiLetterOrDigit))
        {
            extension = original[dot..];
            original = original[..dot];
        }
        string name = new(original.Select(ch => char.IsLetterOrDigit(ch) || ch is '.' or '-' or '_' ? ch : '_').ToArray());
        name = DiscordEmbedBuilder.Limit(name.Trim('.', '_'), 80);
        string prefix = spoiler ? "SPOILER_telegram" : "telegram";
        return FormattableString.Invariant($"{prefix}-{index}{(name.Length == 0 ? "" : "-" + name)}{extension}");
    }

    private static string RenderText(JsonElement post)
    {
        var parts = new List<string>();
        if (post.String("text") is { Length: > 0 } text)
            parts.Add(FormatText(text, post.Get("entities")));
        if (post.String("caption") is { Length: > 0 } caption)
            parts.Add(FormatText(caption, post.Get("caption_entities")));

        var poll = post.Get("poll");
        if (poll.String("question") is { } question)
        {
            var options = poll.Get("options").Items().Select(option => "• " + option.String("text"));
            parts.Add("📊 " + question + "\n" + string.Join("\n", options));
        }

        var origin = post.Get("forward_origin").Get("chat");
        if (origin.String("title") is { } title)
            parts.Add($"Переслано из {title}");

        foreach (var button in post.Get("reply_markup").Get("inline_keyboard").Items().SelectMany(row => row.Items()))
        {
            if (button.String("text") is { Length: > 0 } label && UrlHelper.MarkdownUrl(button.String("url")) is { } url)
                parts.Add($"[{label.Replace("[", "\\[").Replace("]", "\\]")}]({url})");
        }

        if (parts.Count == 0 && new[] { "paid_media", "game", "story", "contact", "dice", "venue", "location", "checklist" }
            .Any(key => post.Get(key).ValueKind == JsonValueKind.Object))
            parts.Add("Вложение доступно в Telegram.");

        return string.Join("\n\n", parts);
    }

    internal static string FormatText(string text, JsonElement entities)
    {
        var markers = new List<(int At, int Other, bool Close, int Order, string Value)>();
        foreach (var entity in entities.Items())
        {
            long start = entity.Number("offset"), length = entity.Number("length");
            if (start < 0 || start > text.Length || length <= 0 || length > text.Length - start)
                continue;

            var (open, close) = entity.String("type") switch
            {
                "bold" => ("**", "**"),
                "italic" => ("*", "*"),
                "underline" => ("__", "__"),
                "strikethrough" => ("~~", "~~"),
                "spoiler" => ("||", "||"),
                "text_link" when UrlHelper.MarkdownUrl(entity.String("url")) is { } url => ("[", $"]({url})"),
                _ => ("", "")
            };
            if (open.Length == 0)
                continue;

            int order = markers.Count;
            markers.Add(((int)start, (int)(start + length), false, order, open));
            markers.Add(((int)(start + length), (int)start, true, order, close));
        }

        var result = new StringBuilder(text.Length);
        int position = 0;
        foreach (var marker in markers.OrderBy(marker => marker.At).ThenBy(marker => !marker.Close)
            .ThenByDescending(marker => marker.Other).ThenBy(marker => marker.Close ? -marker.Order : marker.Order))
        {
            result.Append(text, position, marker.At - position).Append(marker.Value);
            position = marker.At;
        }
        return result.Append(text, position, text.Length - position).ToString();
    }
}
