using System.Text.Json;
using VkToDiscordReplication.Helpers;
using VkToDiscordReplication.Models;
using VkToDiscordReplication.Models.VKAPI.GetById;
using VkToDiscordReplication.Models.VKAPI.LongPollServer;
using VkToDiscordReplication.Models.VKAPI.LongPollUpdate;

namespace VkToDiscordReplication.Service
{
    internal static class VkApiService
    {
        internal static async Task<JsonElement> GetLongPollSettingsAsync(BotProfile bot)
        {
            string url = UrlHelper.SetQueryFromUrl("https://api.vk.com/method/groups.getLongPollSettings", new()
            {
                { "access_token", bot.Config.AccessToken },
                { "group_id", bot.Config.GroupId },
                { "v", string.IsNullOrWhiteSpace(bot.Config.LongpollVersion) ? "5.150" : bot.Config.LongpollVersion }
            });
            using var json = JsonDocument.Parse(await HttpService.GetAsync(url, TimeSpan.FromSeconds(5)));
            return json.RootElement.Clone();
        }

        public static async Task<GetLongPollServerItem> GetLongPollServerAsync(BotProfile bot)
        {
            string apiUrl = UrlHelper.SetQueryFromUrl(
                "https://api.vk.com/method/groups.getLongPollServer",
                new System.Collections.Specialized.NameValueCollection
                {
                    { "access_token", bot.Config.AccessToken },
                    { "group_id", bot.Config.GroupId },
                    { "v", string.IsNullOrWhiteSpace(bot.Config.LongpollVersion) ? "5.150" : bot.Config.LongpollVersion },
                    { "lp_version", string.IsNullOrWhiteSpace(bot.Config.LpVersion) ? "3" : bot.Config.LpVersion },
                    { "need_pts", string.IsNullOrWhiteSpace(bot.Config.NeedPts) ? "0" : bot.Config.NeedPts }
                }
            );

            string responseJson = await HttpService.GetAsync(apiUrl);
            var responseObject = JsonSerializer.Deserialize<GetLongPollServerResponse>(responseJson);

            if (responseObject == null)
                throw new NullReferenceException(nameof(responseObject));

            if (responseObject.Response == null)
                throw new NullReferenceException(nameof(responseObject.Response));

            if (string.IsNullOrEmpty(responseObject.Response.Key))
                throw new NullReferenceException(nameof(responseObject.Response.Key));

            if (string.IsNullOrEmpty(responseObject.Response.Server))
                throw new NullReferenceException(nameof(responseObject.Response.Server));

            if (string.IsNullOrEmpty(responseObject.Response.Ts))
                throw new NullReferenceException(nameof(responseObject.Response.Ts));

            return responseObject.Response;
        }

        public static async Task<GetLongPollUpdateResponse?> GetLongPollUpdateAsync(GetLongPollServerItem longPollData)
        {
            string apiUrl = UrlHelper.SetQueryFromUrl(
                longPollData.Server,
                new System.Collections.Specialized.NameValueCollection
                {
                    { "act", "a_check" },
                    { "wait", "25" },
                    { "key", longPollData.Key },
                    { "ts", longPollData.Ts },
                    { "mode", "8" },
                    { "version", "3" },
                }
            );

            string? responseJson = null;
            
            try
            {
                responseJson = await HttpService.GetAsync(apiUrl, TimeSpan.FromSeconds(35));
            }
            catch (TaskCanceledException)
            {
                return null;
            }

            if (string.IsNullOrEmpty(responseJson))
                throw new NullReferenceException(nameof(responseJson));

            var responseObject = JsonSerializer.Deserialize<GetLongPollUpdateResponse>(responseJson);
            if (responseObject == null)
                throw new NullReferenceException(nameof(responseObject));

            return responseObject;
        }

        public static async Task<GetByIdGroupItem?> GetByIdAsync(BotProfile bot)
        {
            string apiUrl = UrlHelper.SetQueryFromUrl(
                "https://api.vk.com/method/groups.getById",
                new System.Collections.Specialized.NameValueCollection
                {
                    { "access_token", bot.Config.AccessToken },
                    { "group_id", bot.Config.GroupId },
                    { "v", string.IsNullOrWhiteSpace(bot.Config.LongpollVersion) ? "5.150" : bot.Config.LongpollVersion }
                }
            );

            string responseJson = await HttpService.GetAsync(apiUrl, TimeSpan.FromSeconds(90));
            var responseObject = JsonSerializer.Deserialize<GetByIdResponse>(responseJson);

            if (responseObject == null)
                throw new NullReferenceException(nameof(responseObject));

            if (responseObject.Response == null)
                throw new NullReferenceException(nameof(responseObject.Response));

            if (responseObject.Response.Groups.Count == 0)
                throw new NullReferenceException(nameof(responseObject.Response.Groups));

            return responseObject.Response.Groups[0];
        }

        internal static async Task<IReadOnlyList<JsonElement>> GetStoriesAsync(BotProfile bot, string? id = null)
        {
            long ownerId = -long.Parse(bot.Config.GroupId);
            string method = id == null ? "stories.get" : "stories.getById";
            string url = UrlHelper.SetQueryFromUrl("https://api.vk.com/method/" + method, new()
            {
                { "access_token", bot.Config.AccessToken },
                { "v", string.IsNullOrWhiteSpace(bot.Config.LongpollVersion) ? "5.150" : bot.Config.LongpollVersion },
                { "owner_id", id == null ? ownerId.ToString() : null },
                { "stories", id }
            });
            using var json = JsonDocument.Parse(await HttpService.GetAsync(url, TimeSpan.FromSeconds(15)));
            if (json.RootElement.Get("error") is { ValueKind: JsonValueKind.Object } error)
                throw new InvalidOperationException($"VK {method} returned error {error.Number("error_code")}.");

            var response = json.RootElement.Get("response");
            if (response.ValueKind is not (JsonValueKind.Object or JsonValueKind.Array))
                throw new JsonException($"VK {method} response is missing.");

            return ReadStories(response).Select(story => story.Clone()).ToArray();
        }

        internal static IEnumerable<JsonElement> ReadStories(JsonElement node)
        {
            if (node.ValueKind == JsonValueKind.Array)
                return node.Items().SelectMany(ReadStories);
            if (node.Number("id") != 0 && node.Number("owner_id") != 0)
                return [node];
            return ReadStoryChildren(node);
        }

        private static IEnumerable<JsonElement> ReadStoryChildren(JsonElement node) =>
            node.Get("items").Items().Concat(node.Get("stories").Items())
                .Concat(node.Get("grouped").Items()).SelectMany(ReadStories);
    }
}
