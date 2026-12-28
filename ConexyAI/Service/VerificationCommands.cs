using System.Diagnostics;
using System.Text;
using System.Text.Json;
using System.Text.RegularExpressions;
using ConexyAI.Configuration;
using ConexyAI.Contract;
using ConexyAI.Hub;
using ConexyAI.Model;
using ConexyAI.Repository;
using ConexyAI.Service.Device;
using ConexyAI.Service.Office;
using ConexyAI.Service.Prompts;
using ConexyAI.Service.Web;
using Microsoft.AspNetCore.SignalR;
using Microsoft.Extensions.Options;

namespace ConexyAI.Service;

// SELF_CORRECTION: добавлено 2026-09-24
/// <summary>How one command changed the agent's build health.</summary>
public enum BuildHealthChange
{
    None,
    TurnedRed,
    StillRed,
    TurnedGreen,
}

// SELF_CORRECTION: добавлено 2026-09-24
/// <summary>
/// Recognises build / test / lint / type-check commands in a shell line (<c>dotnet build</c>,
/// <c>cd web &amp;&amp; npm run build</c>, <c>npx tsc --noEmit</c>, <c>python -m pytest</c>, <c>cargo test</c>…)
/// and whether the line's exit status really belongs to that check.
/// </summary>
public static class VerificationCommands
{
    /// <param name="Checks">Normalised checks found in the line, e.g. <c>dotnet:build</c>, <c>js:test</c>.</param>
    /// <param name="ExitCodeMasked">
    /// Something runs after the check without <c>&amp;&amp;</c> (<c>| tail</c>, <c>; echo</c>,
    /// <c>|| true</c>), so the line's exit status is not the check's — the output decides instead.
    /// </param>
    public sealed record Verification(IReadOnlyList<string> Checks, bool ExitCodeMasked);

    private sealed record Rule(Regex Pattern, Func<Match, string, string?> Check);

    private const RegexOptions Options = RegexOptions.IgnoreCase | RegexOptions.CultureInvariant | RegexOptions.Compiled;

    // Обёртки перед настоящей командой: переменные окружения, sudo/time/timeout, npx, python -m…
    private static readonly Regex Wrapper = new(
        @"^(?:[A-Za-z_][A-Za-z0-9_]*=(?:""[^""]*""|'[^']*'|\S*)\s+" +
        @"|(?:sudo|time|nice|env|command|exec|nohup)\s+" +
        @"|timeout(?:\s+-\S+)*\s+\d+(?:\.\d+)?[smhd]?\s+" +
        @"|npx(?:\s+(?:--yes|-y|--no-install|--no))*\s+" +
        @"|bunx\s+|bun\s+x\s+|(?:pnpm|yarn)\s+(?:exec|dlx)\s+" +
        @"|(?:uv|poetry|pipenv|pdm|hatch)\s+run\s+|bundle\s+exec\s+" +
        @"|python(?:3(?:\.\d+)?)?\s+-m\s+|py\s+-m\s+|dotnet\s+tool\s+run\s+)",
        Options);

