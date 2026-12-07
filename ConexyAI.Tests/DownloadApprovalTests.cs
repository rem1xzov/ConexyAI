using ConexyAI.Desktop;
using ConexyAI.Desktop.Tools;

// DOWNLOAD_APPROVALS: добавлено 2026-12-07 — у пользователя не работало скачивание: демон в safe-режиме
// молча отклонял команды/скачивание/установку, хотя в окне был включён «Полный доступ», а download_file
// писал только внутрь проекта. Здесь проверяется новая семантика подтверждений и путь загрузки.
internal static class DownloadApprovalTests
{
    [System.Runtime.CompilerServices.ModuleInitializer]
    internal static void Register()
    {
        TestRegistry.Add("download approvals: full access auto-approves local PC actions without a card", FullAccessAutoApprovesLocalActionsAsync);
        TestRegistry.Add("download approvals: full access never auto-approves sensitive, destructive or MCP requests", FullAccessStillAsksAsync);
        TestRegistry.Add("download approvals: full access off routes to the console as before", FullAccessOffRoutesToConsoleAsync);
        TestRegistry.Add("download approvals: daemon remote refusal honours full access but keeps email/MCP refusals", RemoteRefusalHonoursFullAccessAsync);
        TestRegistry.Add(
            "download approvals: outside downloads resolve anywhere except secret paths",
            DownloadTargetRulesAsync,
            () => OperatingSystem.IsWindows() ? null : "requires Windows path semantics");
        TestRegistry.Add(
            "download approvals: env variables count as outside paths only when used as paths",
            EnvPathsOutsideAsync,
            () => OperatingSystem.IsWindows() ? null : "requires Windows path semantics");
    }

    // «Полный доступ» (чип в окне = ClientConfig.FullPcControl) — локальные действия ПК выполняются сразу:
    // ни карточки, ни ожидания ответа сайта.
    private static async Task FullAccessAutoApprovesLocalActionsAsync()
    {
        var root = Path.GetTempPath();
        var console = new RecordingApprover(allow: false);
        var approver = Approver(console, fullControl: true);

        using (UsingTool(root, "bash"))
        {
            Assert(await approver.ApproveAsync("npm test", root, CancellationToken.None),
                "full access auto-approves a bash command");
            Assert(await approver.ApproveCommandAsync("npm run build", "сборка", root, CancellationToken.None),
                "full access auto-approves a described bash command");
        }

        var localActions = new (string Tool, string Title, string Details)[]
        {
            ("download_file", "Скачивание", "https://example.com/model.bin\n→ D:\\models\\model.bin"),
            ("install_software", "Установка программы", "winget install --id Python.Python.3.12"),
            ("pc_read_file", "Чтение вне проекта", @"C:\Users\me\AppData\Local\app\log.txt"),
            ("pc_copy_to_project", "Копирование в проект", @"C:\models\a.bin\n→ models\a.bin"),
            ("bg_start", "Фоновый процесс", "node server.js"),
            ("get_diagnostics", "Команда проверки", "dotnet build"),
            ("window_focus", "Активировать окно", "Telegram"),
        };
        foreach (var action in localActions)
        {
            using (UsingTool(root, action.Tool))
                Assert(await approver.ApproveAsync(action.Title, action.Details, root, CancellationToken.None),
                    $"full access auto-approves {action.Tool}");
        }

        Assert(console.Calls == 0, $"no console card for full-access local actions, got {console.Calls}");
    }

    // Чувствительные (письма), разрушительные (удаление/откат) и сторонние MCP «Полный доступ» не покрывает.
    private static async Task FullAccessStillAsksAsync()
    {
        var root = Path.GetTempPath();

        var sensitive = new RecordingApprover(allow: false);
        var sensitiveApprover = Approver(sensitive, fullControl: true);
        using (UsingTool(root, "local__mail__send"))
        {
            Assert(!await sensitiveApprover.ApproveSensitiveAsync("Отправка письма (Gmail)", "Кому: x", "Почта", CancellationToken.None),
                "sensitive email is not auto-approved");
        }
        Assert(sensitive.SensitiveCalls == 1, "a sensitive request still reaches the human");

        var destructive = new RecordingApprover(allow: false);
        var destructiveApprover = Approver(destructive, fullControl: true);
        using (UsingTool(root, "bash"))
        {
            Assert(!await destructiveApprover.ApproveAsync("Remove-Item -Recurse .", root, CancellationToken.None),
                "a destructive command is not auto-approved");
        }
        Assert(destructive.Calls == 1, "a destructive command still asks the human");

        var mcp = new RecordingApprover(allow: false);
        var mcpApprover = Approver(mcp, fullControl: true);
        using (UsingTool(root, "local__fs__write"))
        {
            Assert(!await mcpApprover.ApproveAsync("MCP «fs»", "write {}", root, CancellationToken.None),
                "a third-party MCP call is not auto-approved");
        }
        Assert(mcp.Calls == 1, "an MCP call still asks the human");

        // Даже локальный по имени инструмент с заголовком MCP не должен проходить без вопроса.
        using (UsingTool(root, "download_file"))
        {
            Assert(!RoutingApprover.CanAutoApprove("download_file", "MCP «fs»", "write {}"),
                "an MCP title never auto-approves");
        }
    }

