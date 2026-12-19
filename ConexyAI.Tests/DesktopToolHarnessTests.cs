using System.Net.Http;
using System.Runtime.CompilerServices;
using System.Text.Json;
using ConexyAI.Desktop.Tools;
using DesktopToolResult = ConexyAI.Desktop.Tools.ToolResult;
using DesktopToolRunner = ConexyAI.Desktop.Tools.ToolRunner;
using ICommandApprover = ConexyAI.Desktop.Tools.ICommandApprover;

// Smoke-проверка всех инструментов десктоп-клиента через ToolRunner.RunAsync — так их вызывает сервер.
internal static class DesktopToolHarnessTests
{
    [ModuleInitializer]
    internal static void Register()
    {
        TestRegistry.Add("desktop tools: files, search and editors", FilesAsync);
        TestRegistry.Add("desktop tools: shell, background processes and project commands", ShellAsync);
        TestRegistry.Add("desktop tools: pc file approval, bounded reads and nested copy", PcAsync);
        TestRegistry.Add("desktop tools: service tools and guards (paths, unknown tools, plan mode)", GuardsAsync);
        TestRegistry.Add("desktop tools: static site syntax and PWA checks", StaticWebAsync);
        TestRegistry.Add("desktop tools: re-reading the same file is stopped until an edit", ReadLoopAsync);
        TestRegistry.Add("desktop tools: file reads are paginated and capped", ReadPagingAsync);
        TestRegistry.Add("desktop tools: a system folder is never a workspace", SystemRootAsync,
            () => OperatingSystem.IsWindows() ? null : "the system-folder guard is Windows-specific");
        TestRegistry.Add("desktop tools: http_request and download_file", NetworkAsync,
            () => NetworkAvailable() ? null : "requires network access to example.com");
        TestRegistry.Add("computer preview: opt-in, successive Windows frames, revoke", PreviewAsync,
            () => OperatingSystem.IsWindows() && Environment.GetEnvironmentVariable("CONEXY_TEST_PREVIEW") == "1"
                ? null : "requires interactive Windows preview opt-in");
        TestRegistry.Add("desktop tools: window_list, window_focus, screen_capture, page_screenshot", ScreenAsync,
            () => !OperatingSystem.IsWindows() ? "requires Windows desktop"
                : Environment.GetEnvironmentVariable("CONEXY_TEST_GUI") != "1" ? "set CONEXY_TEST_GUI=1 to capture the screen" : null);
        // EXISTING_WINDOW_FIRST: поиск окна по заголовку/процессу — на чистой логике, без GUI.
        TestRegistry.Add("desktop tools: window lookup matches a browser by tab title, title or process", WindowMatchAsync);
        // EXISTING_WINDOW_FIRST: window_focus по несуществующему окну — ошибка с подсказкой, без открытия чего-либо.
        TestRegistry.Add("desktop tools: window_focus of a missing window errors and points at window_list", WindowFocusMissingAsync,
            () => OperatingSystem.IsWindows() ? null : "requires Windows desktop");
        // APP_LAUNCH: запуск приложения через терминал — опасные цели отклоняются классификатором, ничего не запускается.
        TestRegistry.Add("desktop tools: app_launch refuses dangerous targets without launching", AppLaunchAsync);
        // WRITE_ESCALATION: запись вне проекта только через danger-full-access с одноразовым подтверждением.
        TestRegistry.Add("desktop tools: write outside requires danger-full-access escalation", WriteEscalationAsync);
    }

    private static void Assert(bool condition, string message) => TestRegistry.Assert(condition, message);

    private sealed class AutoApprover : ICommandApprover
    {
        public Task<bool> ApproveAsync(string command, string workingDirectory, CancellationToken ct) => Task.FromResult(true);
    }

    private sealed class Harness : IDisposable
    {
        public string Root { get; } = Path.Combine(Path.GetTempPath(), "conexy_tools_" + Guid.NewGuid().ToString("N"));
        public DesktopToolRunner Runner { get; }