    private static readonly Rule[] Rules =
    {
        new(new Regex(@"^dotnet\s+(?:build|publish|pack|msbuild)\b", Options), (_, _) => "dotnet:build"),
        new(new Regex(@"^dotnet\s+(?:test|vstest)\b", Options), (_, _) => "dotnet:test"),
        new(new Regex(@"^msbuild\b", Options), (_, _) => "dotnet:build"),
        new(new Regex(@"^(?:npm|pnpm|yarn|bun)\s+(?:run(?:-script)?\s+)?([a-z0-9][\w:.\-]*)", Options), (m, _) => JsScript(m.Groups[1].Value)),
        new(new Regex(@"^(?:tsc|vue-tsc|svelte-check)\b", Options), (_, _) => "js:typecheck"),
        new(new Regex(@"^node(?:\.exe)?\s+--test(?:\s|$)", Options), (_, _) => "js:test"),
        new(new Regex(@"^(?:vitest|jest|mocha|ava|karma|cypress\s+run|playwright\s+test)\b", Options), (_, _) => "js:test"),
        new(new Regex(@"^(?:eslint|stylelint|oxlint|biome\s+(?:check|lint|ci)|prettier\s+(?:--check|-c))\b", Options), (_, _) => "js:lint"),
        new(new Regex(@"^(?:(?:vite|next|nuxt|nuxi|astro|remix|ng|react-scripts|vue-cli-service)\s+build|webpack|rollup|parcel\s+build)\b", Options), (_, _) => "js:build"),
        new(new Regex(@"^(?:ng|react-scripts|vue-cli-service)\s+test\b", Options), (_, _) => "js:test"),
        new(new Regex(@"^ng\s+lint\b", Options), (_, _) => "js:lint"),
        new(new Regex(@"^deno\s+(test|check|lint)\b", Options), (m, _) => "deno:" + m.Groups[1].Value.ToLowerInvariant()),
        new(new Regex(@"^(?:pytest|py\.test|nose2|tox|nox|unittest)\b", Options), (_, _) => "py:test"),
        new(new Regex(@"^(?:ruff\b(?!\s+format)|flake8\b|pylint\b|black\s+--check\b|isort\s+--check)", Options), (_, _) => "py:lint"),
        new(new Regex(@"^(?:mypy|pyright|pytype)\b", Options), (_, _) => "py:typecheck"),
        new(new Regex(@"^cargo\s+(build|check|test|clippy|nextest)\b", Options), (m, _) => m.Groups[1].Value.ToLowerInvariant() switch
        {
            "test" or "nextest" => "cargo:test",
            "clippy" => "cargo:lint",
            _ => "cargo:build",
        }),
        new(new Regex(@"^go\s+(build|test|vet)\b", Options), (m, _) => m.Groups[1].Value.ToLowerInvariant() == "vet" ? "go:lint" : "go:" + m.Groups[1].Value.ToLowerInvariant()),
        new(new Regex(@"^golangci-lint\b", Options), (_, _) => "go:lint"),
        new(new Regex(@"^(?:mvn|mvnw|\./mvnw)\b", Options), (_, segment) => JvmGoal("mvn", segment)),
        new(new Regex(@"^(?:gradle|gradlew|\./gradlew)\b", Options), (_, segment) => JvmGoal("gradle", segment)),
        new(new Regex(@"^make(?:\s+-\S+)*(?:\s+(all|build|test|check|lint))?(?:\s+-\S+)*\s*$", Options), (m, _) => "make:" + (m.Groups[1].Success ? m.Groups[1].Value.ToLowerInvariant() : "all")),
        new(new Regex(@"^(?:cmake\s+--build|ninja)\b", Options), (_, _) => "cmake:build"),
        new(new Regex(@"^ctest\b", Options), (_, _) => "cmake:test"),
        new(new Regex(@"^swift\s+(build|test)\b", Options), (m, _) => "swift:" + m.Groups[1].Value.ToLowerInvariant()),
        new(new Regex(@"^(?:phpunit|pest|vendor/bin/(?:phpunit|pest)|php\s+artisan\s+test)\b", Options), (_, _) => "php:test"),
        new(new Regex(@"^(?:rspec|rake\s+test|rails\s+test)\b", Options), (_, _) => "ruby:test"),
    };

    // Признаки провала в выводе. Нужны только когда код завершения замаскирован (`| tail`, `; echo`).
    private static readonly Regex FailureMarker = new(
        @"\berror\s+[A-Z]{2,}\d{2,}\b" +                            // error CS1002 / TS2322 / NU1101 / MSB3073
        @"|\bBuild FAILED\b|\bBUILD FAIL(?:ED|URE)\b|FAILURE: Build failed|Test Run Failed|\bFailed!\s+-\s+Failed:" +
        @"|npm ERR!|ERR_PNPM_\w+|error Command failed with exit code|Failed to compile|^ERROR in\b" +
        @"|^\s*(?:FAIL|FAILED)\b|--- FAIL:|\btest result: FAILED\b" +
        @"|\b[1-9]\d*\s+(?:failed|failing|errors?)\b" +               // "2 failed", "Found 3 errors"
        @"|^\s*error(?:\[E\d+\])?:|:\d+(?::\d+)?:\s+(?:fatal\s+)?error\b|^\S+\.go:\d+:\d+:\s" +
        @"|Traceback \(most recent call last\)|make(?:\[\d+\])?: \*\*\*",
        RegexOptions.Multiline | RegexOptions.CultureInvariant | RegexOptions.Compiled);

