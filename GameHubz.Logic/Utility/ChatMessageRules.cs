namespace GameHubz.Logic.Utility
{
    internal static class ChatMessageRules
    {
        // DirectMessage.Content holds this much. The apps stop a match message at 500.
        public const int MaxLength = 4000;

        // Everything the apps let a player type arrives whole. Longer text would not fit in a push at all.
        private const int MaxPushLength = 500;

        public static void EnsureValid(string? content, ILocalizationService localization)
        {
            if (string.IsNullOrWhiteSpace(content))
                throw new BusinessRuleException(localization["BusinessRule.MessageEmpty"]);

            if (content.Length > MaxLength)
                throw new BusinessRuleException(string.Format(localization["BusinessRule.MessageTooLong"], MaxLength));
        }

        public static string ForPush(string content) =>
            content.Length > MaxPushLength ? content[..(MaxPushLength - 3)] + "..." : content;
    }
}
