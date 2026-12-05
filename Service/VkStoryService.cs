using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using Microsoft.Extensions.Logging;
using VkToDiscordReplication.Helpers;
using VkToDiscordReplication.Models;
using VkToDiscordReplication.Models.VKAPI.LongPollUpdate;

namespace VkToDiscordReplication.Service;

internal sealed class VkStoryService
{
    private static readonly ILogger Logger = LoggerService.GetLogger(nameof(VkStoryService));
    private static readonly TimeSpan Interval = TimeSpan.FromMinutes(5);

    private readonly string _directory = Path.GetDirectoryName(ConfigService.ConfigPath)!;
    private readonly string _destination;
    private readonly string _postHistoryPath;
    private readonly SemaphoreSlim _publication = new(1, 1);
    private readonly TimeProvider _clock;
    private readonly Func<BotProfile, Task<IReadOnlyList<JsonElement>>> _getStories;
    private readonly HashSet<string> _publishedPosts = new(StringComparer.Ordinal);
    private readonly List<string> _pendingPosts = new();
    private readonly Dictionary<long, StoryFeed> _feeds = new();
    private long _lastWallPublication;
    private bool _postHistoryLoaded;

    private sealed class StoryFeed
    {
        internal Dictionary<long, long>? Handled;
        internal long? LastCheck;
        internal bool HasUnsavedChanges;
    }

    internal VkStoryService(string webhook, TimeProvider? clock = null,
        Func<BotProfile, Task<IReadOnlyList<JsonElement>>>? getStories = null)
    {
        _destination = Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(webhook)))[..16];
        _postHistoryPath = Path.Combine(_directory, $"wall-posts-{_destination}.txt");
        _clock = clock ?? TimeProvider.System;
        _lastWallPublication = _clock.GetTimestamp();
        _getStories = getStories ?? (bot => VkApiService.GetStoriesAsync(bot));
    }

    internal async Task<bool> PublishWallPostAsync(BotProfile bot, long groupId, GetLongPollUpdateItemObject post)
    {
        await _publication.WaitAsync();
        try
        {
            if (!await VkPostPublisher.PublishPostAsync(bot, post))
                return false;

            Interlocked.Exchange(ref _lastWallPublication, _clock.GetTimestamp());
            long ownerId = post.OwnerId != 0 ? post.OwnerId : -groupId;
            string key = PostKey(ownerId, post.Id);
            if (post.Id > 0 && _publishedPosts.Add(key))
                _pendingPosts.Add(key);
            await SavePostHistoryAsync(bot);
            return true;
        }
        finally
        {
            _publication.Release();
        }
    }

    internal async Task CheckIfDueAsync(BotProfile bot, long groupId)
    {
        if (_clock.GetElapsedTime(Interlocked.Read(ref _lastWallPublication)) < Interval)
            return;

        await _publication.WaitAsync();
        try
        {
            if (_clock.GetElapsedTime(Interlocked.Read(ref _lastWallPublication)) < Interval)
                return;

            if (!_feeds.TryGetValue(groupId, out var feed))
                _feeds.Add(groupId, feed = new StoryFeed());

            if (feed.LastCheck is { } lastCheck && _clock.GetElapsedTime(lastCheck) < Interval)
                return;

            try
            {
                await PollAsync(bot, groupId, feed);
            }
            catch (Exception ex)
            {
                Logger.LogWarning("[{Group}] Story polling failed ({Error})", bot.IdFromLog,
                    ex is InvalidOperationException ? ex.Message : ex.GetType().Name);
            }
            finally
            {
                feed.LastCheck = _clock.GetTimestamp();
            }
        }
        finally
        {
            _publication.Release();
        }
    }

    private async Task PollAsync(BotProfile bot, long groupId, StoryFeed feed)
    {
        string path = Path.Combine(_directory, $"stories-{groupId}-{_destination}.json");
        var handled = feed.Handled ??= File.Exists(path)
            ? JsonSerializer.Deserialize<Dictionary<long, long>>(await File.ReadAllTextAsync(path))
                ?? throw new JsonException("Invalid story state.")
            : new Dictionary<long, long>();

        if (!_postHistoryLoaded)
        {
            if (File.Exists(_postHistoryPath))
            {
                var records = await File.ReadAllLinesAsync(_postHistoryPath);
                _publishedPosts.UnionWith(records.Where(record => record.EndsWith(';')).Select(record => record[..^1]));
            }
            _postHistoryLoaded = true;
        }
        await SavePostHistoryAsync(bot);
        if (feed.HasUnsavedChanges)
        {
            await ConfigService.WriteAtomicallyAsync(path, JsonSerializer.Serialize(handled));
            feed.HasUnsavedChanges = false;
        }

        var stories = await _getStories(bot);
        foreach (var story in stories.OrderBy(story => story.Number("date")).ThenBy(story => story.Number("id")))
        {
            long id = story.Number("id");
            if (id <= 0 || story.Number("owner_id") != -groupId || story.Flag("is_deleted") || story.Flag("is_expired")
                || handled.ContainsKey(id))
                continue;

            bool duplicate = ReferencesPublishedPost(story);
            if (!duplicate)
            {
                try
                {
                    if (!await VkPostPublisher.PublishStoryAsync(bot, story))
                        continue;
                }
                catch (Exception ex)
                {
                    Logger.LogWarning("[{Group}] VK story {Story} failed ({Error})", bot.IdFromLog, id, ex.GetType().Name);
                    continue;
                }
            }

            long now = _clock.GetUtcNow().ToUnixTimeSeconds();
            handled[id] = now;
            foreach (long old in handled.Where(pair => now - pair.Value > 7 * 86400).Select(pair => pair.Key).ToArray())
                handled.Remove(old);
            feed.HasUnsavedChanges = true;
            await ConfigService.WriteAtomicallyAsync(path, JsonSerializer.Serialize(handled));
            feed.HasUnsavedChanges = false;

            if (duplicate)
                Logger.LogInformation("[{Group}] Skipped VK story {Story} sharing a published post", bot.IdFromLog, id);
            else
                Logger.LogInformation("[{Group}] Replicated VK story {Story}", bot.IdFromLog, id);
        }
    }

    private bool ReferencesPublishedPost(JsonElement story)
    {
        var stickers = story.Get("clickable_stickers");
        var items = stickers.ValueKind == JsonValueKind.Array ? stickers : stickers.Get("clickable_stickers");
        foreach (var sticker in items.Items())
        {
            long ownerId = sticker.Number("post_owner_id");
            long postId = sticker.Number("post_id");
            if (sticker.String("type") == "post" && ownerId != 0 && postId > 0
                && _publishedPosts.Contains(PostKey(ownerId, postId)))
                return true;
        }
        return false;
    }

    private async Task SavePostHistoryAsync(BotProfile bot)
    {
        if (_pendingPosts.Count == 0)
            return;

        try
        {
            // Delimit complete records so a partial append cannot match a different post ID.
            string records = "\n" + string.Concat(_pendingPosts.Select(post => post + ";\n"));
            await File.AppendAllTextAsync(_postHistoryPath, records);
            _pendingPosts.Clear();
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            Logger.LogWarning("[{Group}] Published wall posts could not be saved ({Error})", bot.IdFromLog, ex.GetType().Name);
        }
    }

    private static string PostKey(long ownerId, long postId) => FormattableString.Invariant($"{ownerId}_{postId}");
}
