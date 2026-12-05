using System.Collections.Specialized;
using System.Web;

namespace VkToDiscordReplication.Helpers
{
    internal static class UrlHelper
    {
        internal static string SetQueryFromUrl(string url, NameValueCollection keyValues)
        {
            var builder = new UriBuilder(url);
            var query = HttpUtility.ParseQueryString(builder.Query);
            foreach (string? key in keyValues.AllKeys)
            {
                if (key == null) continue;
                var values = (keyValues.GetValues(key) ?? []).Where(value => !string.IsNullOrEmpty(value)).ToArray();
                if (values.Length == 0) continue;
                query.Remove(key);
                foreach (string value in values)
                    query.Add(key, value);
            }

            builder.Query = query.ToString();
            return builder.Uri.AbsoluteUri;
        }

        internal static string? WebUrl(string? value) =>
            Uri.TryCreate(value, UriKind.Absolute, out var uri)
            && uri.Scheme is "https" or "http" && uri.UserInfo.Length == 0 ? uri.AbsoluteUri : null;

        internal static string? MarkdownUrl(string? value) =>
            WebUrl(value)?.Replace("(", "%28").Replace(")", "%29");

        internal static bool IsVkPage(Uri uri) => uri.Scheme == "https"
            && (IsDomain(uri.Host, "vk.com") || IsDomain(uri.Host, "vk.ru") || IsDomain(uri.Host, "vkvideo.ru"));

        internal static bool IsVkMedia(Uri uri) => uri.IsDefaultPort && uri.UserInfo.Length == 0
            && uri.Scheme == "https" && (IsVkPage(uri) || new[]
            {
                "userapi.com", "vkuserphoto.ru", "vkusercdn.ru", "vkuserlive.net", "vkuseraudio.net",
                "vkuservideo.net", "mycdn.me", "okcdn.ru", "vk-cdn.net", "vkuser.net"
            }.Any(domain => IsDomain(uri.Host, domain)));

        private static bool IsDomain(string host, string domain) =>
            host.Equals(domain, StringComparison.OrdinalIgnoreCase)
            || host.EndsWith("." + domain, StringComparison.OrdinalIgnoreCase);
    }
}