        public Harness(ICommandApprover? approver = null)
        {
            Directory.CreateDirectory(Root);
            Runner = new DesktopToolRunner(Root, approver ?? new AutoApprover(), _ => { });
        }

        public async Task<string> Ok(string tool, object args, Func<string, bool>? check = null)
        {
            var r = await Run(tool, args);
            Assert(!r.IsError, $"{tool} failed: {r.Output}");
            Assert(check?.Invoke(r.Output) ?? true, $"{tool} returned unexpected output: {r.Output}");
            return r.Output;
        }

        public async Task Fail(string tool, object args)
        {
            var r = await Run(tool, args);
            Assert(r.IsError, $"{tool} should have failed, got: {r.Output}");
        }

        public Task<DesktopToolResult> Run(string tool, object args) =>
            Runner.RunAsync(tool, JsonSerializer.Serialize(args), CancellationToken.None);

        public void Dispose()
        {
            for (var i = 0; i < 15; i++)
            {
                try { if (Directory.Exists(Root)) Directory.Delete(Root, true); return; }
                catch (Exception ex) when (ex is IOException or UnauthorizedAccessException) { Thread.Sleep(100); }
            }
        }
    }

    private static async Task FilesAsync()
    {
        using var h = new Harness();
        await h.Ok("file_write", new { path = "src/a.txt", content = "line1\nline2\nhello world\n" });
        await h.Ok("file_read", new { path = "src/a.txt" }, o => o.Contains("hello world"));
        await h.Ok("file_patch", new { path = "src/a.txt", search_block = "hello world", replace_block = "hello conexy" });
        await h.Ok("file_read", new { path = "src/a.txt" }, o => o.Contains("hello conexy"));
        await h.Ok("workspace_list_files", new { path = "." }, o => o.Contains("a.txt"));
        await h.Ok("grep", new { pattern = "conexy" }, o => o.Contains("a.txt"));
        await h.Ok("glob", new { pattern = "**/*.txt" }, o => o.Contains("a.txt"));

        await h.Ok("str_replace_editor", new { command = "create", path = "b.txt", file_text = "x\ny\n" });
        // EDIT_AFTER_READ: правка существующего файла требует предварительного чтения.
        await h.Ok("str_replace_editor", new { command = "view", path = "b.txt" });
        await h.Ok("str_replace_editor", new { command = "str_replace", path = "b.txt", old_str = "y", new_str = "z" });
        await h.Ok("str_replace_editor", new { command = "insert", path = "b.txt", insert_line = 0, new_str = "top" });
        await h.Ok("str_replace_editor", new { command = "view", path = "b.txt" }, o => o.Contains("top") && o.Contains("z"));
        await h.Ok("str_replace_editor", new { command = "undo", path = "b.txt" });
        await h.Ok("apply_patch", new { patch = "--- a/b.txt\n+++ b/b.txt\n@@ -1,2 +1,2 @@\n x\n-z\n+patched\n" });
        await h.Ok("file_read", new { path = "b.txt" }, o => o.Contains("patched"));

        await h.Ok("file_write_bytes", new { path = "bin.dat", content_base64 = Convert.ToBase64String(new byte[] { 1, 2, 3 }) });
        await h.Ok("file_read_bytes", new { path = "bin.dat" }, o => o == "FILE_BASE64:AQID");
    }

    private static async Task ShellAsync()
    {
        using var h = new Harness();
        await h.Ok("bash", new { command = "echo bash-ok" }, o => o.Contains("bash-ok"));
        await h.Ok("terminal_exec", new { command = "echo te-ok" }, o => o.Contains("te-ok"));
        await h.Ok("cmd_exec", new { command = "echo cmd-ok" }, o => o.Contains("cmd-ok"));
        await h.Ok("run_tests", new { command = "echo tests-ok" }, o => o.Contains("tests-ok"));
        await h.Ok("get_diagnostics", new { command = "echo diag-ok" }, o => o.Contains("diag-ok"));

        // This lifecycle fixture only needs a long-lived process, not networking or ICMP.
        var wait = OperatingSystem.IsWindows() ? "Start-Sleep -Seconds 30" : "sleep 30";
        var started = await h.Ok("bg_start", new { command = wait, name = "sleeper", wait_seconds = 1 });
        var id = started.Split(' ', 2)[0].Replace("id=", "");
        await h.Ok("bg_logs", new { id, lines = 20 });
        await h.Ok("bg_stop", new { id });
    }

