using System.Globalization;

namespace ConexyAI.Shared;

/// <summary>A bounded, contiguous slice of decoded file text. Copy the cursor unchanged between tools;
/// unlike the public "read" line offset it is independent of 0- vs. 1-based line numbering.</summary>
public readonly record struct TextReadPage(string Output, bool IsError)
{
    // Inline model history prunes any larger result. Reserve footer space so every returned
    // character reaches the model; do not bypass the transport's pruning or spill guards.
    public const int InlineChars = 8_192;
    public const int MaxBodyChars = InlineChars - MaxFooterChars;
    public const int MaxFooterChars = 128;
    private const string Next = "; дальше: cursor=\"";
    private const string FooterEnd = " ...]";

    public static TextReadPage Read(string text, int offset, int limit, string? cursor, int bodyBudget = MaxBodyChars, bool alwaysFooter = false)
    {
        if (limit < 1) throw new ArgumentOutOfRangeException(nameof(limit));
        if (bodyBudget is < 2 or > MaxBodyChars) throw new ArgumentOutOfRangeException(nameof(bodyBudget));
        var total = 1 + text.AsSpan().Count('\n');
        var start = 0;
        var line = Math.Max(0, offset);

        if (cursor != null)
        {
            if (!int.TryParse(cursor, NumberStyles.None, CultureInfo.InvariantCulture, out start) ||
                start < 1 || start >= text.Length || SplitsPair(text, start))
                return new("Недействительный cursor. Начни чтение заново.", true);
            line = text.AsSpan(0, start).Count('\n');
        }
        else
        {
            if (line >= total)
                return new($"offset {offset} за концом файла ({total} строк).", true);
            for (var i = 0; i < line; i++) start = text.IndexOf('\n', start) + 1;
        }

        // Include original line endings in the body, even at a page boundary. Thus concatenating
        // the page bodies reproduces the source for LF, CRLF, blank lines and no final newline.
        var ceiling = start + Math.Min(text.Length - start, bodyBudget);
        if (ceiling < text.Length && SplitsPair(text, ceiling)) ceiling--;
        var end = start;
        var wholeLines = 0;
        while (end < ceiling && wholeLines < limit)
        {
            var lf = text.IndexOf('\n', end, ceiling - end);
            if (lf < 0)
            {
                // Prefer whole lines unless this single line itself exceeds the budget.
                if (ceiling == text.Length || end == start) end = ceiling;
                break;
            }
            end = lf + 1;
            wholeLines++;
        }
        // Do not return an apparent continuation supplied by file content as our own metadata.
        if (!alwaysFooter && start == 0 && end == text.Length && NextCursor(text) == null) return new(text, false);
        var body = text[start..end];
        var lastLine = line + 1 + Math.Max(0, wholeLines - (body.EndsWith('\n') ? 1 : 0));
        var next = end < text.Length ? Next + end.ToString(CultureInfo.InvariantCulture) + "\"" : "";
        return new($"{body}\n[... строки {line + 1}–{lastLine} из {total}{next}{FooterEnd}", false);
    }

    private static bool SplitsPair(string text, int index) =>
        index > 0 && index < text.Length &&
        ((text[index - 1] == '\r' && text[index] == '\n') ||
         (char.IsHighSurrogate(text[index - 1]) && char.IsLowSurrogate(text[index])));

    // Per-file reread limits still apply to arbitrary windows. Only a continuation just returned
    // by the reader may pass that limit; replaying the same cursor remains a repeat.
    public static string? NextCursor(string? output, string? previous = null)
    {
        if (output == null || !output.EndsWith(FooterEnd, StringComparison.Ordinal)) return null;
        var footer = output.AsSpan(Math.Max(0, output.Length - MaxFooterChars));
        var marker = footer.LastIndexOf("\n[... строки ");
        if (marker < 0) return null;
        footer = footer[marker..];
        var next = footer.LastIndexOf(Next);
        if (next < 0) return null;
        var field = footer[(next + Next.Length)..^FooterEnd.Length];
        if (field.IsEmpty || field[^1] != '"') return null;
        var value = field[..^1];
        return int.TryParse(value, NumberStyles.None, CultureInfo.InvariantCulture, out var n) && n > 0 &&
            (previous == null || int.TryParse(previous, NumberStyles.None, CultureInfo.InvariantCulture, out var before) && n > before)
            ? value.ToString() : null;
    }
}
