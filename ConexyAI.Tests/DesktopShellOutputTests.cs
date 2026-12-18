using System.Diagnostics;
using System.Runtime.CompilerServices;
using System.Text;
using System.Text.Json;
using ConexyAI.Desktop.Tools;

internal static class DesktopShellOutputTests
{
    [ModuleInitializer]
    internal static void Register()
    {
        TestRegistry.Add("desktop shell: drains both pipes on exit without hanging on inherited pipes", Run);
        TestRegistry.Add("desktop shell: credentials are masked before returning or clipping output", Redaction);
        TestRegistry.Add("desktop shell: explicit write isolation fails closed when unavailable", RestrictedShellFailsClosed,
            () => RestrictedLaunch.Available ? "requires unavailable write isolation" : null);
    }

    private static Task Redaction()
    {
        // Test the shared result path with synthetic data; no real token/provider or shell invocation.
        const string fixture = "fixture-secret-only-for-unit-test";
        var basic = Convert.ToBase64String(Encoding.UTF8.GetBytes("x-access-token:" + fixture));
        const int split = 7;
        var colored = basic[..split] + "\u001b[33m" + basic[split..] + "\u001b[0m";
        var output = $"stdout={fixture}\r\nstderr=Authorization: Basic {basic}\r\ncolored: {colored}";
        foreach (var code in new int?[] { 0, 7, null })
        {
            var result = ShellTool.FormatOutput("git status", output, fixture, basic, code, timeoutSeconds: 2);
            TestRegistry.Assert(!result.Output.Contains(fixture) && !result.Output.Contains(basic)
                && result.Output.StartsWith("stdout=***\nstderr=Authorization: Basic ***\ncolored: ***"),
                "the raw and encoded fixture should be masked from stdout, stderr and colored output");
            TestRegistry.Assert(result.IsError == (code != 0) && (code is null
                ? result.Output.Contains("таймауту 2 с")
                : result.Output.EndsWith($"Exit code: {code}")), "redaction must preserve the outcome");
        }

        // If trimming ran first, the first half would expose the start of the token.
        var raw = new string('x', 31988) + fixture + new string('y', 39990) + "tail";
        var clipped = ShellTool.FormatOutput("git status", raw, fixture, basic, 0, timeoutSeconds: 2);
        TestRegistry.Assert(clipped.Output.Contains("вывод обрезан") && clipped.Output.Contains("***")
            && !clipped.Output.Contains(fixture[..12]) && clipped.Output.EndsWith("tail\nExit code: 0"),
            "mask even a credential across the clipping boundary and preserve the end of real output");
        return Task.CompletedTask;
    }

    private sealed class FixtureApprover : ICommandApprover
    {
        public Task<bool> ApproveAsync(string command, string workingDirectory, CancellationToken ct) =>
            Task.FromResult(true);
    }

    private static async Task RestrictedShellFailsClosed()
    {
        var root = Directory.CreateTempSubdirectory("conexy-shell-isolation-");
        try
        {
            var requestedCredential = false;
            var shell = new ShellTool(new PathGuard(root.FullName), new FixtureApprover(),
                _ => { requestedCredential = true; return Task.FromResult<string?>(null); }, () => true);
            foreach (var tool in new[] { "terminal_exec", "bash", "cmd_exec" })
            {
                var result = await shell.RunAsync(ToolArgs.Parse("""{"command":"git status"}"""), tool, CancellationToken.None);
                TestRegistry.Assert(result.IsError && result.Output == RestrictedLaunch.UnavailableMessage,
                    $"{tool} must not fall back to running with normal permissions");
            }
            var approved = await shell.RunApprovedAsync("git status", 2, CancellationToken.None);
            TestRegistry.Assert(!requestedCredential && approved.IsError && approved.Output == RestrictedLaunch.UnavailableMessage,
                "even a pre-approved shell command must not request credentials or run without its required isolation");
            // The token provider is synthetic. Enabling isolation while it runs must
            // invalidate the earlier ordinary-launch decision before any process starts.
            var changed = false;
            var racing = new ShellTool(new PathGuard(root.FullName), new FixtureApprover(),
                _ => { changed = true; return Task.FromResult<string?>(null); }, () => changed);
            var revised = await racing.RunApprovedAsync("git --version", 2, CancellationToken.None);
            TestRegistry.Assert(changed && revised.IsError && revised.Output == RestrictedLaunch.UnavailableMessage,
                "enabling isolation during the credential lookup must veto the pending ordinary shell launch");
        }
        finally { root.Delete(true); }
    }