    // Без «Полного доступа» всё как раньше: подтверждение спрашивает человек (консоль/сайт), результата сам не даёт.
    private static async Task FullAccessOffRoutesToConsoleAsync()
    {
        var root = Path.GetTempPath();

        var asked = new RecordingApprover(allow: false);
        var approver = Approver(asked, fullControl: false);
        using (UsingTool(root, "bash"))
        {
            Assert(!await approver.ApproveAsync("npm test", root, CancellationToken.None),
                "without full access a refusal comes from the asked human");
        }
        Assert(asked.Calls == 1, $"without full access the console is asked, got {asked.Calls} call(s)");

        var allowed = new RecordingApprover(allow: true);
        var allowing = Approver(allowed, fullControl: false);
        using (UsingTool(root, "bash"))
            Assert(await allowing.ApproveAsync("npm test", root, CancellationToken.None),
                "without full access the human's yes is honoured");
        Assert(allowed.Calls == 1, "the human's decision was used");
    }

    // Демон в safe-режиме: локальные категории разрешены при «Полном доступе», письма и MCP — по-прежнему нет.
    private static Task RemoteRefusalHonoursFullAccessAsync()
    {
        var root = Path.GetTempPath();

        using (UsingTool(root, "install_software"))
        {
            Assert(RoutingApprover.RemoteRefusal(ClientConfig.RemoteLevelSafe, "Установка программы", "winget install --id X", false, fullControl: true) is null,
                "full access allows installs from a daemon task");
        }
        using (UsingTool(root, "bash"))
        {
            Assert(RoutingApprover.RemoteRefusal(ClientConfig.RemoteLevelSafe, "Bash", "cat $env:USERPROFILE\\x", false, fullControl: true) is null,
                "full access allows commands with outside paths from a daemon task");
        }
        using (UsingTool(root, "local__mail__send"))
        {
            var why = RoutingApprover.RemoteRefusal(ClientConfig.RemoteLevelSafe, "Отправка письма (Gmail)", "Кому: x", true, fullControl: true);
            Assert(why is not null, "full access must NOT allow sending email from a daemon task");
        }
        using (UsingTool(root, "local__fs__write"))
        {
            Assert(RoutingApprover.RemoteRefusal(ClientConfig.RemoteLevelSafe, "MCP «fs»", "write {}", false, fullControl: true) is not null,
                "full access must NOT allow third-party MCP from a daemon task");
        }

        // Без «Полного доступа» safe-режим отклоняет, и текст отказа указывает на переключатель в окне.
        using (UsingTool(root, "install_software"))
        {
            var why = RoutingApprover.RemoteRefusal(ClientConfig.RemoteLevelSafe, "Установка программы", "winget install --id X", false);
            Assert(why is not null && why.Contains("Полный доступ", StringComparison.Ordinal),
                "safe-mode refusal points at the «Полный доступ» toggle");
        }
        using (UsingTool(root, "bash"))
        {
            Assert(RoutingApprover.RemoteRefusal(ClientConfig.RemoteLevelSafe, "Bash", "cat $env:USERPROFILE\\x", false) is not null,
                "without full access commands with outside paths are still refused");
            Assert(RoutingApprover.RemoteRefusal(ClientConfig.RemoteLevelSafe, "Bash", "npm test", false) is null,
                "a plain command is asked on the site, not refused");
        }
        using (UsingTool(root, "install_software"))
        {
            Assert(RoutingApprover.RemoteRefusal(ClientConfig.RemoteLevelFull, "Установка программы", "winget install --id X", false) is null,
                "`conexy remote full` still overrides the safe-mode categories");
        }
        return Task.CompletedTask;
    }

