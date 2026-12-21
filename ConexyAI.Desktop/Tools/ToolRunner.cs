namespace ConexyAI.Desktop.Tools;

/// <summary>Диспетчер инструментов, которые сервер просит выполнить на этом ПК.</summary>
public sealed class ToolRunner
{
    private readonly PathGuard _guard;
    private readonly FileTools _files;
    private readonly SearchTools _search;
    private readonly EditorTool _editor;
    private readonly PatchApplier _patch;
    private readonly ShellTool _shell;
    private readonly PcTools _pc;
    private readonly WindowTools _windows;
    private readonly ComputerTools _computer;
    // REPO_MAP: карта проекта на ПК — сервер не видит файлы пользователя, поэтому строит клиент.
    private readonly ProjectMapTool _repoMap;
    // LOCAL_WORKER: локальная модель на этом ПК — прогон помощника через device-канал.
    private readonly LocalModelClient _localModel = new();
    private readonly Action<string> _log;
    private readonly Mcp.LocalTools? _local;
    private readonly ICommandApprover _approver;
    // APP_CONSENT: согласие на запуск приложения на сессию (без повторных карточек для того же exe).
    private readonly AppConsentStore _appConsent = new();
    // HOOKS: хуки проекта (.conexy/hooks.json) — только для доверенной папки.
    private readonly HookRunner? _hooks;
    // LOOP_GUARD: счётчик чтений без правок — заслон работает даже со старой версией сервера.
    private readonly ReadLoopGuard _readGuard = new();
    // WEB_VERIFY: проверка работоспособности сайта в headless Edge/Chrome через CDP.
    private readonly WebVerifyTool _webVerify;
    // WRITE_CHURN: предел на полные перезаписи одного файла за сеанс.
    private readonly WriteChurnGuard _churnGuard = new();
    // BUILD_FILES_GUARD: агент менял файлы сборки/тестов — run_tests/get_diagnostics только с подтверждения.
    private volatile bool _buildFilesTouched;
    private string _buildFingerprint;

    /// <summary>Контрольные точки файлов за ходы агента (/rewind).</summary>
    public Checkpoints Checkpoints { get; } = new();

    // WEB_DEVICE: добавлено 2026-10-18 — исходники файлов по веб-задачам для turn_diff.
    public TaskChanges TaskChanges { get; } = new();

    /// <summary>
    /// Режим плана (/plan): агент только изучает проект. Запрет проверяет сам клиент — на послушание
    /// модели не полагаемся.
    /// </summary>
    public bool PlanMode { get; set; }

    public ToolRunner(string workspaceRoot, ICommandApprover approver, Action<string> log,
            Func<CancellationToken, Task<string?>>? gitHubToken = null, Mcp.LocalTools? local = null)
    {
        _local = local;
        _approver = approver;
        _hooks = HookRunner.Load(workspaceRoot, log);
        _guard = new PathGuard(workspaceRoot);
        Checkpoints.Attach(_guard);
        // WEB_DEVICE: добавлено 2026-10-18 — правки веб-задач не попадают в /rewind локального сеанса.
        _guard.BeforeWrite = path =>
        {
            if (ToolCallContext.Current is not { Remote: true })
                Checkpoints.BeforeWrite(path);
            TaskChanges.BeforeWrite(path);
            if (ProjectCommands.IsBuildDefinition(path, _guard.Root))
                _buildFilesTouched = true;
        };
        _buildFingerprint = ProjectCommands.Fingerprint(_guard.Root);
        _files = new FileTools(_guard, approver);
        _search = new SearchTools(_guard);
        _editor = new EditorTool(_guard, _files, approver);
        _patch = new PatchApplier(_guard);
        _shell = new ShellTool(_guard, approver, gitHubToken);
        _pc = new PcTools(_guard, approver, _shell, _appConsent);
        _webVerify = new WebVerifyTool(_pc);
        _windows = new WindowTools(approver, _guard.Root);
        _computer = new ComputerTools(approver, _guard.Root, log, _appConsent);
        _repoMap = new ProjectMapTool(_guard);
        _log = log;
    }