    public static Verification? Classify(string? command)
    {
        if (string.IsNullOrWhiteSpace(command))
            return null;

        var segments = Split(command);
        var checks = new List<string>();
        var lastCheckIndex = -1;
        for (var i = 0; i < segments.Count; i++)
        {
            var check = ClassifySegment(segments[i].Text);
            if (check is null) continue;
            if (!checks.Contains(check)) checks.Add(check);
            lastCheckIndex = i;
        }

        if (checks.Count == 0)
            return null;

        // Masked when any later segment is chained by something other than "&&".
        var masked = segments.Skip(lastCheckIndex + 1).Any(s => s.JoinedBy != "&&");
        return new Verification(checks, masked);
    }

    public static bool OutputShowsFailure(string? output) =>
        !string.IsNullOrEmpty(output) && FailureMarker.IsMatch(output);

    // TEST_EMPTY: «тесты прошли» — неправда, если тестов не нашлось. Живой случай: `dotnet test`
    // напечатал «нет доступных тестов», а системная приписка сказала «сборка/тесты завершились успешно».
    private static readonly Regex NoTestsMarker = new(
        @"нет доступных тестов|no test(?:s)? (?:were |are )?(?:found|available|discovered|to run)" +
        @"|No test matches the given testcase filter|Test Run Aborted|\b0 tests? (?:ran|executed|passed)\b" +
        @"|\bNo tests found\b|test files? (?:were )?not found",
        RegexOptions.IgnoreCase | RegexOptions.CultureInvariant | RegexOptions.Compiled);

    public static bool OutputShowsNoTests(string? output) =>
        !string.IsNullOrEmpty(output) && NoTestsMarker.IsMatch(output);

    /// <summary>First line of <paramref name="output"/> that looks like an error, else the last non-empty one.</summary>
    public static string? FirstErrorLine(string? output)
    {
        if (string.IsNullOrWhiteSpace(output)) return null;
        var lines = output.Split('\n').Select(l => l.Trim()).Where(l => l.Length > 0).ToList();
        return lines.FirstOrDefault(l => FailureMarker.IsMatch(l)) ?? lines.LastOrDefault();
    }

    private static string? ClassifySegment(string segment)
    {
        var text = segment.Trim().TrimStart('(', '{').Trim();
        for (var guard = 0; guard < 8; guard++)
        {
            var wrapper = Wrapper.Match(text);
            if (!wrapper.Success || wrapper.Length == 0) break;
            text = text[wrapper.Length..].TrimStart();
        }

        foreach (var rule in Rules)
        {
            var match = rule.Pattern.Match(text);
            if (!match.Success) continue;
            var check = rule.Check(match, text);
            if (check is not null) return check;
        }

        return null;
    }

    private static string? JsScript(string script)
    {
        var name = script.ToLowerInvariant();
        if (name is "t" or "tst" || name.StartsWith("test", StringComparison.Ordinal) ||
            name.Contains(":test", StringComparison.Ordinal) || name.Contains("e2e", StringComparison.Ordinal))
            return "js:test";
        if (name.StartsWith("build", StringComparison.Ordinal) || name.EndsWith(":build", StringComparison.Ordinal))
            return "js:build";
        if (name.Contains("lint", StringComparison.Ordinal) || name is "format:check" or "prettier:check")
            return "js:lint";
        if (name.Contains("typecheck", StringComparison.Ordinal) || name.Contains("type-check", StringComparison.Ordinal) ||
            name is "tsc" or "types" or "check-types")
            return "js:typecheck";
        if (name is "check" or "verify" or "validate")
            return "js:check";
        // install, ci (clean install), dev, start, preview… are not checks.
        return null;
    }

    private static string? JvmGoal(string tool, string segment)
    {
        var text = segment.ToLowerInvariant();
        if (Regex.IsMatch(text, @"\b(?:test|check|verify|install|package)\b")) return tool + ":test";
        if (Regex.IsMatch(text, @"\b(?:build|assemble|compile\w*)\b")) return tool + ":build";
        return null;
    }

