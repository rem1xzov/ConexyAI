using System.Text.Json;
using System.Text.RegularExpressions;

namespace ConexyAI.Service;

public static class RequirementCoverage
{
    // A wrapper is never identical to its own payload. Report evidence to the
    // reviewer rather than modifying arbitrary source based on a pattern.
    public static string? MapIdentityIssue(string source)
    {
        const string pattern = @"(?m)^[ \t]*(?<map>[$\w]+)\.set\(\s*(?<key>[$\w]+)\s*,\s*\{\s*(?<value>[$\w]+)\s*[,}]";
        foreach (Match m in Regex.Matches(source, pattern, RegexOptions.CultureInvariant, TimeSpan.FromMilliseconds(100)))
        {
            var map = m.Groups["map"].Value;
            var key = m.Groups["key"].Value;
            var value = m.Groups["value"].Value;
            var comparison = $@"(?<![\w$]){Regex.Escape(map)}\.get\(\s*{Regex.Escape(key)}\s*\)\s*[!=]==\s*{Regex.Escape(value)}(?![\w$.])";
            if (Regex.IsMatch(source, comparison, RegexOptions.CultureInvariant, TimeSpan.FromMilliseconds(100)))
                return $"Check identity: {map}.set({key}, {{ {value}, ... }}) stores a wrapper but {map}.get({key}) is compared directly to {value}. If this is the same binding, compare the stored field or store the object being compared.";
        }
        return null;
    }

    // A concrete deliverable can be checked without a model or a reviewer.
    public static string[] MissingFiles(string prompt, string? root)
    {
        if (root == null) return [];
        var missing = new HashSet<string>();
        foreach (var item in Items(prompt))
        {
            var match = Regex.Match(item,
                @"^(?:please\s+|пожалуйста,?\s+)?(?:create|создай|создать|создайте)\s+(?:(?:a |the )?(?:file|файл)\s+)?[\x60'""]?([\w.-]+(?:/[\w.-]+)*\.[a-z0-9]{1,12})(?=[\x60'""\s,:;]|\.?$)",
                RegexOptions.IgnoreCase);
            if (!match.Success) continue;
            var path = match.Groups[1].Value;
            if (path.Split('/').Contains("..")) continue;
            try
            {
                if (!File.Exists(WorkspaceJail.Resolve(root, path))) missing.Add(path);
            }
            catch (Exception e) when (e is IOException or UnauthorizedAccessException or ArgumentException) { }
        }
        return missing.ToArray();
    }

    // Keep checklist IDs stable across the one permitted repair turn.
    public static string[] Items(string prompt)
    {
        var items = new List<string>();
        bool code = false;
        foreach (var line in prompt.Split('\n', StringSplitOptions.TrimEntries))
        {
            if (line.StartsWith("\x60\x60\x60") || line.StartsWith("~~~")) { code = !code; continue; }
            if (code || line.Length == 0 || line.StartsWith('#')) continue;
            foreach (var part in Regex.Split(line, @"[;]|(?<=[.!?])\s+|,\s+(?=(?:sort|merge|group|aggregate|сорт|отсорт|объедин|сгрупп|сумм))", RegexOptions.IgnoreCase))
            {
                var item = Regex.Replace(part.Trim(), @"^(?:[-*+]|\d+[.)])\s+(?:\[[ xX]\]\s*)?", "");
                if (item.Length >= 3 && (!item.EndsWith(':') || item.Contains('.'))) items.Add(item[..Math.Min(item.Length, 400)]);
                if (items.Count == 24) return items.ToArray();
            }
        }
        return items.Distinct().ToArray();
    }

    public static string[] Missing(string[] items, IReadOnlyDictionary<string,string> sources, string reply)
    {
        var seen = new HashSet<int>();
        try
        {
            using var doc = JsonDocument.Parse(reply);
            foreach (var row in doc.RootElement.GetProperty("coverage").EnumerateArray())
            {
                var id = row.GetProperty("id").GetInt32();
                var path = row.GetProperty("file").GetString();
                var quote = row.GetProperty("quote").GetString()?.Trim();
                if (path != null && sources.TryGetValue(path, out var source) && quote is { Length: >= 4 }
                    && source.Contains(quote, StringComparison.Ordinal)) seen.Add(id);
            }
        }
        catch (Exception e) when (e is JsonException or KeyNotFoundException or InvalidOperationException or FormatException) { }
        return items.Where((_, i) => !seen.Contains(i+1)).ToArray();
    }
}
