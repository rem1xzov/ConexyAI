using System.Text.Json;
using System.Text.RegularExpressions;

namespace ConexyAI.Service;

internal sealed class ArtifactCheck
{
    private readonly HashSet<string> targets = new(StringComparer.Ordinal);
    private readonly HashSet<string> verified = new(StringComparer.Ordinal);
    private readonly bool docsOnly;
    private int denials;
    public bool Complete => targets.Count > 0 && targets.SetEquals(verified);
    public bool Standalone { get; }
    public bool Covers(IEnumerable<string> changed) => Complete && targets.SetEquals(changed);
    public bool Stop => denials >= 3;
    public bool Enabled => targets.Count > 0 && (Standalone || docsOnly);

    public ArtifactCheck(string prompt)
    {
        docsOnly = Regex.IsMatch(prompt, @"(?i)\b(?:код\s+не\s+(?:менять|меняй)|не\s+меняй\s+код|do not (?:modify|change) (?:the )?code)\b");
        Standalone = !Regex.IsMatch(prompt, @"(?i)\b(?:запусти|прогони|run|execute|тесты|tests?|проверь|затем|then|also|deploy)\b") &&
            (!Regex.IsMatch(prompt, @"(?i)\.(?:[cm]?js|tsx?|jsx|cs|py|rb|go|rs|java|cpp|php|kt|sql)\b") || docsOnly ||
             Regex.IsMatch(prompt, @"(?i)разрешена запись только в\s+\S+\.md\b"));
        if (!Regex.IsMatch(prompt, @"(?i)\b(?:напиши|опиши|создай|исправь|обнови|write|create|update|fix)\b")) return;
        foreach (Match m in Regex.Matches(prompt, @"(?i)(?<![\w./\\-])[\w-]+(?:\.[\w-]+)*\.(?:md|json)\b"))
        {
            var name = m.Value;
            if (Supported(name) && (!docsOnly || !name.Contains("compose", StringComparison.OrdinalIgnoreCase)))
                targets.Add(name);
        }
    }

    public static bool Supported(string name) =>
        Regex.IsMatch(name, @"(?i)^(?:[\w.-]+\.md|(?:openapi|swagger|(?:docker-)?compose(?:\.[\w-]+)?)\.json)$");

    public bool Forbidden(string path) => docsOnly && Enabled && !targets.Contains((path.StartsWith("./", StringComparison.Ordinal) ? path[2..] : path));
    public void Observe(bool denied, bool progress)
    {
        if (progress) denials = 0;
        else if (denied) denials++;
    }

    public string? Check(string? root, string path)
    {
        if (root == null) return null;
        path = (path.StartsWith("./", StringComparison.Ordinal) ? path[2..] : path);
        if (!targets.Contains(path)) return null;
        verified.Remove(path);
        try
        {
            var full = WorkspaceJail.Resolve(root, path);
            if (new FileInfo(full).Length > 512 * 1024) return null;
            var text = File.ReadAllText(full);
            if (string.IsNullOrWhiteSpace(text)) return "Empty document.";
            if (path.EndsWith(".json", StringComparison.OrdinalIgnoreCase))
            {
                using var doc = JsonDocument.Parse(text);
                var json = doc.RootElement;
                if (json.ValueKind != JsonValueKind.Object) return "Expected a JSON object.";
                bool HasObject(string key) => json.TryGetProperty(key, out var item) && item.ValueKind == JsonValueKind.Object;
                if (path.Contains("compose", StringComparison.OrdinalIgnoreCase))
                {
                    if (!HasObject("services")) return "Missing Compose services object.";
                }
                else if (!HasObject("paths") || !HasObject("info") ||
                         !(json.TryGetProperty("openapi", out _) || json.TryGetProperty("swagger", out _)))
                    return "Check API version, info and paths.";
            }
            verified.Add(path);
            return null;
        }
        catch (JsonException ex) { return $"Invalid JSON at line {ex.LineNumber}."; }
        catch (Exception) { return "Could not read back the artifact."; }
    }
}
