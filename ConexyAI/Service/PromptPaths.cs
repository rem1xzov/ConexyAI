using System.Text.RegularExpressions;

namespace ConexyAI.Service;

// PROMPT_PATHS: добавлено 2026-12-14 — пользователь часто пишет нужную папку/путь прямо в задании
// («сохрани в D:\Docs\prompt.md», «проект в C:\Users\me\src\app»). Раньше путь жил только в одном
// сообщении и терялся в длинном прогоне или после урезания истории: агент «забывал, какую папку ему
// вписали». Теперь явные абсолютные пути из задания вытаскиваются и повторяются в runtime-context на
// каждом шаге (и в промпте помощников).
public static partial class PromptPaths
{
    private const int MaxPaths = 8;

    /// <summary>Явные абсолютные пути/папки из текста пользователя (Windows, UNC, ~/…, POSIX).</summary>
    public static IReadOnlyList<string> Extract(string? prompt)
    {
        if (string.IsNullOrWhiteSpace(prompt))
            return [];

        var seen = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        var result = new List<string>();

        void Add(string raw)
        {
            var value = raw.Trim().TrimEnd('.', ',', ';', ':', ')', ']', '}', '»', '"', '\'', '`');
            if (value.Length < 3 || !seen.Add(value))
                return;
            result.Add(value);
        }

        // Сначала пути в кавычках: они могут содержать пробелы («C:\Мои документы\…»).
        var quoted = QuotedPath().Matches(prompt);
        foreach (Match match in quoted)
            Add(match.Groups[1].Value);
        // Затем пути без пробелов на тексте БЕЗ кавычечных путей: иначе «C:\Мои документы\x» дал бы
        // ещё и обрезанный дубль «C:\Мои».
        var masked = quoted.Count == 0 ? prompt : QuotedPath().Replace(prompt, m => new string(' ', m.Length));
        foreach (Match match in UnquotedPath().Matches(masked))
            Add(match.Value);

        return result.Take(MaxPaths).ToList();
    }

    /// <summary>Блок для промпта: пути, которые пользователь явно назвал в задании.</summary>
    public static string Prompt(IReadOnlyList<string> paths) =>
        "[Пути из задания] Пользователь назвал эти пути — держись их всю задачу и не подменяй рабочей папкой по умолчанию:\n" +
        string.Join("\n", paths.Select(p => "- " + p));

    [GeneratedRegex(@"[""`'«]([A-Za-z]:[\\/][^""`'»\n]+)[""`'»]")]
    private static partial Regex QuotedPath();

    [GeneratedRegex(@"(?<![A-Za-z0-9])(?:[A-Za-z]:[\\/]|\\\\|~[\\/]|/(?:home|Users|mnt|opt|srv|var|tmp|etc)/)[^\s""`'<>|,;)\]]+", RegexOptions.IgnoreCase)]
    private static partial Regex UnquotedPath();
}