    // download_file: абсолютный путь на ПК разрешён, секреты запрещены, относительный путь — только внутри проекта.
    private static Task DownloadTargetRulesAsync()
    {
        var root = Path.Combine(Path.GetTempPath(), "conexy-dl-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(root);
        try
        {
            var guard = new PathGuard(root);

            var absolute = guard.ResolveDownloadTarget(@"D:\models\x.bin");
            Assert(absolute.Equals(@"D:\models\x.bin", PathCmp), $"an absolute path is allowed as is, got '{absolute}'");

            var downloads = guard.ResolveDownloadTarget(null);
            var expectedDownloads = Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.UserProfile), "Downloads");
            Assert(downloads.Equals(expectedDownloads, PathCmp), $"empty destination falls back to Downloads, got '{downloads}'");

            var relative = guard.ResolveDownloadTarget(@"notes\model.bin");
            var expectedRelative = Path.GetFullPath(Path.Combine(root, "notes", "model.bin"));
            Assert(relative.Equals(expectedRelative, PathCmp), $"a relative path resolves inside the workspace, got '{relative}'");

            AssertThrows(() => guard.ResolveDownloadTarget(@"%USERPROFILE%\.ssh\id_rsa"), "a secret env path is rejected");
            AssertThrows(() => guard.ResolveDownloadTarget(@".ssh\id_rsa"), "a relative .ssh path is rejected");
            AssertThrows(() => guard.ResolveDownloadTarget(@"AppData\Roaming\ConexyAI\config.json"), "the client config dir is rejected");
            AssertThrows(() => guard.ResolveForWrite(@"..\escape.bin"), "«..» outside the workspace is rejected for writes");
            AssertThrows(() => guard.ResolveForWrite(Path.Combine(Path.GetTempPath(), "conexy-out-" + Guid.NewGuid().ToString("N") + ".bin")),
                "an absolute path outside the workspace is rejected for writes");
            AssertThrows(() => guard.ResolveForWrite(@".git\config"), ".git stays protected");
        }
        finally
        {
            try { Directory.Delete(root, recursive: true); }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException) { }
        }
        return Task.CompletedTask;
    }

    // Переменные окружения — путь только когда реально подставляются как путь; иначе диагностика железа
    // ($env:COMPUTERNAME) не должна считаться «командой с путями вне проекта».
    private static Task EnvPathsOutsideAsync()
    {
        var root = Path.Combine(Path.GetTempPath(), "conexy-env-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(root);
        try
        {
            Assert(!CommandPolicy.ReferencesOutside("$env:COMPUTERNAME", root),
                "a bare $env:COMPUTERNAME is not an outside path");
            Assert(!CommandPolicy.ReferencesOutside("$env:PROCESSOR_ARCHITECTURE", root),
                "a bare $env:PROCESSOR_ARCHITECTURE is not an outside path");
            Assert(!CommandPolicy.ReferencesOutside("$env:NUMBER_OF_PROCESSORS", root),
                "a bare $env:NUMBER_OF_PROCESSORS is not an outside path");
            Assert(CommandPolicy.ReferencesOutside(@"Get-Item $env:APPDATA\ConexyAI\config.json", root),
                "an env variable used as a path prefix is outside");
            Assert(CommandPolicy.ReferencesOutside(@"%USERPROFILE%\x", root),
                "a cmd-style env path is outside");
            Assert(CommandPolicy.ReferencesOutside(@"D:\models", root), "a drive path is outside");
            Assert(!CommandPolicy.ReferencesOutside("npm test", root), "a plain command stays inside");
            Assert(CommandPolicy.ReferencesOutside(@"..\x", root), "«..» is outside");
        }
        finally
        {
            try { Directory.Delete(root, recursive: true); }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException) { }
        }
        return Task.CompletedTask;
    }

    private static readonly StringComparison PathCmp =
        OperatingSystem.IsWindows() ? StringComparison.OrdinalIgnoreCase : StringComparison.Ordinal;

    private static RoutingApprover Approver(ICommandApprover console, bool fullControl) =>
        new(console, new RemoteApprover(),
            () => ClientConfig.RemoteLevelSafe,
            () => fullControl,
            // Окно визуального десктопа в тестах не ищем: маршрутизация должна быть детерминированной.
            () => false);

    private static IDisposable UsingTool(string root, string tool)
    {
        var previous = ToolCallContext.Current;
        ToolCallContext.Current = new ToolCallInfo(Guid.NewGuid(), true, root) { Tool = tool };
        return new RestoreToolContext(previous);
    }

    private sealed class RestoreToolContext(ToolCallInfo? previous) : IDisposable
    {
        public void Dispose() => ToolCallContext.Current = previous;
    }

    private static void AssertThrows(Action action, string message)
    {
        try
        {
            action();
        }
        catch (ToolException)
        {
            return;
        }
        throw new InvalidOperationException($"Assertion failed: {message}");
    }

    private static void Assert(bool condition, string message) => TestRegistry.Assert(condition, message);

    private sealed class RecordingApprover(bool allow) : ICommandApprover
    {
        public int Calls { get; private set; }
        public int SensitiveCalls { get; private set; }

        public Task<bool> ApproveAsync(string command, string workingDirectory, CancellationToken ct) =>
            ApproveAsync("Bash", command, workingDirectory, ct);

        public Task<bool> ApproveAsync(string title, string details, string workingDirectory, CancellationToken ct)
        {
            Calls++;
            return Task.FromResult(allow);
        }

        public Task<bool> ApproveCommandAsync(string command, string? description, string workingDirectory, CancellationToken ct)
        {
            Calls++;
            return Task.FromResult(allow);
        }

        public Task<bool> ApproveSensitiveAsync(string title, string details, string where, CancellationToken ct)
        {
            SensitiveCalls++;
            return Task.FromResult(allow);
        }
    }
}
