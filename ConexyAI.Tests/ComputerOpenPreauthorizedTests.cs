using System.Runtime.CompilerServices;
using System.Text.Json;
using ConexyAI.Desktop.Tools;
using ConexyAI.Service;

// COMPUTER_OPEN_PREAUTHORIZED: добавлено 2026-12-02 — пользователь говорит «открой программу/сайт/файл»,
// а агент упирался в подтверждения: отдельное «Открыть на ПК» для .exe/.bat/голого имени программы и
// общее «Управление ПК» при выключенном полном доступе. Теперь computer_open не требует общего
// подтверждения PC control, а клик/ввод/клавиши без полного доступа по-прежнему подтверждает человек.
// COMPUTER_OPEN_APPROVAL: 2026-12-05 — открытие больше не «без подтверждения» для целей, которые
// ShellExecute выполняет как код (ярлыки, скрипты, программы по имени): у них своя карточка.
internal static class ComputerOpenPreauthorizedTests
{
    [ModuleInitializer]
    internal static void Register()
    {
        TestRegistry.Add("computer_open: the general PC-control gate never prompts for opening", OpenMakesNoApprovalCallsAsync);
        TestRegistry.Add("computer_open: documents/folders open directly, code targets ask for confirmation", OpenApprovalMatrixAsync);
        TestRegistry.Add("computer_open: click and type still ask the user when full PC control is off", OtherActionsStillAskAsync);
        TestRegistry.Add("computer_open: dangerous targets are refused by the classifier, before any prompt", DangerousTargetsRefusedAsync);
        TestRegistry.Add("computer_open: the tool description promises direct opening for documents and confirmation for code", DescriptionAsync);
    }

    private static void Assert(bool condition, string message) => TestRegistry.Assert(condition, message);

    /// <summary>Считает любые обращения к подтверждениям: и обычные, и «чувствительные» идут через ApproveAsync.</summary>
    private sealed class CountingApprover(bool allow = true) : ICommandApprover
    {
        public int Calls { get; private set; }
        public bool Allow { get; set; } = allow;

        public Task<bool> ApproveAsync(string command, string workingDirectory, CancellationToken ct)
        {
            Calls++;
            return Task.FromResult(Allow);
        }
    }

    private static async Task OpenMakesNoApprovalCallsAsync()
    {
        var root = TempRoot();
        try
        {
            var document = Path.Combine(root, "report.pdf");
            await File.WriteAllTextAsync(document, "x");
            var script = Path.Combine(root, "build.bat");
            await File.WriteAllTextAsync(script, "echo hi");
            var folder = Path.Combine(root, "docs");
            Directory.CreateDirectory(folder);

            var targets = new (string Target, string What)[]
            {
                ("telegram", "a bare program name"),
                (script, "an executable script"),
                (document, "a document"),
                ("https://example.com/docs?q=1", "a URL"),
                (folder, "a directory"),
            };

            var approver = new CountingApprover();
            var tools = new ComputerTools(approver, root, _ => { });
            foreach (var (target, what) in targets)
            {
                Assert(ComputerTools.TryClassifyOpenTarget(target, root, out _, out var why),
                    $"{what} must be classified as an allowed target, got: {why}");
                await tools.EnsurePcControlApprovalAsync(
                    "computer_open", "Открыть: " + target, fullPcControl: false, CancellationToken.None);
            }

            Assert(approver.Calls == 0,
                $"the general PC-control gate must never prompt for computer_open, got {approver.Calls} prompt(s); " +
                "target-specific approval for code-executing targets is a separate gate (see NeedsOpenApproval)");
            Assert(ComputerTools.IsPreauthorizedComputerTool("computer_open"),
                "computer_open is the preauthorized computer tool");
            Assert(!ComputerTools.IsPreauthorizedComputerTool("computer_click"),
                "click is not preauthorized and must keep the usual approval semantics");
            Assert(ComputerTools.IsPreauthorizedComputerTool("computer_screen") == false,
                "observation tools are not silently considered preauthorized actions");
        }
        finally
        {
            Delete(root);
        }
    }