    internal WorkerTrees WorkerTrees { get; } = new();
    public string Root => _guard.Root;

    /// <summary>Новый ход/задача: счётчики чтения и перезаписей начинаются с нуля.</summary>
    public void ResetReadGuard()
    {
        _readGuard.Reset();
        _churnGuard.Reset();
    }

    public async Task<ToolResult> RunAsync(string tool, string argumentsJson, CancellationToken ct)
    {
        try
        {
            var args = ToolArgs.Parse(argumentsJson);
            // Owner preview reads must not run project hooks or update agent edit/read budgets.
            if (tool == "computer_preview")
                return await _computer.RunAsync(tool, args, ct);
            // Служебный запрос сервера в начале каждого хода — без строки в терминале.
            if (tool == "project_rules")
                return ProjectRules(args);
            // WEB_DEVICE: добавлено 2026-10-18 — итоговый diff задачи, тоже без строки в терминале.
            if (tool == "turn_diff")
                return ToolCallContext.Current is { TaskId: var taskId } && taskId != Guid.Empty
                    ? ToolResult.Ok(TaskChanges.BuildJson(taskId, _guard.Relative))
                    : ToolResult.Fail("turn_diff: неизвестна задача.");
            if (tool == "ask_user")
                return await AskUserAsync(args, ct);
            var planMode = PlanMode;
            if (planMode && PlanBlockReason(tool, args) is { } blocked)
                return ToolResult.Fail(blocked);
            // EDIT_AFTER_READ + BASH_FILE_OPS: проверки до выполнения — правка непрочитанного файла
            // и файловые операции через оболочку отклоняются с точным следующим шагом.
            if (_readGuard.Refuse(tool, args, FileExists) is { } readRefusal)
                return ToolResult.Fail(readRefusal);
            // WRITE_CHURN: полная перезапись одного файла снова и снова — не прогресс, а смена тактики
            // требуется: точечная правка по фактическому выводу проверки.
            if (_churnGuard.Refuse(tool, args) is { } churnRefusal)
                return ToolResult.Fail(churnRefusal);
            // REREAD_FASTPATH: то же чтение сразу после предыдущего — содержимое уже в контексте,
            // не отдаём его второй раз (экономия токенов на повторных file_read). Попытка всё равно
            // засчитывается счётчиком: третье подряд такое чтение упирается в обычный отказ стража.
            if (tool == "file_read" && _readGuard.AlreadyInContext(tool, args) is { } rereadNote)
            {
                _readGuard.RecordRepeatAttempt(tool, args);
                return ToolResult.Ok(rereadNote);
            }

            // REMOTE_APPROVAL_POLICY: имя инструмента нужно approver'у демона (install_software и т.п. с сайта нельзя).
            if (ToolCallContext.Current is { } call)
                ToolCallContext.Current = call with { Tool = tool };

            // DAEMON_LOG_MASK: в журнал демона не пишем токены из команд и URL.
            _log(SecretMask.Mask(Describe(tool, args)));

            // HOOKS: PreToolUse может заблокировать вызов до любых действий и добавить контекст.
            string? hookContext = null;
            if (!planMode && _hooks is { Enabled: true } && tool is not ("project_rules" or "turn_diff"))
            {
                if (await _hooks.BeforeAsync(tool, argumentsJson, ct) is { } hookDecision)
                {
                    if (hookDecision.Denied)
                        return ToolResult.Fail(hookDecision.Reason ?? "Вызов заблокирован хуком проекта.");
                    hookContext = hookDecision.Context;
                }
            }

            // LOCAL_MCP: Google и локальные MCP-серверы.
            if (tool.StartsWith("local__", StringComparison.Ordinal))
                return _local is null
                    ? ToolResult.Fail("Локальные инструменты не подключены.")
                    : await _local.CallAsync(tool, argumentsJson, _guard, ct);

            var hookedRead = tool == "file_read" && !planMode && _hooks is { Enabled: true }
                ? _files.PrepareRead(args) : null;
            using var snapshot = ToolCallContext.Current is not { Remote: true }
                ? Checkpoints.Track(tool) : null;
            var result = tool switch
            {
                "file_read" => hookedRead?.Invoke(TextReadPage.MaxBodyChars, false) ?? _files.Read(args),
                // Служебные: сервер собирает/разбирает .docx/.xlsx/.pptx/.pdf, а байты живут в папке проекта.
                "file_write_bytes" => await WriteBytesAsync(args, ct),
                "file_read_bytes" => ReadBytes(args),
                "file_write" => await _files.WriteAsync(args, ct),
                "file_patch" => await _files.PatchAsync(args, ct),
                "workspace_list_files" => _files.List(args),
                // REPO_MAP: карта проекта строится здесь, на ПК, где реально лежат файлы.
                "repo_map" => _repoMap.Run(args),
                // LOCAL_WORKER: ход локальной модели (тело chat.completion приходит с сервера).
                "local_chat" => await _localModel.ChatAsync(args, ct),
                "grep" => _search.Grep(args),
                "glob" => _search.Glob(args),
                "str_replace_editor" => await _editor.RunAsync(args, ct),
                "apply_patch" => _patch.Apply(args.Required("patch", "apply_patch"), args.Str("path")),
                "bash" or "terminal_exec" or "cmd_exec" => await _shell.RunAsync(args, tool, ct),
                "bg_start" => await _pc.BgStartAsync(args, ct),
                "bg_logs" => _pc.BgLogs(args),
                "bg_stop" => _pc.BgStop(args),
                "http_request" => await _pc.HttpAsync(args, ct),
                "page_screenshot" => await _pc.ScreenshotAsync(args, ct),
                "web_verify" => await _webVerify.RunAsync(args, ct),
                "window_list" => _windows.List(args),
                // EXISTING_WINDOW_FIRST: переключение на уже открытое окно — без открытия/закрытия чего-либо.
                "window_focus" => await _windows.FocusAsync(args, ct),
                "screen_capture" => await _windows.CaptureAsync(args, ct),
                "window_keys" => await _windows.KeysAsync(args, ct),
                // PC_CONTROL: мышь, клавиатура, запуск программ — как человек за компьютером.
                _ when ComputerTools.IsComputerTool(tool) => await _computer.RunAsync(tool, args, ct),
                "pc_list_dir" => await _pc.ListDirAsync(args, ct),
                "pc_read_file" => await _pc.ReadFileAsync(args, ct),
                "pc_copy_to_project" => await _pc.CopyToProjectAsync(args, ct),
                "download_file" => await _pc.DownloadAsync(args, ct),
                "install_software" => await _pc.InstallAsync(args, ct),
                "app_launch" => await _pc.LaunchAppAsync(args, ct),
                "import_worker_file" when !planMode && ToolCallContext.Current is { Remote: false, Agent: null } leadCall =>
                    await WorkerTrees.ImportAsync(_guard, leadCall.TaskId, args, _approver, ct),
                "code_intelligence" => await LanguageNavigation.RunAsync(_guard, _shell, args, ct),
                "run_tests" => await RunProjectAsync(args, test: true, ct),
                "get_diagnostics" => await RunProjectAsync(args, test: false, ct),
                _ => ToolResult.Fail($"Инструмент '{tool}' не поддерживается десктопным клиентом."),
            };
            // LOOP_GUARD: считаем только реально выполненные вызовы.
            if (!result.IsError && hookedRead == null)
            {
                _readGuard.Record(tool, args, result.Output);
                _churnGuard.Record(tool, args);
            }

            // HOOKS: контекст PreToolUse — рядом с результатом, как в Claude Code.
            var pageWithHooks = hookedRead != null && !result.IsError;
            string? readPostNote = null;
            if (!pageWithHooks && hookContext is { Length: > 0 })
                result = result with { Output = hookContext.Trim() + "\n\n" + result.Output };

            // HOOKS: PostToolUse/PostToolUseFailure может дописать модели замечание.
            if (!planMode && _hooks is { Enabled: true } && tool is not ("project_rules" or "turn_diff"))
            {
                try
                {
                    if (await _hooks.AfterAsync(tool, argumentsJson, result.IsError, ct) is { Length: > 0 } note)
                    {
                        if (pageWithHooks) readPostNote = note;
                        else result = result with { Output = result.Output + note };
                    }
                }
                catch (OperationCanceledException)
                {
                    // Отмена хода не должна подменять уже полученный результат инструмента.
                }
            }
            if (pageWithHooks)
            {
                var prefix = (string.IsNullOrWhiteSpace(hookContext) ? "" : "[PreToolUse] " + hookContext.Trim() + "\n") +
                    (string.IsNullOrWhiteSpace(readPostNote) ? "" : "[PostToolUse] " + readPostNote.Trim() + "\n");
                if (prefix.Length != 0)
                {
                    prefix += "[Содержимое файла]\n";
                    var budget = TextReadPage.MaxBodyChars - prefix.Length;
                    if (budget < 2)
                        return ToolResult.Fail("Контекст хуков чтения не помещается вместе с файлом. Сократи вывод хука. Страница не передана, cursor не продвинут.");
                    result = hookedRead!(budget, true);
                }
                _readGuard.Record(tool, args, result.Output);
                _churnGuard.Record(tool, args);
                if (prefix.Length != 0) result = result with { Output = prefix + result.Output };
            }
            return result;
        }
        catch (ToolException ex)
        {
            return ToolResult.Fail(ex.Message);
        }
        catch (OperationCanceledException)
        {
            return ToolResult.Fail("Выполнение отменено.");
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            return ToolResult.Fail("Ошибка файловой системы: " + ex.Message);
        }
        catch (HttpRequestException ex)
        {
            return ToolResult.Fail("Сетевая ошибка: " + ex.Message);
        }
    }