    /// <summary>
    /// Splits a shell line on <c>&amp;&amp; || | ; &amp;</c> and newlines outside quotes; each segment
    /// carries the operator that joined it to the previous one ("" for the first).
    /// </summary>
    private static List<(string Text, string JoinedBy)> Split(string command)
    {
        var raw = new List<(string Text, string JoinedBy)>();
        var current = new StringBuilder();
        var joinedBy = string.Empty;
        char? quote = null;

        for (var i = 0; i < command.Length; i++)
        {
            var c = command[i];
            if (quote is not null)
            {
                current.Append(c);
                if (c == quote) quote = null;
                continue;
            }

            if (c is '\'' or '"')
            {
                quote = c;
                current.Append(c);
                continue;
            }

            var next = i + 1 < command.Length ? command[i + 1] : '\0';
            var previous = i > 0 ? command[i - 1] : '\0';
            string? op = c switch
            {
                '&' when next == '&' => "&&",
                '|' when next == '|' => "||",
                '|' => "|",
                ';' or '\n' or '\r' => ";",
                // "2>&1", ">&2" and "&>" are redirections, not the background operator.
                '&' when previous is '>' or '<' || next == '>' => null,
                '&' => "&",
                _ => null,
            };

            if (op is null)
            {
                current.Append(c);
                continue;
            }

            raw.Add((current.ToString(), joinedBy));
            current.Clear();
            joinedBy = op;
            if (op.Length == 2) i++;
        }

        raw.Add((current.ToString(), joinedBy));

        // Empty segments (a trailing newline, ";;") are dropped. The link to the next real segment is
        // "&&" only if every operator on the way was "&&"; anything else masks the exit status.
        var result = new List<(string Text, string JoinedBy)>();
        var onlyAnd = true;
        foreach (var (text, op) in raw)
        {
            if (op.Length > 0 && op != "&&") onlyAnd = false;
            if (text.Trim().Length == 0) continue;

            result.Add((text, result.Count == 0 ? string.Empty : onlyAnd ? "&&" : ";"));
            onlyAnd = true;
        }

        return result;
    }
}

// SELF_CORRECTION: добавлено 2026-09-24
/// <summary>
/// Which verification checks the agent ran are currently failing. A failure of a check turns the run
/// red; a later successful run of the same check (or of a command that includes it) turns it green.
/// </summary>
public sealed class BuildHealth
{
    private const int TailLines = 60;
    private const int TailChars = 4000;
    private const int MinTailCharsPerCheck = 1500;

    private static readonly Regex Ansi = new(@"\x1B\[[0-?]*[ -/]*[@-~]", RegexOptions.Compiled);

    private sealed record Failure(IReadOnlyList<string> Checks, string Command, string Tail);

    private readonly Dictionary<string, Failure> _failing = new(StringComparer.Ordinal);

    public bool IsRed => _failing.Count > 0;

    // P2_DEFINITION_OF_DONE: добавлено 2026-10-10 — запускалась ли за прогон хоть одна
    // проверочная команда (сборка/тесты/линтер). Нужно, чтобы отличить «проверено и зелено»
    // от «не проверено вообще»: без проверки завершать задачу нельзя.
    public bool AnyVerificationRan { get; private set; }

    /// <summary>Проверка запускалась и сейчас ничего не падает.</summary>
    public bool IsGreen => AnyVerificationRan && !IsRed;

    /// <summary>Тест-команда запускалась, но ни одного теста не нашлось — это НЕ успешная проверка.</summary>
    public bool NoTestsFound { get; private set; }

    /// <summary>Failing checks, for logs (metadata only — no command text, no output).</summary>
    public string FailingChecks => string.Join(", ", _failing.Keys);

    // VERIFY_TOOL_FIX: проверка через инструмент (`run_tests`, `get_diagnostics`) — тоже проверка. Раньше
    // BuildHealth смотрел только на команды оболочки, и итоговая плашка говорила «изменения не проверены»
    // сразу после зелёного прогона тестов: агент запускал их инструментом, а не `python -m unittest` в bash.
    public void RecordToolVerification(string tool, bool succeeded, string? output)
    {
        if (tool is not ("run_tests" or "get_diagnostics")) return;
        AnyVerificationRan = true;
        if (tool == "run_tests")
            NoTestsFound = VerificationCommands.OutputShowsNoTests(output);

        var key = tool + ":tool";
        if (succeeded)
            _failing.Remove(key);
        else
            _failing[key] = new Failure([tool + ":tool"], tool, Tail(output));
    }

