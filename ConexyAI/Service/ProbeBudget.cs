using System.Text.Json;
using System.Text.RegularExpressions;

namespace ConexyAI.Service;

// Bound disposable checks after successful project verification. A source change
// starts a new verification cycle. A new copy of a scratch script does not.
public sealed class ProbeBudget
{
    private int calls;
    private readonly Dictionary<string,int> outcomes = new();
    public bool Failed { get; private set; }
    public bool Exhausted { get; private set; }

    public static bool RequestedFinalTest(string prompt, string? command)
    {
        if (string.IsNullOrWhiteSpace(command)) return false;
        command = command.Trim();
        if (VerificationCommands.Classify(command) is not { ExitCodeMasked: false } check ||
            !check.Checks.Any(x => x.EndsWith(":test", StringComparison.Ordinal))) return false;
        var tail = prompt.TrimEnd(' ', '\r', '\n', '.', '\x60', '\'', '"');
        if (!tail.EndsWith(command, StringComparison.Ordinal)) return false;
        return Regex.IsMatch(tail[..^command.Length], @"(?:^|[.!?\n])\s*(?:проверь(?: через| командой)?|запусти|run|verify (?:with|using))\s+[\x60'""]?$", RegexOptions.IgnoreCase);
    }

    public void Reset()
    {
        Failed = false;
        calls = 0;
        outcomes.Clear();
        Exhausted = false;
    }

    public bool Observe(string tool, string args, string output, bool failed, bool verified)
    {
        if (!AgentLoopGuard.IsShellTool(tool) && !AgentLoopGuard.IsEditTool(tool)) return false;
        try
        {
            using var doc = JsonDocument.Parse(args);
            string Field(string key) => doc.RootElement.TryGetProperty(key, out var v) && v.ValueKind == JsonValueKind.String ? v.GetString()! : "";
            var command = Field("command");
            if (AgentLoopGuard.IsEditTool(tool))
            {
                if (command == "view" || failed) return false;
                if (!Regex.IsMatch(Field("path"), @"(?:^|[/\\])(?:tmp[_-](?:check|probe|debug)|probe|__probe)\d*(?:\.tmp)?\.(?:[cm]?js|ts|py|sh|ps1)$", RegexOptions.IgnoreCase))
                {
                    Reset();
                    return false;
                }
            }
            else if (!Regex.IsMatch(command, @"^\s*(?:node(?:\.exe)?\s+(?:-e|--eval)|python(?:3)?\s+-c|(?:node|python3?|bash|pwsh)\s+['""]?(?:\./)?(?:\.probe-tmp/|tmp[_-](?:check|probe)|probe\d*\.))", RegexOptions.IgnoreCase))
                return false;
            if (!verified) return false;
            var key = AgentLoopGuard.NormalizeOutput(output);
            key = key[..Math.Min(key.Length, 200)];
            outcomes[key] = outcomes.GetValueOrDefault(key) + 1;
            Failed = failed;
            Exhausted = ++calls >= 4 || outcomes[key] >= 2;
            return Exhausted && !failed;
        }
        catch (JsonException) { return false; }
        catch (InvalidOperationException) { return false; }
    }
}
