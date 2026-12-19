using System.Runtime.CompilerServices;
using ConexyAI.Desktop;
using ConexyAI.Desktop.Tools;

// DESKTOP_SESSION_STATE: регрессия на общее на процесс состояние десктопа. Раньше режимы агента/плана/
// оркестра, вложения композера и лента курсоров были статическими полями Ui/Attachments/CursorFeed,
// и два сеанса в одном процессе (демон + интерактивный, параллельные тесты) видели и меняли чужое.
// Теперь состояние принадлежит AgentSession, а статические помощники читают его через ambient-скоуп.
internal static class DesktopSessionStateTests
{
    private static Task PrivateEvents()
    {
        foreach (var tool in new[] { "computer_type", "computer_key", "computer_open", "browser_type", "window_keys", "screen_capture" })
        foreach (var stage in new[] { "started", "completed" })
        {
            var evt = new AgentTool(tool, stage, "secret-input", true);
            TestRegistry.Assert(!System.Text.Json.JsonSerializer.Serialize(evt).Contains("secret-input"), tool);
        }
        TestRegistry.Assert(new AgentTool("other", "completed", "IMAGE_BASE64:image/png:secret", false).Detail == "[attachment]", "image");
        TestRegistry.Assert(new AgentTool("bash", "completed", "ok", false).Detail == "ok", "ordinary output");
        return Task.CompletedTask;
    }

    [ModuleInitializer]
    internal static void Register()
    {
        TestRegistry.Add("desktop privacy: screen actions and binary payloads are omitted", PrivateEvents);
        TestRegistry.Add("desktop session state: two scopes do not see each other's modes or attachments",
            ScopesAreIsolatedAsync);
        TestRegistry.Add("desktop session state: cursor feed entries belong to one session",
            CursorEntriesArePerSessionAsync);
        TestRegistry.Add("desktop session state: no scope falls back to the old console default",
            FallbackStateAsync);
        TestRegistry.Add("desktop session state: nested scope disposal restores the previous one",
            NestedScopesRestoreAsync);
        TestRegistry.Add("desktop session state: parallel turns keep their own scopes",
            ParallelScopesAsync);
        TestRegistry.Add("desktop session state: AgentSession creates and clears its own state",
            AgentSessionOwnsStateAsync);
    }

    private static void Assert(bool condition, string message) => TestRegistry.Assert(condition, message);

    // Два сеанса/скоупа не видят режимы и вложения друг друга; вложенный скоуп возвращает внешний.
    private static Task ScopesAreIsolatedAsync()
    {
        var first = new DesktopSessionState { AgentMode = "cowork", TeamMode = true, PlanMode = true };
        var second = new DesktopSessionState();
        var previous = DesktopSessionScope.Current;

        using (DesktopSessionScope.Enter(first))
        {
            Assert(Ui.AgentMode == "cowork" && Ui.TeamMode && Ui.PlanMode, "the first scope exposes its own modes");
            Attachments.Pending.Add(new PendingAttachment("first.png", "image/png", [1, 2, 3], true));
            Assert(Attachments.Pending.Count == 1, "the attachment is added to the first scope");

            using (DesktopSessionScope.Enter(second))
            {
                Assert(Ui.AgentMode == "coder" && !Ui.TeamMode && !Ui.PlanMode,
                    "the second scope starts with the default modes, not the first scope's");
                Assert(Attachments.Pending.Count == 0, "the second scope does not see the first scope's attachment");
                Attachments.Pending.Add(new PendingAttachment("second.txt", "text/plain", [9], false));
                Assert(Attachments.Pending.Count == 1, "the second scope has its own attachment");
            }

            Assert(Ui.AgentMode == "cowork" && Ui.TeamMode && Ui.PlanMode,
                "after the nested scope is disposed the first scope's modes are back");
            Assert(Attachments.Pending.Count == 1 && Attachments.Pending[0].FileName == "first.png",
                "the first scope's attachment survived the nested scope");
        }

        Assert(ReferenceEquals(DesktopSessionScope.Current, previous), "the outer scope is restored after dispose");
        Assert(second.Pending.Count == 1 && second.Pending[0].FileName == "second.txt", "the second state kept its own data");
        return Task.CompletedTask;
    }