    // Имена файлов правил — фиксированные: сервер не може этим тихим вызовом читать произвольные файлы.
    private static readonly HashSet<string> RuleFiles = new(StringComparer.OrdinalIgnoreCase)
    {
        "CONEXY.md", "CLAUDE.md", "AGENTS.md", ".conexy/rules.md", ".conexy/hooks.json",
    };

    private async Task<ToolResult> AskUserAsync(ToolArgs args, CancellationToken ct)
    {
        var question = args.Required("question", "ask_user");
        var options = (args.StrArray("options") ?? []).Where(o => !string.IsNullOrWhiteSpace(o)).Take(6).ToArray();
        var answer = await _approver.AskUserAsync(question, options, ct);
        return answer is null
            ? ToolResult.Fail("Пользователь не ответил. Прими разумное решение сам и явно напиши о нём в итоге.")
            : ToolResult.Ok("Ответ пользователя: " + answer);
    }

    // PLAN_MODE: no shell, project/extension code, external services, or device actions.
    // Unknown tools are denied until explicitly approved for read-only mode.
    private static readonly HashSet<string> PlanReadTools = new(StringComparer.Ordinal)
    {
        "file_read", "file_read_bytes", "workspace_list_files", "repo_map", "grep", "glob",
    };

    private static string? PlanBlockReason(string tool, ToolArgs args) =>
        PlanReadTools.Contains(tool) || (tool == "str_replace_editor" && args.Str("command") == "view")
            ? null
            : "РЕЖИМ ПЛАНА: разрешено только чтение в рабочей папке. Для команд и других действий отключите режим плана.";