    /// <summary>Records one executed shell command.</summary>
    /// <param name="succeeded">The command's exit status was 0.</param>
    public BuildHealthChange Observe(string command, bool succeeded, string? output)
    {
        var verification = VerificationCommands.Classify(command);
        if (verification is null)
            return BuildHealthChange.None;

        AnyVerificationRan = true;

        if (verification.Checks.Any(check => check.EndsWith(":test", StringComparison.Ordinal)))
            NoTestsFound = VerificationCommands.OutputShowsNoTests(output);

        bool failed;
        if (!verification.ExitCodeMasked)
            failed = !succeeded;
        else if (VerificationCommands.OutputShowsFailure(output))
            failed = true;
        else if (succeeded)
            failed = false;
        else
            return BuildHealthChange.None; // e.g. "npm test | grep x" with no match: says nothing.

        if (failed)
        {
            var wasRed = IsRed;
            _failing[string.Join("+", verification.Checks)] = new Failure(verification.Checks, command, Tail(output));
            return wasRed ? BuildHealthChange.StillRed : BuildHealthChange.TurnedRed;
        }

        var cleared = _failing
            .Where(entry => entry.Value.Checks.Intersect(verification.Checks, StringComparer.Ordinal).Any())
            .Select(entry => entry.Key)
            .ToList();
        foreach (var key in cleared)
        {
            _failing.Remove(key);
        }

        return cleared.Count > 0 && !IsRed ? BuildHealthChange.TurnedGreen : BuildHealthChange.None;
    }

    /// <summary>The push-back message: what failed, the tail of its output, and what to do.</summary>
    public string BuildCorrectionPrompt(int attempt, int maxAttempts)
    {
        var sb = new StringBuilder();
        sb.AppendLine($"[Self-Correction {attempt}/{maxAttempts}] Работа не закончена: проверка всё ещё падает, завершать ответ нельзя.");
        var perCheck = Math.Max(MinTailCharsPerCheck, TailChars / Math.Max(1, _failing.Count));
        foreach (var failure in _failing.Values)
        {
            var tail = failure.Tail.Length <= perCheck ? failure.Tail : failure.Tail[^perCheck..];
            sb.AppendLine();
            sb.AppendLine($"Команда: `{InlineCode(failure.Command)}`");
            sb.AppendLine("Конец вывода:");
            sb.AppendLine("```text");
            sb.AppendLine(tail.Length == 0 ? "(вывода нет — команда завершилась с ненулевым кодом)" : tail);
            sb.AppendLine("```");
        }

        sb.AppendLine();
        sb.Append(
            "Что делать: прочитай ошибки, открой указанные файлы через `read`, исправь причину " +
            "через `edit` и запусти эту же команду снова — без `| tail`, `| head`, `; echo`, `|| true`, " +
            "чтобы был виден её код завершения. Не отвечай пользователю, пока проверка не пройдёт. Если причина вне кода " +
            "(нет зависимости, нет сети, нужен доступ) — объясни это пользователю конкретно, не выдавая работу за готовую.");
        return sb.ToString();
    }

    /// <summary>The note appended to the final answer when the run ends while still red.</summary>
    public string BuildStillFailingNote(int attempts, int changedFiles)
    {
        var sb = new StringBuilder();
        sb.AppendLine($"**Проверка не пройдена.** Эти команды всё ещё завершаются с ошибкой (попыток самоисправления: {attempts}):");
        foreach (var failure in _failing.Values)
        {
            var error = VerificationCommands.FirstErrorLine(failure.Tail);
            sb.Append($"- `{InlineCode(failure.Command)}`");
            if (!string.IsNullOrWhiteSpace(error))
                sb.Append($" — `{InlineCode(error)}`");
            sb.AppendLine();
        }
        sb.Append(changedFiles == 0
            ? "Агент не зарегистрировал ни одной правки файлов за этот запуск."
            : $"Файлы с зарегистрированными изменениями: {changedFiles}. Результат не прошёл проверку.");
        return sb.ToString();
    }

    /// <summary>Last <see cref="TailLines"/> lines / <see cref="TailChars"/> chars of the output, ANSI colours removed.</summary>
    public static string Tail(string? output)
    {
        if (string.IsNullOrEmpty(output)) return string.Empty;
        var clean = Ansi.Replace(output, string.Empty).Replace("\r\n", "\n").TrimEnd();
        var lines = clean.Split('\n');
        var tail = string.Join('\n', lines.Skip(Math.Max(0, lines.Length - TailLines)));
        if (tail.Length <= TailChars) return tail;

        tail = tail[^TailChars..];
        var firstBreak = tail.IndexOf('\n');
        return firstBreak >= 0 && firstBreak < tail.Length - 1 ? tail[(firstBreak + 1)..] : tail;
    }

    private static string InlineCode(string value)
    {
        var single = Regex.Replace(value, @"\s+", " ").Trim().Replace('`', '\'');
        return single.Length <= 160 ? single : single[..160] + "…";
    }
}
