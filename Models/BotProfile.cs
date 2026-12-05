using VkToDiscordReplication.Models.Config;

namespace VkToDiscordReplication.Models
{
    internal class BotProfile
    {
        internal string GroupName { get; set; } = string.Empty;

        internal string GroupAvatarUrl { get; set; } = string.Empty;

        internal int? EmbedColor { get; set; }

        internal AppConfigDataItem Config { get; set; }

        internal string IdFromLog
        {
            get
            {
                if (string.IsNullOrWhiteSpace(GroupName))
                    return Config.GroupId.ToString();
                return GroupName;
            }
        }

        public BotProfile(AppConfigDataItem config)
        {
            Config = config;
        }
    }
}