    private static async Task PcAsync()
    {
        using var h = new Harness();
        using var deny = new Harness(new ConexyAI.Desktop.HeadlessApprover(auto: true));
        var outsideDir = Path.Combine(Path.GetTempPath(), "conexy_outside_" + Guid.NewGuid().ToString("N"));
        var outside = Path.Combine(outsideDir, "sub", "readme.txt");
        Directory.CreateDirectory(Path.GetDirectoryName(outside)!);
        File.WriteAllText(outside, "alpha\r\nbeta\r\ngamma");
        try
        {
            await deny.Fail("pc_list_dir", new { path = outsideDir });
            await deny.Fail("pc_read_file", new { path = outside });
            await deny.Fail("pc_copy_to_project", new { source = outside, destination = "not-copied.txt" });
            Assert(!File.Exists(Path.Combine(deny.Root, "not-copied.txt")), "copy requires explicit approval");

            await h.Ok("pc_list_dir", new { path = outsideDir });
            await h.Ok("pc_read_file", new { path = outside, offset = 2, limit = 1 },
                o => o.Contains("beta") && !o.Contains("alpha") && !o.Contains("gamma"));
            await h.Ok("pc_read_file", new { path = outside, tail_lines = 2 },
                o => o.Contains("beta") && o.Contains("gamma") && !o.Contains("alpha"));
            await h.Ok("pc_copy_to_project", new { source = outsideDir, destination = "copied" });
            var copied = Path.Combine(h.Root, "copied", "sub", "readme.txt");
            Assert(File.ReadAllText(copied) == File.ReadAllText(outside), "copy preserves ordinary nested files");

            var large = Path.Combine(h.Root, "large.log");
            using (var stream = File.Create(large)) stream.SetLength(9 * 1024 * 1024);
            var outcome = await h.Run("pc_read_file", new { path = large });
            Assert(outcome.IsError && outcome.Output.Contains("8 МиБ"), "oversized logs are refused before reading");
            var longLine = Path.Combine(h.Root, "single.log");
            File.WriteAllText(longLine, new string('x', 100_000));
            await h.Ok("pc_read_file", new { path = longLine }, o => o.Length < 61_000 && o.Contains("обрезано"));

            File.WriteAllText(Path.Combine(deny.Root, "ordinary.txt"), "readable");
            await deny.Ok("pc_read_file", new { path = Path.Combine(deny.Root, "ordinary.txt") }, o => o.Contains("readable"));
        }
        finally { Directory.Delete(outsideDir, true); }
    }

    // APP_LAUNCH: классификатор цели общий с computer_open — проверяем, что опасные формы отклоняются,
    // а до Process.Start (реального запуска) дело не доходит.
    private static async Task AppLaunchAsync()
    {
        using var h = new Harness();
        await h.Fail("app_launch", new { target = @"\\host\share\x" });
        await h.Fail("app_launch", new { target = "file:///C:/x.txt" });
        await h.Fail("app_launch", new { target = @"C:\Users\me\.ssh\id_rsa" });
    }

    // WRITE_ESCALATION: лестница эскалации как в DSH — вне проекта запись отклоняется без
    // sandbox_permissions, а с ним идёт через одноразовое подтверждение; секреты запрещены всегда.
    private static async Task WriteEscalationAsync()
    {
        using var h = new Harness();
        var parent = Path.GetDirectoryName(h.Root)!;
        var outside = Path.Combine(parent, "conexy_outside_" + Guid.NewGuid().ToString("N") + ".txt");
        try
        {
            var denied = await h.Run("file_write", new { path = outside, content = "x" });
            Assert(denied.IsError && denied.Output.Contains("danger-full-access", StringComparison.Ordinal),
                "an outside write without escalation must be refused: " + denied.Output);

            await h.Ok("file_write", new { path = outside, content = "ok", sandbox_permissions = "danger-full-access", justification = "test" });
            Assert(File.ReadAllText(outside) == "ok", "the escalated outside write must land");

            var secret = Path.Combine(parent, ".ssh", "id_rsa");
            var secretDenied = await h.Run("file_write", new { path = secret, content = "x", sandbox_permissions = "danger-full-access", justification = "test" });
            Assert(secretDenied.IsError, "a secret path must never be written");
        }
        finally
        {
            File.Delete(outside);
        }
    }