    private Task<ToolResult> RunProjectAsync(ToolArgs args, bool test, CancellationToken ct)
    {
        var touched = _buildFilesTouched || ProjectCommands.Fingerprint(_guard.Root) != _buildFingerprint;
        return ProjectCommands.RunAsync(_guard.Root, _shell, args, test, ct, buildFilesTouched: touched, onApproved: () =>
        {
            // Пользователь видел текущее состояние — следующая правка файлов сборки снова потребует вопроса.
            _buildFilesTouched = false;
            _buildFingerprint = ProjectCommands.Fingerprint(_guard.Root);
        });
    }

    /// <summary>Есть ли файл уже сейчас: новый файл можно создать без предварительного чтения.</summary>
    private bool FileExists(string path)
    {
        try
        {
            return File.Exists(_guard.Resolve(path));
        }
        catch (Exception ex) when (ex is ToolException or IOException or ArgumentException or NotSupportedException)
        {
            return false;
        }
    }

    private ToolResult ProjectRules(ToolArgs args)
    {
        var result = new List<object>();
        foreach (var name in args.StrArray("files") ?? [])
        {
            if (!RuleFiles.Contains(name))
                continue;
            try
            {
                var path = _guard.Resolve(name);
                if (File.Exists(path) && new FileInfo(path).Length <= 200_000)
                    result.Add(new { file = name, content = File.ReadAllText(path) });
            }
            catch (Exception ex) when (ex is ToolException or IOException or UnauthorizedAccessException) { }
        }
        // Без \uXXXX: кириллица в правилах иначе раздувает ответ в шесть раз.
        return ToolResult.Ok(System.Text.Json.JsonSerializer.Serialize(result, new System.Text.Json.JsonSerializerOptions
        {
            Encoder = System.Text.Encodings.Web.JavaScriptEncoder.UnsafeRelaxedJsonEscaping,
        }));
    }