    // Лента курсоров: событие AgentCursor одного сеанса не должно попадать в легенду другого.
    private static Task CursorEntriesArePerSessionAsync()
    {
        var first = new DesktopSessionState();
        var second = new DesktopSessionState();
        var previousHome = Environment.GetEnvironmentVariable("CONEXY_HOME");
        var home = Path.Combine(Path.GetTempPath(), "conexy-session-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(home);
        try
        {
            // CursorFeed.Update пишет файл оверлея — уводим его в временную папку, а не в профиль пользователя.
            Environment.SetEnvironmentVariable("CONEXY_HOME", home);

            using (DesktopSessionScope.Enter(first))
            {
                CursorFeed.Update(new AgentCursorEntry("lead", "lead", "#FF8787", "computer_click",
                    10, 20, null, null, true, DateTime.UtcNow));
                Assert(CursorFeed.Snapshot() is [{ AgentId: "lead" }], "the first session sees its own cursor");
            }

            using (DesktopSessionScope.Enter(second))
            {
                Assert(CursorFeed.Snapshot().Count == 0, "the second session does not see the first session's cursor");
                Assert(CursorFeed.Legend().Length == 0, "the second session's legend is empty");
                CursorFeed.Update(new AgentCursorEntry("worker-1", "backend", "#5FD7FF", "computer_type",
                    30, 40, null, null, false, DateTime.UtcNow));
                Assert(CursorFeed.Snapshot() is [{ AgentId: "worker-1" }], "the second session has its own cursor");
            }

            using (DesktopSessionScope.Enter(first))
                Assert(CursorFeed.Snapshot() is [{ AgentId: "lead" }], "the first session still has only its own cursor");

            Assert(first.CursorEntries.Count == 1 && second.CursorEntries.Count == 1, "each state keeps exactly one entry");
        }
        finally
        {
            Environment.SetEnvironmentVariable("CONEXY_HOME", previousHome);
            try { Directory.Delete(home, recursive: true); }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException) { }
        }

        return Task.CompletedTask;
    }

    // Без скоупа (selftest, cliptest, старые тесты) поведение прежнее: консольное состояние по умолчанию.
    private static Task FallbackStateAsync()
    {
        Assert(!DesktopSessionScope.InSessionScope, "the test starts outside any session scope");
        var fallback = DesktopSessionScope.Current;
        fallback.Clear();
        try
        {
            Assert(Ui.AgentMode == "coder" && !Ui.TeamMode && !Ui.PlanMode,
                "the fallback state has the old default modes");
            Assert(Attachments.Pending.Count == 0, "the fallback composer starts empty");

            Ui.AgentMode = "cowork";
            Ui.TeamMode = true;
            Attachments.Pending.Add(new PendingAttachment("console.txt", "text/plain", [1], false));
            Assert(ReferenceEquals(DesktopSessionScope.Current, fallback), "accessors keep using the console state");
            Assert(fallback.AgentMode == "cowork" && fallback.TeamMode, "writes land in the console state");
            Assert(Attachments.Pending.Count == 1, "the console composer holds its attachment");

            // Скоуп сеанса не должен ни унаследовать консольные данные, ни перетереть их при выходе.
            var session = new DesktopSessionState();
            using (DesktopSessionScope.Enter(session))
            {
                Assert(Ui.AgentMode == "coder" && !Ui.TeamMode, "a fresh session starts from defaults, not the console state");
                Assert(Attachments.Pending.Count == 0, "the session composer is empty");
            }

            Assert(ReferenceEquals(DesktopSessionScope.Current, fallback), "the console state is back after the scope");
            Assert(fallback.AgentMode == "cowork" && Attachments.Pending.Count == 1,
                "the console state was not changed by the session scope");
        }
        finally
        {
            fallback.Clear();
        }

        return Task.CompletedTask;
    }