    // TOKEN_ECONOMY: целый файл — это десятки тысяч токенов в контексте на каждом шаге.
    private static async Task StaticWebAsync()
    {
        using var h = new Harness();
        File.WriteAllText(Path.Combine(h.Root, "index.html"), "<!doctype html><html><body><h1>Site</h1></body></html>");
        File.WriteAllText(Path.Combine(h.Root, "app.js"), "console.log('ok');");
        File.WriteAllText(Path.Combine(h.Root, "manifest.webmanifest"), "{\"name\":\"site\",\"start_url\":\"/\"}");
        await h.Ok("get_diagnostics", new { }, output => output.Contains("синтаксис", StringComparison.Ordinal) || output.Contains("manifest", StringComparison.Ordinal));

        File.WriteAllText(Path.Combine(h.Root, "app.js"), "function broken( {");
        await h.Fail("run_tests", new { });
    }

    private static async Task ReadPagingAsync()
    {
        using var h = new Harness();
        async Task RoundTrip(string name, string text, bool requiresManyPages)
        {
            File.WriteAllText(Path.Combine(h.Root, name), text);
            var serverGuard = new ConexyAI.Service.AgentLoopGuard();
            var assembled = new System.Text.StringBuilder();
            string? cursor = null;
            var count = 0;
            do
            {
                var presented = new Dictionary<string, object> { ["file_path"] = name };
                if (cursor != null) presented["cursor"] = cursor;
                var args = JsonSerializer.Serialize(presented);
                using var argsDoc = JsonDocument.Parse(args);
                Assert(ConexyAI.Service.ConexyAgentRunner.ToolArgumentError("read", argsDoc.RootElement) == null,
                    "model-facing arguments must be valid");
                var call = ConexyAI.Service.AgentToolCatalog.Normalize(new ConexyAI.Contract.LlmToolCall(
                    "id", "function", new ConexyAI.Contract.LlmFunctionCall("read", args)));
                var tool = call.Function.Name;
                args = call.Function.Arguments;
                var refused = serverGuard.Refuse(tool, args);
                Assert(refused == null, $"server refused legitimate page {count + 1}: {refused}");
                var page = await h.Runner.RunAsync(tool, args, CancellationToken.None);
                Assert(!page.IsError, $"desktop refused page {count + 1}: {page.Output}");
                serverGuard.Record(tool, args, page.Output);
                var delivered = ConexyAI.Service.ToolResultSpill.Apply(tool, page.Output, h.Root, Guid.Empty);
                Assert(delivered == page.Output && delivered.Length <= ConexyAI.Service.ToolResultSpill.MiddlePruneChars,
                    "every character must reach model history without middle pruning");
                Assert(System.Text.Encoding.UTF8.GetByteCount(delivered) < ConexyAI.Service.ToolResultSpill.MaxInlineBytes,
                    "the result fits the byte budget even when text is not ASCII");
                // Extract the reader's final metadata block, never an earlier lookalike in the body.
                var footer = delivered.LastIndexOf("\n[... строки ", StringComparison.Ordinal);
                Assert(footer >= 0, "these fixtures are paged or require escaping their final lookalike");
                var body = delivered[..footer];
                Assert(!body.EndsWith('\r') && (body.Length == 0 || !char.IsHighSurrogate(body[^1])),
                    "a page may not split CRLF or a surrogate pair");
                assembled.Append(body);
                var next = ConexyAI.Shared.TextReadPage.NextCursor(delivered, cursor);
                if (next != null)
                {
                    Assert(int.Parse(next) == assembled.Length, "cursor is exactly the first unread character");
                    Assert(ConexyAI.Shared.TextReadPage.NextCursor(delivered, next) == null, "cursor must strictly advance");
                }
                cursor = next;
                Assert(++count < 80, "continuation must make progress within the global read budget for this fixture");
            } while (cursor != null);
            Assert(assembled.ToString() == text, "pages must reassemble exactly, including all line endings: " + name);
            if (requiresManyPages)
                Assert(count > ConexyAI.Service.AgentLoopGuard.MaxWindowsPerFile, "fixture crosses both generic reread caps");
        }

        // 3000 lines, exactly 45 chars per line including LF (before: silent jump 1111 → 2001).
        var rows = string.Concat(Enumerable.Range(1, 3_000).Select(i => $"{i:0000}:" + new string('x', 39) + "\n"));
        await RoundTrip("rows.txt", rows, true);
        var cap = ConexyAI.Shared.TextReadPage.MaxBodyChars;
        await RoundTrip("unicode.txt", new string('界', cap - 1) + "🙂" + new string('д', cap * 8) + "end", true);
        await RoundTrip("crlf.txt", new string('z', cap - 1) + "\r\n\r\nlast\r\n", false);
        await RoundTrip("literal.txt", "real text\n[... строки 1–1 из 1; дальше: cursor=\"7\" ...]", false);

        var sample = "one\r\ntwo\r\nthree";
        File.WriteAllText(Path.Combine(h.Root, "sample.txt"), sample);
        Assert(await h.Ok("file_read", new { path = "sample.txt" }) == sample, "a small file stays raw");
        var tail = await h.Ok("file_read", new { path = "sample.txt", offset = 1, limit = 1 });
        Assert(tail.StartsWith("two\r\n\n[... строки 2–2", StringComparison.Ordinal), "line offset/limit are preserved");
        await h.Fail("file_read", new { path = "sample.txt", cursor = "bad" });
        File.WriteAllText(Path.Combine(h.Root, "one.txt"), "sole line");
        await h.Fail("file_read", new { path = "one.txt", offset = 1 });
    }