    private static async Task Run()
    {
        var root = Directory.CreateTempSubdirectory("conexy-output-");
        try
        {
            var shell = new ShellTool(new PathGuard(root.FullName), new FixtureApprover());
            var win = OperatingSystem.IsWindows();
            Task<ConexyAI.Desktop.Tools.ToolResult> RunCommand(string tool, string command, int timeout = 20, CancellationToken ct = default) =>
                shell.RunAsync(ToolArgs.Parse(JsonSerializer.Serialize(new { command, timeout_seconds = timeout })), tool, ct);

            // No trailing newlines: line callbacks must emit the last data and EOF on both pipes.
            foreach (var tool in new[] { "terminal_exec", "bash" })
            for (var i = 0; i < (win ? 6 : 64); i++)
            {
                var stdout = $"stdout-{i};";
                var stderr = $"stderr-{i};";
                var command = win ? $"[Console]::Out.Write('{stdout}'); [Console]::Error.Write('{stderr}')"
                    : $"printf '{stdout}'; printf '{stderr}' >&2";
                var r = await RunCommand(tool, command);
                TestRegistry.Assert(!r.IsError && r.Output.Contains(stdout) && r.Output.Contains(stderr)
                    && r.Output.EndsWith("Exit code: 0"), $"{tool}: incomplete short command {i}: {r.Output}");
            }

            var failure = await RunCommand("bash", win ? "[Console]::Error.Write('failed-tail'); exit 7" : "printf 'failed-tail' >&2; exit 7");
            TestRegistry.Assert(failure.IsError && failure.Output.Contains("failed-tail") && failure.Output.EndsWith("Exit code: 7"),
                "nonzero exit must retain stderr and the exact code");

            var large = await RunCommand("bash", win ? "[Console]::Out.Write('BEGIN' + ('x' * 70000) + 'END')"
                : "printf 'BEGIN%070000dEND' 0");
            TestRegistry.Assert(!large.IsError && large.Output.StartsWith("BEGIN") && large.Output.Contains("END")
                && large.Output.Contains("обрезан") && large.Output.Length < 64500, "bounded output must keep head and tail");

            var delayed = win ? "[Console]::Out.WriteLine('started'); Start-Sleep -Seconds 8"
                : "printf 'started\\n'; sleep 8";
            var timeout = await RunCommand("bash", delayed, timeout: win ? 3 : 1);
            TestRegistry.Assert(timeout.IsError && timeout.Output.Contains("started") && !timeout.Output.EndsWith("Exit code: 0"),
                $"timeout must preserve partial output: {timeout.Output}");

            using var cancel = new CancellationTokenSource(250);
            try
            {
                await RunCommand("bash", delayed, ct: cancel.Token);
                throw new InvalidOperationException("expected cancellation");
            }
            catch (OperationCanceledException) when (cancel.IsCancellationRequested) { }

            if (!win)
            {
                // A short-lived child retains its parent's pipes. The parent's status must still
                // be returned before the child exits, with an explicit incomplete-output marker.
                var timer = Stopwatch.StartNew();
                var inherited = await RunCommand("bash", "printf 'parent\\n'; sleep 8 &");
                TestRegistry.Assert(!inherited.IsError && inherited.Output.Contains("parent")
                    && inherited.Output.Contains("неполный вывод") && inherited.Output.EndsWith("Exit code: 0")
                    && timer.Elapsed < TimeSpan.FromSeconds(7), $"inherited pipe ({timer.Elapsed}): {inherited.Output}");
            }
        }
        finally { root.Delete(true); }
    }
}