    private static async Task ParallelScopesAsync()
    {
        var first = new DesktopSessionState { AgentMode = "cowork", TeamMode = true };
        var second = new DesktopSessionState { AgentMode = "coder" };

        async Task VerifyAsync(DesktopSessionState state, string mode, bool team, string fileName)
        {
            using var scope = DesktopSessionScope.Enter(state);
            await Task.Yield();
            Assert(Ui.AgentMode == mode && Ui.TeamMode == team, $"the turn sees its own mode ({mode})");
            Attachments.Pending.Add(new PendingAttachment(fileName, "application/octet-stream", [1], false));
            await Task.Yield();
            Assert(Attachments.Pending.Count == 1 && Attachments.Pending[0].FileName == fileName,
                $"the turn sees only its own attachment ({fileName})");
        }

        await Task.WhenAll(
            Task.Run(() => VerifyAsync(first, "cowork", true, "first.png")),
            Task.Run(() => VerifyAsync(second, "coder", false, "second.txt")));

        Assert(first.Pending is [{ FileName: "first.png" }] && second.Pending is [{ FileName: "second.txt" }],
            "parallel turns kept their own attachments");
        Assert(!DesktopSessionScope.InSessionScope, "parallel scopes did not leak into the test context");
    }

    private static Task NestedScopesRestoreAsync()
    {
        var outer = new DesktopSessionState { AgentMode = "cowork" };
        var middle = new DesktopSessionState { AgentMode = "coder" };
        var inner = new DesktopSessionState { AgentMode = "cowork" };
        var previous = DesktopSessionScope.Current;

        var outerScope = DesktopSessionScope.Enter(outer);
        try
        {
            Assert(Ui.AgentMode == "cowork", "the outer scope is active");
            var middleScope = DesktopSessionScope.Enter(middle);
            try
            {
                Assert(Ui.AgentMode == "coder", "the middle scope overrides the outer one");
                using (DesktopSessionScope.Enter(inner))
                    Assert(Ui.AgentMode == "cowork", "the inner scope overrides the middle one");
                Assert(Ui.AgentMode == "coder", "disposing the inner scope restores the middle one");
            }
            finally
            {
                middleScope.Dispose();
            }

            Assert(Ui.AgentMode == "cowork", "disposing the middle scope restores the outer one");
        }
        finally
        {
            outerScope.Dispose();
        }

        Assert(ReferenceEquals(DesktopSessionScope.Current, previous), "the ambient state before the scopes is restored");
        return Task.CompletedTask;
    }

    // AgentSession — владелец состояния: у двух сеансов разные объекты, а Dispose очищает сеанс.
    private static async Task AgentSessionOwnsStateAsync()
    {
        using var serverA = new ServerClient("https://localhost:1", "test-key");
        using var serverB = new ServerClient("https://localhost:1", "test-key");
        var first = new AgentSession(serverA, tools: null, chatId: null, device: new DeviceTools(false, null, _ => { }));
        var second = new AgentSession(serverB, tools: null, chatId: null, device: new DeviceTools(false, null, _ => { }));
        var firstDisposed = false;
        try
        {
            Assert(!ReferenceEquals(first.State, second.State), "each AgentSession owns a separate state object");

            first.Mode = "cowork";
            first.Orchestra = true;
            first.PlanMode = true;
            first.PendingNote = "note for the first session";
            second.Mode = "coder";

            Assert(first.State.AgentMode == "cowork" && second.State.AgentMode == "coder",
                "modes are per session");
            Assert(first.State.TeamMode && !second.State.TeamMode, "team mode is per session");
            Assert(first.State.PlanMode && !second.State.PlanMode, "plan mode is per session");
            Assert(first.PendingNote == "note for the first session" && second.PendingNote is null,
                "the pending note is per session");

            using (DesktopSessionScope.Enter(first.State))
                Assert(Ui.AgentMode == "cowork" && Ui.TeamMode && Ui.PlanMode, "Ui accessors read the first session");

            using (DesktopSessionScope.Enter(second.State))
                Assert(Ui.AgentMode == "coder" && !Ui.TeamMode && !Ui.PlanMode, "Ui accessors read the second session");

            Assert(!DesktopSessionScope.InSessionScope, "no ambient session scope leaked outside the using blocks");

            first.State.Pending.Add(new PendingAttachment("leak.png", "image/png", [1], true));
            await first.DisposeAsync();
            firstDisposed = true;
            Assert(first.State.Pending.Count == 0 && first.State.CursorEntries.Count == 0 && first.State.PendingNote is null,
                "disposing a session clears its attachments, cursors and pending note");
            Assert(second.State.AgentMode == "coder", "disposing one session leaves the other one intact");
        }
        finally
        {
            if (!firstDisposed)
                await first.DisposeAsync();
            await second.DisposeAsync();
        }
    }
}