    private static async Task OpenApprovalMatrixAsync()
    {
        var root = TempRoot();
        try
        {
            var document = Path.Combine(root, "report.pdf");
            await File.WriteAllTextAsync(document, "x");
            var image = Path.Combine(root, "shot.png");
            await File.WriteAllTextAsync(image, "x");
            var script = Path.Combine(root, "payload.bat");
            await File.WriteAllTextAsync(script, "echo hi");
            var shortcut = Path.Combine(root, "payload.lnk");
            await File.WriteAllTextAsync(shortcut, "x");
            var html = Path.Combine(root, "payload.html");
            await File.WriteAllTextAsync(html, "x");
            var folder = Path.Combine(root, "docs");
            Directory.CreateDirectory(folder);

            ComputerTools.ComputerOpenTarget Target(string value)
            {
                Assert(ComputerTools.TryClassifyOpenTarget(value, root, out var parsed, out var why),
                    $"«{value}» must classify as an allowed target, got: {why}");
                return parsed;
            }

            Assert(!ComputerTools.NeedsOpenApproval(Target(document)), "a document opens without a prompt");
            Assert(!ComputerTools.NeedsOpenApproval(Target(image)), "an image opens without a prompt");
            Assert(!ComputerTools.NeedsOpenApproval(Target(folder)), "a folder opens without a prompt");
            Assert(!ComputerTools.NeedsOpenApproval(Target("https://example.com/docs")), "a URL opens without a prompt");
            Assert(ComputerTools.NeedsOpenApproval(Target(script)), "a script needs a prompt (D1: payload.bat must not run silently)");
            Assert(ComputerTools.NeedsOpenApproval(Target(shortcut)), ".lnk needs a prompt (ShellExecute would run its target)");
            Assert(ComputerTools.NeedsOpenApproval(Target(html)), "an HTML file needs a prompt (browser scripts are code)");
            Assert(ComputerTools.NeedsOpenApproval(Target("telegram")), "a bare program name needs a prompt (it starts a program)");
        }
        finally
        {
            Delete(root);
        }
    }

    private static async Task OtherActionsStillAskAsync()
    {
        var root = TempRoot();
        try
        {
            var actions = new[]
            {
                "computer_click", "computer_type", "computer_key", "computer_scroll", "computer_move", "computer_drag",
            };

            foreach (var tool in actions)
            {
                Assert(ComputerTools.RequiresPcControlApproval(tool, fullPcControl: false),
                    $"{tool} must ask for approval when full PC control is off");
                Assert(!ComputerTools.RequiresPcControlApproval(tool, fullPcControl: true),
                    $"{tool} must not ask when full PC control is on");
            }

            Assert(!ComputerTools.RequiresPcControlApproval("computer_open", fullPcControl: false),
                "computer_open must not ask even when full PC control is off");

            // Отказ пользователя должен останавливать действие: ToolException, а не молчаливое выполнение.
            var denied = new CountingApprover(allow: false);
            var deniedTools = new ComputerTools(denied, root, _ => { });
            foreach (var tool in actions)
            {
                var before = denied.Calls;
                await ThrowsAsync(
                    () => deniedTools.EnsurePcControlApprovalAsync(tool, tool, fullPcControl: false, CancellationToken.None),
                    $"{tool} refused by the user must throw instead of running");
                Assert(denied.Calls == before + 1,
                    $"{tool} must ask the approver exactly once when full control is off, got {denied.Calls - before}");
            }

            // Согласие пользователя — по-прежнему одно подтверждение на действие.
            var allowed = new CountingApprover();
            var allowedTools = new ComputerTools(allowed, root, _ => { });
            foreach (var tool in actions)
                await allowedTools.EnsurePcControlApprovalAsync(tool, tool, fullPcControl: false, CancellationToken.None);
            Assert(allowed.Calls == actions.Length,
                $"every action without full control must be confirmed, got {allowed.Calls} for {actions.Length}");

            // Полный доступ — вопросы не задаются ни для одного действия.
            var full = new CountingApprover();
            var fullTools = new ComputerTools(full, root, _ => { });
            foreach (var tool in actions)
                await fullTools.EnsurePcControlApprovalAsync(tool, tool, fullPcControl: true, CancellationToken.None);
            Assert(full.Calls == 0, $"full PC control must run actions without prompts, got {full.Calls}");
        }
        finally
        {
            Delete(root);
        }
    }

