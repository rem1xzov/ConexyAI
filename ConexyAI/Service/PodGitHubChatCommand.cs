using System.Globalization;
using System.Text.RegularExpressions;

namespace ConexyAI.Service;

internal static class PodGitHubChatCommand
{
    internal enum Match { None, Invalid, Valid }
    internal const int MaxPromptLength = 400;
    private const RegexOptions Options = RegexOptions.IgnoreCase | RegexOptions.CultureInvariant |
        RegexOptions.NonBacktracking | RegexOptions.Singleline;
    private static readonly Regex RussianPrefix = new(
        @"\A(?:пожалуйста\s*,\s*)?проверь(?:\s+мне)?\s+(?:сборку|ci|github\s+actions)(?:\s+(?<repo>\S{1,141}))?\s+через(?:\s+|\z)", Options);
    private static readonly Regex EnglishPrefix = new(
        @"\A(?:please\s+)?check\s+(?:the\s+)?(?:build|ci|github\s+actions)(?:\s+(?<repo>\S{1,141}))?\s+in(?:\s+|\z)", Options);
    private static readonly Regex RussianDuration = new(
        @"\A(?:(?<n>[0-9]{1,6})\s+)?(?<unit>полчаса|минут(?:а|у|ы)?|мин|час(?:а|ов)?|день|дня|дней|сутки)(?<rest>(?:[\s.!;,].*)?)\z", Options);
    private static readonly Regex EnglishDuration = new(
        @"\A(?:(?<n>[0-9]{1,6}|a|an|one)\s+)?(?<unit>half\s+an\s+hour|minutes?|hours?|days?)(?<rest>(?:[\s.!;,].*)?)\z", Options);
    private static readonly Regex RussianTail = new(
        @"\A(?:[.!]?|[.!,;]?\s*если\s+(?:(?:она|сборка)\s+)?(?:упала|упад[её]т|не\s+прошла|не\s+пройд[её]т)\s*,?\s*(?:(?:скажи|напиши|сообщи)(?:\s+мне)?(?:\s*,?\s*почему)?)(?:\s*[.;,]\s*если\s+(?:вс[её]\s+зел[её]ное|сборка\s+прошла|вс[её]\s+прошло)\s*,?\s*(?:не\s+пиши|не\s+сообщай|молчи))?\s*[.!]?)\z", Options);
    private static readonly Regex EnglishTail = new(
        @"\A(?:[.!]?|[.!,;]?\s*if\s+(?:it|the\s+build)\s+(?:failed|fails)\s*,?\s*(?:tell\s+me(?:\s+why)?|let\s+me\s+know|notify\s+me)(?:\s*[.;,]\s*if\s+(?:it\s+(?:passes|passed)|everything\s+is\s+green)\s*,?\s*(?:stay\s+silent|say\s+nothing|don't\s+notify\s+me))?\s*[.!]?)\z", Options);

    internal static Match Parse(string prompt, out int delay) => Parse(prompt, out delay, out _);

    internal static Match Parse(string prompt, out int delay, out string? repo)
    {
        delay = 0;
        repo = null;
        var text = prompt.Trim();
        var prefix = RussianPrefix.Match(text);
        var russian = prefix.Success;
        if (!russian) prefix = EnglishPrefix.Match(text);
        if (!prefix.Success) return Match.None;
        // A clearly deferred command with unsupported syntax must not fall through to
        // a model or Coder as a request to check or otherwise modify the repo immediately.
        if (text.Length > MaxPromptLength) return Match.Invalid;
        if (prefix.Groups["repo"].Success)
        {
            var name = prefix.Groups["repo"].Value;
            if (!PodGitHub.IsWorkflowBinding(name.Contains('/') ? name : "owner/" + name, "1"))
                return Match.Invalid;
            repo = name;
        }

        var parts = (russian ? RussianDuration : EnglishDuration).Match(text[prefix.Length..]);
        if (!parts.Success || !(russian ? RussianTail : EnglishTail).IsMatch(parts.Groups["rest"].Value.Trim()))
            return Match.Invalid;
        var unit = parts.Groups["unit"].Value.ToLowerInvariant();
        var amount = parts.Groups["n"].Value;
        var factor = unit switch
        {
            "полчаса" => 30,
            _ when unit.StartsWith("half", StringComparison.Ordinal) => 30,
            _ when unit.StartsWith("час", StringComparison.Ordinal) || unit.StartsWith("hour", StringComparison.Ordinal) => 60,
            _ when unit is "день" or "дня" or "дней" or "сутки" || unit.StartsWith("day", StringComparison.Ordinal) => 1440,
            _ => 1,
        };
        if (factor == 30 && amount.Length > 0) return Match.Invalid;
        var count = 1;
        if (amount.Length > 0 && !amount.Equals("a", StringComparison.OrdinalIgnoreCase) &&
            !amount.Equals("an", StringComparison.OrdinalIgnoreCase) && !amount.Equals("one", StringComparison.OrdinalIgnoreCase) &&
            !int.TryParse(amount, NumberStyles.None, CultureInfo.InvariantCulture, out count))
            return Match.Invalid;
        var total = (long)count * factor;
        if (total is < 1 or > PodGitHubCheckAdmission.MaxDelayMinutes) return Match.Invalid;
        delay = (int)total;
        return Match.Valid;
    }
}