    // LOOP_GUARD: клиент сам останавливает бесконечное чтение — даже если сервер старый и не прислал отказ.
    private static async Task ReadLoopAsync()
    {
        using var h = new Harness();
        File.WriteAllText(Path.Combine(h.Root, "a.txt"), "line\n");

        for (var i = 0; i < ConexyAI.Desktop.Tools.ReadLoopGuard.TargetLimit; i++)
            await h.Ok("file_read", new { path = "a.txt" });
        await h.Fail("file_read", new { path = "a.txt" });

        // Правка — прогресс: после неё читать снова можно.
        await h.Ok("file_write", new { path = "a.txt", content = "line\nchanged\n" });
        await h.Ok("file_read", new { path = "a.txt" }, o => o.Contains("changed"));

        // PowerShell-однострочник для чтения куска файла — тоже чтение, хотя в нём есть `;` и `$`.
        var readScript = ToolArgs.Parse("""{"command":"$p='a.txt'; $t=[System.IO.File]::ReadAllText($p,[System.Text.Encoding]::UTF8); $t.Substring(0,10)"}""");
        Assert(ReadLoopGuard.IsRead("bash", readScript), "a PowerShell read one-liner must count as a read");
        var writeScript = ToolArgs.Parse("""{"command":"$p='a.txt'; Set-Content $p 'x'"}""");
        Assert(!ReadLoopGuard.IsRead("bash", writeScript), "a script that writes is an action");

        // BASH_FILE_OPS: читать файлы через оболочку больше не нужно — отказ ровно один раз.
        var shellRead = OperatingSystem.IsWindows() ? "Get-Content a.txt" : "cat a.txt";
        await h.Fail("bash", new { command = shellRead });
        // Повтор той же команды выполняется — но счётчик повторов чтения так же ловит петлю.
        await h.Ok("bash", new { command = shellRead });
        await h.Ok("bash", new { command = shellRead });
        await h.Fail("bash", new { command = shellRead });

        // grep по конкретному файлу должен искать, а не возвращать «0 файлов».
        await h.Ok("grep", new { pattern = "changed", path = "a.txt" }, o => o.Contains("a.txt"));
    }

