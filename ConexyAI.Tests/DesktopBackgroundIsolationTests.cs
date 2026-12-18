using System.Runtime.CompilerServices;
using System.Text.Json;
using ConexyAI.Desktop;
using ConexyAI.Desktop.Tools;

internal static class DesktopBackgroundIsolationTests
{
    [ModuleInitializer]
    internal static void Register()
    {
        TestRegistry.Add("desktop sandbox: background shell won't launch without requested isolation", Run);
        TestRegistry.Add("desktop sandbox: corrupt or unreadable preferences cannot authorize ordinary shell", Preference);
    }

    private static Task Preference()
    {
        var root = Directory.CreateTempSubdirectory("conexy-isolation-preference-");
        var priorHome = Environment.GetEnvironmentVariable("CONEXY_HOME");
        try
        {
            Environment.SetEnvironmentVariable("CONEXY_HOME", root.FullName);
            var path = Path.Combine(root.FullName, "config.json");
            TestRegistry.Assert(!ClientConfig.LoadShellSandbox(), "absence retains the normal off default");
            File.WriteAllText(path, """{"OtherSetting":{"keep":17}}""");
            TestRegistry.Assert(!ClientConfig.LoadShellSandbox(), "a valid config without the sandbox key is off");
            ClientConfig.SaveShellSandbox(true);
            TestRegistry.Assert(ClientConfig.LoadShellSandbox(), "explicit on");
            ClientConfig.SaveShellSandbox(false);
            TestRegistry.Assert(!ClientConfig.LoadShellSandbox(), "explicit off");
            using (var document = JsonDocument.Parse(File.ReadAllText(path)))
                TestRegistry.Assert(document.RootElement.GetProperty("OtherSetting").GetProperty("keep").GetInt32() == 17,
                    "the write preserves other settings");
            TestRegistry.Assert(root.GetFiles("*.tmp").Length == 0, "atomic save leaves no temporary copy");

            var invalid = """{"ShellSandbox":""";
            File.WriteAllText(path, invalid);
            TestRegistry.Assert(ClientConfig.LoadShellSandbox(), "corrupt JSON can't opt out of isolation");
            var rejected = false;
            try { ClientConfig.SaveShellSandbox(false); }
            catch (JsonException) { rejected = true; }
            TestRegistry.Assert(rejected && File.ReadAllText(path) == invalid,
                "failed config save does not clobber the existing contents");

            File.Delete(path);
            Directory.CreateDirectory(path);
            TestRegistry.Assert(ClientConfig.LoadShellSandbox(), "an unreadable path is not a missing file");
        }
        finally
        {
            Environment.SetEnvironmentVariable("CONEXY_HOME", priorHome);
            root.Delete(recursive: true);
        }
        return Task.CompletedTask;
    }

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
