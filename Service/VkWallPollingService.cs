using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using Microsoft.Extensions.Logging;
using VkToDiscordReplication.Helpers;
using VkToDiscordReplication.Models;
using VkToDiscordReplication.Models.VKAPI.LongPollUpdate;

namespace VkToDiscordReplication.Service;

internal sealed class VkWallPollingService
{
    private static readonly ILogger Logger = LoggerService.GetLogger(nameof(VkWallPollingService));

    internal sealed class State
    {
        public long StartedAt { get; set; }
        public HashSet<long> Delivered { get; set; } = [];
    }

    internal static bool ShouldPublish(JsonElement post, State state) =>
        post.Number("date") >= state.StartedAt && post.Number("id") > 0
        && !state.Delivered.Contains(post.Number("id"));

    internal async Task RunAsync(BotProfile bot, long groupId, VkStoryService stories)
    {
        string destination = Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(bot.Config.DiscordWebhook)))[..16];
        string path = Path.Combine(Path.GetDirectoryName(ConfigService.ConfigPath)!, $"wall-poll-{groupId}-{destination}.json");
        State? state = null;
        long startedAt = DateTimeOffset.UtcNow.ToUnixTimeSeconds();
        Logger.LogInformation("[{Group}] Reading VK wall every 30 seconds", bot.IdFromLog);
        while (true)
        {
            try
            {
                state ??= File.Exists(path)
                    ? JsonSerializer.Deserialize<State>(await File.ReadAllTextAsync(path))
                        ?? throw new JsonException("Invalid wall polling state")
                    : new State { StartedAt = startedAt };
                if (state.StartedAt <= 0 || state.Delivered == null)
                    throw new JsonException("Invalid wall polling state");
                await ConfigService.WriteAtomicallyAsync(path, JsonSerializer.Serialize(state));
                var pending = new Dictionary<long, JsonElement>();
                int offset = 0;
                bool more;
                do
                {
                    string url = UrlHelper.SetQueryFromUrl("https://api.vk.com/method/wall.get", new()
                    {
                        { "access_token", bot.Config.WallAccessToken },
                        { "v", bot.Config.LongpollVersion },
                        { "owner_id", (-groupId).ToString() },
                        { "filter", "owner" },
                        { "count", "100" },
                        { "offset", offset.ToString() }
                    });
                    using var json = JsonDocument.Parse(await HttpService.GetAsync(url, TimeSpan.FromSeconds(15)));
                    if (json.RootElement.Get("error") is { ValueKind: JsonValueKind.Object } error)
                        throw new InvalidOperationException($"wall.get returned VK error {error.Number("error_code")}");
                    var items = json.RootElement.Get("response").Get("items");
                    if (items.ValueKind != JsonValueKind.Array)
                        throw new JsonException("wall.get response.items is missing");
                    foreach (var post in items.Items())
                        if (ShouldPublish(post, state))
                            pending[post.Number("id")] = post.Clone();
                    offset += items.GetArrayLength();
                    // A pinned old post can precede newer posts on the first page.
                    more = items.GetArrayLength() == 100
                        && items.Items().Any(post => post.Number("date") >= state.StartedAt);
                } while (more);

                foreach (var raw in pending.Values.OrderBy(post => post.Number("date")).ThenBy(post => post.Number("id")))
                {
                    var post = raw.Deserialize<GetLongPollUpdateItemObject>()!;
                    if (!await stories.PublishWallPostAsync(bot, groupId, post))
                        break;
                    state.Delivered.Add(post.Id);
                    await ConfigService.WriteAtomicallyAsync(path, JsonSerializer.Serialize(state));
                    Logger.LogInformation("[{Group}] Replicated VK wall post {Post}", bot.IdFromLog, post.Id);
                }
            }
            catch (Exception ex) when (ex is HttpRequestException or OperationCanceledException or JsonException
                or IOException or UnauthorizedAccessException or InvalidOperationException)
            {
                Logger.LogWarning("[{Group}] Wall polling failed ({Error})", bot.IdFromLog,
                    ex is InvalidOperationException ? ex.Message : ex.GetType().Name);
            }
            await Task.Delay(TimeSpan.FromSeconds(30));
        }
    }
}
