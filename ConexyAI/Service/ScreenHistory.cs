using ConexyAI.Contract;
using System.Runtime.CompilerServices;

namespace ConexyAI.Service;

internal sealed class ScreenHistory
{
    private readonly ConditionalWeakTable<ChatMessage, object> frames = new();
    private static readonly object DesktopFrame = new();
    private static readonly object OtherFrame = new();

    internal void Clear() => frames.Clear();
    internal void Track(ChatMessage frame, bool desktop) => frames.Add(frame, desktop ? DesktopFrame : OtherFrame);

    // Keep every newly returned image through its first model call. Only this agent's
    // history is edited. Attachments, browser shots and phone messages are not desktop frames.
    internal void Prune(List<ChatMessage> messages, List<ChatMessage> batch, string prompt)
    {
        if (batch.Count == 0) return;
        var compare = System.Text.RegularExpressions.Regex.IsMatch(prompt ?? "",
            "сравн|отличи|до и после|compar|differen|before and after|visual diff",
            System.Text.RegularExpressions.RegexOptions.IgnoreCase);
        int desktop = 0, other = 0;
        var firstNew = messages.Count - batch.Count;
        for (int i = messages.Count - 1; i >= 0; i--)
        {
            if (!frames.TryGetValue(messages[i], out var kind)) continue;
            bool stale = kind == DesktopFrame ? ++desktop > (compare ? 2 : 1) : ++other > 2;
            if (stale && i < firstNew) messages.RemoveAt(i);
        }
    }
}