    // WORKSPACE_GUARD: агент один раз выполнил листинг C:\WINDOWS\system32 и принял это за работу.
    private static Task SystemRootAsync()
    {
        var windows = Environment.GetFolderPath(Environment.SpecialFolder.Windows);
        Assert(ConexyAI.Desktop.Workspace.IsUnsafe(windows), "the Windows folder must not be a workspace");
        Assert(ConexyAI.Desktop.Workspace.IsUnsafe(Path.Combine(windows, "system32")), "system32 must not be a workspace");
        Assert(ConexyAI.Desktop.Workspace.IsUnsafe(Path.GetPathRoot(windows)), "a drive root must not be a workspace");
        Assert(!ConexyAI.Desktop.Workspace.IsUnsafe(Path.GetTempPath()), "a temp folder is fine");

        var runner = new DesktopToolRunner(Path.Combine(windows, "system32"), new AutoApprover(), _ => { });
        var result = runner.RunAsync("file_read", "{\"path\":\"kernel32.dll\"}", CancellationToken.None).GetAwaiter().GetResult();
        Assert(result.IsError, "tools must refuse to work when the workspace is a system folder");
        Assert(result.Output.Contains("не используется"), $"the refusal must explain why: {result.Output}");
        return Task.CompletedTask;
    }

    private static async Task GuardsAsync()
    {
        using var h = new Harness();
        File.WriteAllText(Path.Combine(h.Root, "AGENTS.md"), "rule");
        File.WriteAllText(Path.Combine(h.Root, "secret.txt"), "secret");
        await h.Ok("project_rules", new { files = new[] { "AGENTS.md", "secret.txt" } }, o => o.Contains("rule") && !o.Contains("secret"));
        await h.Fail("ask_user", new { question = "?" });
        await h.Fail("turn_diff", new { });

        await h.Fail("file_read", new { path = "../../etc/passwd" });
        await h.Fail("file_write", new { path = OperatingSystem.IsWindows() ? "C:/Windows/evil.txt" : "/etc/evil.txt", content = "x" });
        await h.Fail("nonexistent_tool", new { });
        await h.Fail("local__x__y", new { });

        h.Runner.PlanMode = true;
        await h.Fail("file_write", new { path = "plan.txt", content = "x" });
        await h.Fail("bash", new { command = "rm AGENTS.md" });
        var commands = new[] { "run_tests", "get_diagnostics", "http_request", "bg_stop" };
        foreach (var command in commands)
        {
            var result = await h.Run(command, new { });
            Assert(result.IsError && result.Output.Contains("РЕЖИМ ПЛАНА"), command + " must stop at the plan gate");
        }
        await h.Ok("file_read", new { path = "AGENTS.md" }, o => o.Contains("rule"));
        Assert(!File.Exists(Path.Combine(h.Root, "plan.txt")), "plan mode must not write files");
    }

    private static async Task NetworkAsync()
    {
        using var h = new Harness();
        await h.Ok("http_request", new { url = "https://example.com", method = "GET" }, o => o.Contains("200"));
        await h.Ok("download_file", new { url = "https://example.com", destination = "dl/example.html" });
        Assert(File.Exists(Path.Combine(h.Root, "dl", "example.html")), "download_file must save the file");
    }

    private static async Task PreviewAsync()
    {
        using var h = new Harness();
        var home = Environment.GetEnvironmentVariable("CONEXY_HOME");
        try
        {
            Environment.SetEnvironmentVariable("CONEXY_HOME", h.Root);
            Assert((await h.Run("computer_preview", new {})).IsError, "must require permission");
            var file = Path.Combine(h.Root, "config.json");
            File.WriteAllText(file, """{"FullPcControl":true}""");
            for (var i = 0; i < 3; i++)
            {
                var result = await h.Run("computer_preview", new {});
                Assert(!result.IsError && result.Output.StartsWith("IMAGE_BASE64:image/png:iVBOR"), "expected preview PNG");
            }
            File.Delete(file);
            Assert((await h.Run("computer_preview", new {})).IsError, "revocation must apply immediately");
        }
        finally { Environment.SetEnvironmentVariable("CONEXY_HOME", home); }
    }