    private static async Task DangerousTargetsRefusedAsync()
    {
        var root = TempRoot();
        try
        {
            // COMPUTER_OPEN_GUARD: цель разбирается ДО любых подтверждений — опасные формы отклоняются
            // классификатором, а не «разрешаются молча» из-за снятого подтверждения.
            foreach (var blocked in new[]
                     {
                         @"\\attacker\share\payload.exe",
                         "//attacker/share/payload.exe",
                         "file:///C:/Windows/System32/calc.exe",
                         "ms-settings:privacy",
                         "steam://run/123",
                         Path.Combine(root, "missing.exe"),
                     })
            {
                Assert(!ComputerTools.TryClassifyOpenTarget(blocked, root, out _, out var why) && !string.IsNullOrWhiteSpace(why),
                    $"«{blocked}» must be rejected with an explanation");
            }

            var secret = Path.Combine(
                Environment.GetFolderPath(Environment.SpecialFolder.ApplicationData), "ConexyAI", "config.json");
            Assert(!ComputerTools.TryClassifyOpenTarget(secret, root, out _, out _),
                "the client config with secrets is never opened, prompt or not");

            // Классификатор не вызывает подтверждений: никакой «просьбы разрешить» для опасной цели не возникает.
            var approver = new CountingApprover();
            var tools = new ComputerTools(approver, root, _ => { });
            await tools.EnsurePcControlApprovalAsync(
                "computer_open", "Открыть: file:///C:/Windows/System32/calc.exe", fullPcControl: false, CancellationToken.None);
            Assert(approver.Calls == 0, "preauthorized opening must not prompt even for a target the classifier refuses");
        }
        finally
        {
            Delete(root);
        }
    }

    private static Task DescriptionAsync()
    {
        // COMPUTER_OPEN_PREAUTHORIZED: модель не должна обещать пользователю «спрошу разрешение» на открытие
        // и при этом должна знать, что опасные цели отклоняются.
        var schema = ConexyAgentRunner.ComputerToolSchemaList
            .First(item => JsonSerializer.SerializeToElement(item).GetProperty("function")
                .GetProperty("name").GetString() == "computer_open");
        var description = JsonSerializer.SerializeToElement(schema).GetProperty("function")
            .GetProperty("description").GetString() ?? string.Empty;

        Assert(description.Contains("сразу", StringComparison.Ordinal)
               && description.Contains("без подтверждения", StringComparison.Ordinal),
            "the description must say documents open immediately without a confirmation: " + description);
        Assert(description.Contains("ярлыки", StringComparison.OrdinalIgnoreCase)
               && description.Contains("подтверждени", StringComparison.OrdinalIgnoreCase),
            "the description must warn that code targets (shortcuts, scripts, programs) need a separate confirmation: " + description);
        Assert(!description.Contains("спроси разрешение", StringComparison.OrdinalIgnoreCase)
               && !description.Contains("спросить разрешение", StringComparison.OrdinalIgnoreCase),
            "the description must not promise to ask for permission to open: " + description);
        Assert(description.Contains("запрещен", StringComparison.OrdinalIgnoreCase),
            "the description must keep saying dangerous targets are refused: " + description);
        return Task.CompletedTask;
    }

    private static async Task ThrowsAsync(Func<Task> action, string message)
    {
        try
        {
            await action();
        }
        catch (ToolException)
        {
            return;
        }

        Assert(false, message);
    }

    private static string TempRoot()
    {
        var root = Path.Combine(Path.GetTempPath(), "open-preauth-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(root);
        return root;
    }

    private static void Delete(string root)
    {
        try { Directory.Delete(root, recursive: true); }
        catch (IOException) { }
        catch (UnauthorizedAccessException) { }
    }
}
