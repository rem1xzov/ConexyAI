using System.Runtime.CompilerServices;
using ConexyAI.Desktop.Tools;

internal static class DesktopBackgroundIsolationTests
{
    [ModuleInitializer]
    internal static void Register() =>
        TestRegistry.Add("desktop sandbox: background shell won't launch without requested isolation", Run);

    private static async Task Run()
    {
        var root = Directory.CreateTempSubdirectory("conexy-background-isolation-");
        try
        {
            var guard = new PathGuard(root.FullName);
            var enabled = true;
            var approver = new FixtureApprover(() => enabled = true);
            using var pc = new PcTools(guard, approver, new ShellTool(guard, approver),
                loadShellSandbox: () => enabled);
            // Deliberately harmless even if the guard regresses.
            var args = ToolArgs.Parse("""{"command":"echo conexy-isolation-fixture","wait_seconds":1}""");

            var blocked = await pc.BgStartAsync(args, CancellationToken.None);
            TestRegistry.Assert(blocked.IsError && blocked.Output == RestrictedLaunch.UnavailableMessage,
                "a configured isolation requirement blocks background commands before launch");
            TestRegistry.Assert(approver.Calls == 0, "don't ask for approval to launch without isolation");

            enabled = false;
            blocked = await pc.BgStartAsync(args, CancellationToken.None);
            TestRegistry.Assert(blocked.IsError && blocked.Output == RestrictedLaunch.UnavailableMessage,
                "turning isolation on while approval is pending must still block launch");
            TestRegistry.Assert(approver.Calls == 1, "the approval was obtained while the setting was changing");
            TestRegistry.Assert(pc.BgLogs(ToolArgs.Parse("{}")).Output == "Фоновых процессов нет.",
                "neither rejected attempt registers a background process");
        }
        finally
        {
            root.Delete(recursive: true);
        }
    }

    private sealed class FixtureApprover(Action onApproval) : ICommandApprover
    {
        public int Calls { get; private set; }

        public Task<bool> ApproveAsync(string command, string workingDirectory, CancellationToken ct)
        {
            Calls++;
            onApproval();
            return Task.FromResult(true);
        }
    }
}