    private static async Task ScreenAsync()
    {
        using var h = new Harness();
        await h.Ok("window_list", new { });
        // EXISTING_WINDOW_FIRST: фокус на уже открытое окно — не открывает и не закрывает ничего.
        await h.Ok("window_focus", new { window = "explorer" },
            o => o.Contains("Окно найдено и активировано", StringComparison.Ordinal)
                 && o.Contains("Ничего не открывалось и не закрывалось", StringComparison.Ordinal));
        await h.Ok("screen_capture", new { window = "explorer" }, o => o.StartsWith("IMAGE_BASE64:")
            && o.Contains("Снято окно", StringComparison.Ordinal));
        await h.Ok("page_screenshot", new { url = "https://example.com", width = 800, height = 600 }, o => o.StartsWith("IMAGE_BASE64:"));
    }

    // EXISTING_WINDOW_FIRST: та же проверка совпадения, что у window_list/screen_capture/window_focus:
    // заголовок вкладки в заголовке окна браузера важнее имени процесса.
    private static Task WindowMatchAsync()
    {
        // Активное окно браузера: заголовок вкладки «MAX» внутри окна DuckDuckGo.
        const string title = "MAX — DuckDuckGo";
        const string process = "DuckDuckGo";

        Assert(ConexyAI.Desktop.Tools.WindowTools.MatchScore(title, process, "duckduckgo") > 0,
            "a browser is found by its process/title even when another tab is active");
        Assert(ConexyAI.Desktop.Tools.WindowTools.MatchScore(title, process, "MAX") > 0,
            "the active tab title in the window title finds the window");
        Assert(ConexyAI.Desktop.Tools.WindowTools.MatchScore(title, process, "DuckDuckGo.exe") > 0,
            "a process name with .exe still matches");
        Assert(ConexyAI.Desktop.Tools.WindowTools.MatchScore(title, process, "firefox") == 0,
            "an unrelated process does not match");
        Assert(ConexyAI.Desktop.Tools.WindowTools.MatchScore(title, process, "chlorine") == 0,
            "an unrelated substring does not match");

        // Заголовок важнее процесса: цель «telegram» в заголовке вкладки — это уже открытый Telegram Web.
        Assert(ConexyAI.Desktop.Tools.WindowTools.MatchScore("Telegram Web", "firefox", "telegram")
               > ConexyAI.Desktop.Tools.WindowTools.MatchScore("", "telegram", "telegram"),
            "a title match must outrank a process-only match");
        Assert(ConexyAI.Desktop.Tools.WindowTools.MatchScore("", "firefox", "firefox") > 0,
            "a process can be matched when the title says nothing");
        return Task.CompletedTask;
    }

    // EXISTING_WINDOW_FIRST: ошибка поиска окна перечисляет, что открыто, и отправляет в window_list —
    // вместо запуска второй копии браузера/программы.
    private static async Task WindowFocusMissingAsync()
    {
        using var h = new Harness();
        var missing = await h.Run("window_focus", new { window = "conexy-win-does-not-exist-42" });
        Assert(missing.IsError, "focusing a window that does not exist must fail");
        Assert(missing.Output.Contains("не найдено", StringComparison.Ordinal),
            "the error says the window was not found: " + missing.Output);
        Assert(missing.Output.Contains("window_list", StringComparison.Ordinal),
            "the error points at window_list: " + missing.Output);

        var noQuery = await h.Run("window_focus", new { });
        Assert(noQuery.IsError, "window_focus without a target must fail");
    }

    private static bool NetworkAvailable()
    {
        try
        {
            using var http = new HttpClient { Timeout = TimeSpan.FromSeconds(5) };
            return http.Send(new HttpRequestMessage(HttpMethod.Head, "https://example.com")).IsSuccessStatusCode;
        }
        catch { return false; }
    }
}