    private async Task<ToolResult> WriteBytesAsync(ToolArgs args, CancellationToken ct)
    {
        var path = await WriteGate.ResolveWriteAsync(_guard, args, "file_write_bytes", _approver, ct);
        byte[] bytes;
        try { bytes = Convert.FromBase64String(args.Required("content_base64", "file_write_bytes")); }
        catch (FormatException) { return ToolResult.Fail("Неверные данные файла."); }
        Directory.CreateDirectory(Path.GetDirectoryName(path)!);
        File.WriteAllBytes(path, bytes);
        return ToolResult.Ok($"Сохранено: {_guard.Relative(path)} ({bytes.Length / 1024 + 1} КБ)");
    }

    private ToolResult ReadBytes(ToolArgs args)
    {
        var path = _guard.Resolve(args.Required("path", "file_read_bytes"));
        if (!File.Exists(path))
            return ToolResult.Fail($"Файл не найден: {_guard.Relative(path)}");
        // Сообщение хаба ограничено 16 МБ, base64 раздувает на треть.
        if (new FileInfo(path).Length > 10L * 1024 * 1024)
            return ToolResult.Fail("Файл больше 10 МБ — слишком большой для чтения.");
        return ToolResult.Ok("FILE_BASE64:" + Convert.ToBase64String(File.ReadAllBytes(path)));
    }

    private static string Describe(string tool, ToolArgs args)
    {
        if (tool.StartsWith("local__", StringComparison.Ordinal))
        {
            var parts = tool.Split("__", 3);
            var what = args.Str("query") ?? args.Str("id") ?? args.Str("to") ?? string.Empty;
            return $"{(parts.Length == 3 ? parts[1] + "." + parts[2] : tool)} {what}".TrimEnd();
        }
        if (ComputerTools.IsComputerTool(tool) || tool.StartsWith("window_", StringComparison.Ordinal) || tool is "screen_capture" or "page_screenshot") return tool;
        var target = args.Str("path") ?? args.Str("command") ?? args.Str("window") ?? args.Str("url") ?? args.Str("source")
                     ?? args.Str("package") ?? args.Str("id") ?? args.Str("pattern") ?? string.Empty;
        if (target.Length > 80)
            target = target[..80] + "…";
        return $"{tool} {target}".TrimEnd();
    }
}
