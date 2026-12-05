using System.Text.Json;
using Microsoft.Extensions.Logging;
using VkToDiscordReplication.Models;
using VkToDiscordReplication.Models.Discord;
using VkToDiscordReplication.Models.VKAPI.LongPollUpdate;
using VkToDiscordReplication.Module;
using VkToDiscordReplication.Helpers;

namespace VkToDiscordReplication.Service;

internal static class VkPostPublisher
{
    private static readonly ILogger Logger = LoggerService.GetLogger(nameof(VkPostPublisher));

    private sealed record PreparedMedia(VkMedia Media, string? File, string? Thumbnail, string? Preview);

    internal static async Task<bool> PublishPostAsync(BotProfile bot, GetLongPollUpdateItemObject post)
    {
        string url = VkPostRenderer.PostUrl(post, -long.Parse(bot.Config.GroupId));
        var renderer = new VkPostRenderer(bot, url);
        await renderer.AddPostAsync(post);
        return await PublishAsync(bot, renderer, AlertTextHelper.Render(bot.Config.AlertText, bot.Config.AlertTags, [post.Text]));
    }

    internal static async Task<bool> PublishStoryAsync(BotProfile bot, JsonElement story)
    {
        var renderer = new VkPostRenderer(bot, VkPostRenderer.StoryUrl(story));
        await renderer.AddStoryAsync(story);
        return await PublishAsync(bot, renderer, "");
    }

    private static async Task<bool> PublishAsync(BotProfile bot, VkPostRenderer renderer, string alert)
    {
        if (renderer.Media.Count == 0)
            return await DiscordService.SendWebhookAsync(bot.Config.DiscordWebhook, bot.IdFromLog, renderer.Builder.Build(alert, []), []) is null;

        DirectoryInfo? temp = null;
        try
        {
            temp = Directory.CreateTempSubdirectory("VkToDiscord-");
            var service = new VkMediaService(temp.FullName, bot.Config);
            var prepared = new List<PreparedMedia>();
            using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(75));
            long available = DiscordService.RequestFileBudget - 2 * 1024 * 1024;
            // shortcut: the first nine media get previews, remaining items retain their source links.
            foreach (var media in renderer.Media.Take(9))
            {
                var (file, thumbnail) = await service.DownloadAsync(media, available, timeout.Token);
                if (file != null)
                    available -= new FileInfo(file).Length;
                string? preview = file == null && !media.IsPhoto
                    ? await service.PreviewAsync(media, thumbnail, null) : null;
                prepared.Add(new PreparedMedia(media, file, thumbnail, preview));
            }

            var (embed, files) = RenderMedia(renderer, alert, prepared, previewsOnly: false);
            var status = await DiscordService.SendWebhookAsync(bot.Config.DiscordWebhook, bot.IdFromLog, embed, files);
            if (DiscordService.IsUploadRejection(status) && prepared.Any(item => item.File != null))
            {
                for (int i = 0; i < prepared.Count; i++)
                {
                    var item = prepared[i];
                    if (item.File != null && !item.Media.IsPhoto)
                        prepared[i] = item with { Preview = await service.PreviewAsync(item.Media, item.Thumbnail, item.File) };
                }
                (embed, files) = RenderMedia(renderer, alert, prepared, previewsOnly: true);
                status = await DiscordService.SendWebhookAsync(bot.Config.DiscordWebhook, bot.IdFromLog, embed, files);
            }

            if (DiscordService.IsUploadRejection(status) && files.Count != 0)
                status = await DiscordService.SendWebhookAsync(bot.Config.DiscordWebhook, bot.IdFromLog, renderer.Builder.Build(alert, []), []);

            return status is null;
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            Logger.LogWarning("[{Group}] Media preparation failed ({Error})", bot.IdFromLog, ex.GetType().Name);
            return await DiscordService.SendWebhookAsync(bot.Config.DiscordWebhook, bot.IdFromLog, renderer.Builder.Build(alert, []), []) is null;
        }
        finally
        {
            try { temp?.Delete(recursive: true); }
            catch (IOException) { Logger.LogWarning("Temporary media could not be removed"); }
            catch (UnauthorizedAccessException) { Logger.LogWarning("Temporary media could not be removed"); }
        }
    }

    private static (DiscordEmbed, List<DiscordService.Upload>) RenderMedia(VkPostRenderer renderer, string alert,
        IReadOnlyList<PreparedMedia> prepared, bool previewsOnly)
    {
        var embeds = new List<DiscordEmbedItem>();
        var uploads = new List<DiscordService.Upload>();
        long remaining = DiscordService.RequestFileBudget - 512 * 1024;
        if (!previewsOnly)
            remaining -= prepared.Where(item => item.File != null).Sum(item => new FileInfo(item.File!).Length);
        for (int i = 0; i < prepared.Count; i++)
        {
            var item = prepared[i];
            string? image = null;
            if (!previewsOnly && item.File != null)
            {
                string prefix = item.Media.IsPhoto ? "story" : item.Media.IsGif ? "animation" : "video";
                string extension = item.Media.IsPhoto ? VkMediaService.PhotoExtension(item.File)! : Path.GetExtension(item.File);
                var upload = new DiscordService.Upload(item.File, $"{prefix}-{i + 1}{extension}");
                uploads.Add(upload);
                if (item.Media.IsPhoto)
                    image = "attachment://" + upload.Name;
            }
            else if (item.Media.IsPhoto)
            {
                image = item.Thumbnail;
            }
            else if (item.Preview is { } preview)
            {
                var upload = uploads.Find(file => file.Path == preview);
                if (upload == null && uploads.Count < DiscordService.MaxFiles)
                {
                    long bytes = new FileInfo(preview).Length;
                    if (bytes <= remaining)
                    {
                        upload = new DiscordService.Upload(preview, $"preview-{i + 1}{Path.GetExtension(preview)}");
                        uploads.Add(upload);
                        remaining -= bytes;
                    }
                }
                if (upload != null)
                    image = "attachment://" + upload.Name;
            }

            if (image != null)
                embeds.Add(new DiscordEmbedItem
                {
                    Title = item.Media.Label + " · открыть в VK",
                    Url = item.Media.Url,
                    Image = new DiscordEmbedImage { Url = image }
                });
        }
        return (renderer.Builder.Build(alert, embeds), uploads);
    }

}
