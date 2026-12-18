using System.Diagnostics;
using System.Runtime.CompilerServices;
using System.Text.Json;
using ConexyAI.Desktop.Tools;

internal static class DesktopShellOutputTests
{
    [ModuleInitializer]
    internal static void Register() =>
        TestRegistry.Add("desktop shell: drains both pipes on exit without hanging on inherited pipes", Run);

    private sealed class FixtureApprover : ICommandApprover
    {
        public Task<bool> ApproveAsync(string command, string workingDirectory, CancellationToken ct) =>
            Task.FromResult(true);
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
