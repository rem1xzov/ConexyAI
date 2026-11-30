using System.Runtime.CompilerServices;
using ConexyAI.Desktop;
using ConexyAI.Desktop.Tools;

// CONSOLE_OWNERSHIP: регрессия на прод-баг — пользователь работал в визуальном окне, а в скрытую консоль
// продолжали дописываться строки задач с сайта («◦ с сайта выполняется задача…», сырой JSON turn_diff,
// панель/спиннер), и после возврата в терминал оставался мусор вместо чистой строки ввода. Теперь у TUI
// один владелец (интерактивная консоль либо визуальное окно), а весь вывод идёт через IConsoleSurface.
// Тесты подменяют только приёмник вывода реальной ConsoleSurface — политика проверяется настоящая.
internal static class ConsoleOwnershipTests
{
    [ModuleInitializer]
    internal static void Register()
    {
        TestRegistry.Add("console ownership: remote task output never reaches the console TUI", RemoteOutputIsDroppedAsync);
        TestRegistry.Add("console ownership: a local console turn still writes while the console owns the UI",
            LocalTurnStillWritesAsync);
        TestRegistry.Add("console ownership: the visual window still gets the /visual switch notice", SwitchNoticeStaysAsync);
        TestRegistry.Add("console ownership: raw turn_diff JSON is rendered as a human line, never as JSON",
            RawTurnDiffIsHumanizedAsync);
        TestRegistry.Add("console ownership: returning from the visual window redraws the prompt and replays nothing",
            ReturnRedrawsPromptAsync);
        TestRegistry.Add("console ownership: daemon/headless keeps the old console behavior", DaemonLegacyAsync);
        TestRegistry.Add("console ownership: direct Console.Write obeys the same owner rules", DirectConsoleGateAsync);
        TestRegistry.Add("console ownership: a web task call is distinguished from the open local turn",
            WebTaskCallRuleAsync);
    }

    private static void Assert(bool condition, string message) => TestRegistry.Assert(condition, message);

    /// <summary>Подменяет поверхность и возвращает (surface, lines, errors) для проверки политики.</summary>
    private static SurfaceHarness UseSurface()
    {
        var lines = new List<string>();
        var errors = new List<string>();
        var surface = new ConsoleSurface(
            write: text => lines.Add(text),
            writeLine: text => lines.Add(text),
            writeError: text => errors.Add(text));
        var previous = ConsoleOutput.UseSurface(surface);
        return new SurfaceHarness(previous, surface, lines, errors);
    }

    private sealed record SurfaceHarness(
        IConsoleSurface Previous, ConsoleSurface Surface, List<string> Lines, List<string> Errors) : IDisposable
    {
        public void Dispose() => ConsoleOutput.UseSurface(Previous);
    }

    private static void AssertNoJson(IReadOnlyList<string> lines)
    {
        foreach (var line in lines)
        {
            Assert(!line.Contains("\"files\"", StringComparison.Ordinal), "no raw turn_diff payload reaches the console");
            Assert(!line.Contains("\"path\"", StringComparison.Ordinal), "no raw file entries reach the console");
            Assert(!line.Contains("truncated", StringComparison.Ordinal), "no raw JSON flags reach the console");
        }
    }

    /// <summary>
    /// Визуальное окно владеет интерфейсом: ни анонс задачи с сайта, ни результат инструмента, ни статус,
    /// ни состав команды, ни локальный «фоновый» вывод в консоль не попадают. Ничего и не буферизуется.
    /// </summary>
    private static Task RemoteOutputIsDroppedAsync()
    {
        using var harness = UseSurface();
        var surface = harness.Surface;
        surface.SetOwner(ConsoleOwner.VisualDesktop, consoleVisible: false);
        surface.SetPrompt(false);

        using (ConsoleOutput.BeginRemote())
        {
            Ui.Info("  ◦ с сайта выполняется задача 9ea22a62 на этом ПК (C:\\work)");
            Ui.ToolCall("file_write resume.docx");
            Ui.ShowToolResult(ToolResult.Ok("""{"files":[{"path":"resume.docx","status":"added","diff":"Бинарный файл"}],"truncated":false}"""),
                "turn_diff");
            Ui.Error("не удалось отправить результат");
        }

        // Даже «локальные» точки вывода не должны засорять скрытую консоль, пока интерфейс у окна.
        Ui.Info("  локальная строка");
        Ui.AgentStatus("worker-1", "backend", "running", "npm run build");
        Ui.TeamRoster([("worker-1", "backend", "API", "src/api")]);
        Ui.Busy("Команда работает");
        Ui.Idle();

        // Консоль может быть скрыта и без визуального окна (свёрнута/перекрыта) — задачи с сайта всё равно
        // не должны в неё попадать: их рисует веб-интерфейс.
        surface.SetOwner(ConsoleOwner.InteractiveConsole, consoleVisible: false);
        using (ConsoleOutput.BeginRemote())
            Ui.Info("  ◦ с сайта выполняется задача 9ea22a62 …");

        Assert(harness.Lines.Count == 0, $"the hidden console received {harness.Lines.Count} line(s)");
        Assert(harness.Errors.Count == 0, $"the hidden console received {harness.Errors.Count} error line(s)");
        return Task.CompletedTask;
    }

    /// <summary>Пока консоль — активный интерфейс, локальный ход печатает как раньше.</summary>
    private static Task LocalTurnStillWritesAsync()
    {
        using var harness = UseSurface();
        var surface = harness.Surface;
        surface.SetOwner(ConsoleOwner.InteractiveConsole, consoleVisible: true);
        surface.SetPrompt(false);

        Ui.Info("  локальный ход");
        Ui.HistoryLine("assistant", "ответ агента");
        Ui.ShowToolResult(ToolResult.Ok("ok"), "bash");

        Assert(harness.Lines.Any(line => line.Contains("локальный ход", StringComparison.Ordinal)),
            "a local info line is printed while the console owns the UI");
        Assert(harness.Lines.Any(line => line.Contains("ответ агента", StringComparison.Ordinal)),
            "a local history line is printed while the console owns the UI");
        Assert(harness.Lines.Any(line => line.Contains("ok", StringComparison.Ordinal)),
            "a local tool result is printed while the console owns the UI");

        // Пока на экране рамка ввода, фоновый вывод её не затирает (PROMPT_GUARD через владельца).
        var before = harness.Lines.Count;
        surface.SetPrompt(true);
        Ui.Info("  фоновая строка во время ввода");
        Assert(harness.Lines.Count == before, "background output does not overwrite the active input prompt");
        surface.SetPrompt(false);
        return Task.CompletedTask;
    }

    /// <summary>
    /// Пользователь ждёт ответа на /visual: сообщение о переключении пишется даже после того, как окно
    /// спрятало консоль (Notice), иначе команда выглядит как «ничего не произошло».
    /// </summary>
    private static Task SwitchNoticeStaysAsync()
    {
        using var harness = UseSurface();
        var surface = harness.Surface;
        surface.SetOwner(ConsoleOwner.VisualDesktop, consoleVisible: false);

        Ui.Notice("  Открыл визуальный десктоп: это веб-версия в отдельном окне.");
        Assert(harness.Lines.Count == 1 && harness.Lines[0].Contains("визуальный десктоп", StringComparison.Ordinal),
            "the /visual switch message is still printed for the user");
        return Task.CompletedTask;
    }

    /// <summary>
    /// Сырой JSON служебного turn_diff раньше печатался в консоль тремя строками (в том числе как «результат
    /// локального инструмента»). Теперь это компактная человеческая строка без JSON.
    /// </summary>
    private static Task RawTurnDiffIsHumanizedAsync()
    {
        const string payload =
            """{"files":[{"path":"resume_Kravtsov_CSharp.docx","status":"added","diff":"Бинарный файл"}],"truncated":false}""";
        Assert(Ui.TryHumanizeTurnDiff(payload, out var summary), "the turn_diff contract is recognized");
        Assert(summary.Contains("изменений: 1", StringComparison.Ordinal), "the summary counts the changed files");
        Assert(summary.Contains("resume_Kravtsov_CSharp.docx", StringComparison.Ordinal), "the summary names the file");
        Assert(!summary.Contains("\"files\"", StringComparison.Ordinal), "the summary does not contain raw JSON");
        Assert(!Ui.TryHumanizeTurnDiff("""{"foo":1}""", out _), "other JSON is not mistaken for a turn_diff payload");

        using var harness = UseSurface();
        var surface = harness.Surface;
        surface.SetOwner(ConsoleOwner.InteractiveConsole, consoleVisible: true);
        Ui.ShowToolResult(ToolResult.Ok(payload), "turn_diff");

        Assert(harness.Lines.Count > 0, "a compact change summary is printed for a local turn");
        Assert(harness.Lines.Any(line => line.Contains("изменений: 1", StringComparison.Ordinal)),
            "the console shows a human summary");
        AssertNoJson(harness.Lines);
        return Task.CompletedTask;
    }

    /// <summary>
    /// Возврат из визуального окна: рамка ввода перерисовывается, а отброшенный ранее вывод не «всплывает»
    /// (никакой буферизации нет).
    /// </summary>
    private static Task ReturnRedrawsPromptAsync()
    {
        using var harness = UseSurface();
        var surface = harness.Surface;
        var redraws = 0;

        ConsoleOutput.SetOwner(ConsoleOwner.InteractiveConsole, consoleVisible: true);
        Assert(ConsoleOutput.Owner == ConsoleOwner.InteractiveConsole, "the single surface reports the owner it was given");
        surface.SetPrompt(true, () => redraws++);
        ConsoleOutput.SetOwner(ConsoleOwner.VisualDesktop, consoleVisible: false);

        using (ConsoleOutput.BeginRemote())
            Ui.Info("  ◦ с сайта выполняется задача 9ea22a62 …");
        Ui.Info("  локальный вывод, пока окно открыто");

        ConsoleOutput.SetOwner(ConsoleOwner.InteractiveConsole, consoleVisible: true);
        Assert(redraws == 1, $"returning to the console redraws the prompt exactly once (was {redraws})");
        Assert(harness.Lines.Count == 0, "no earlier output is replayed into the restored console");

        // Без активной рамки ввода перерисовывать нечего (следующая подсказка нарисуется сама).
        surface.SetPrompt(false);
        ConsoleOutput.SetOwner(ConsoleOwner.VisualDesktop, consoleVisible: false);
        ConsoleOutput.SetOwner(ConsoleOwner.InteractiveConsole, consoleVisible: true);
        Assert(redraws == 1, "no prompt is repainted when no prompt is on screen");
        return Task.CompletedTask;
    }

    /// <summary>
    /// Демон/headless: у них нет TUI-владельца, вывод идёт как раньше; при этом задачи с сайта всё равно не
    /// попадают в консоль (их рисует веб-окно).
    /// </summary>
    private static Task DaemonLegacyAsync()
    {
        using var harness = UseSurface();
        var surface = harness.Surface;
        surface.SetOwner(ConsoleOwner.None, consoleVisible: true);

        Ui.Info("  Демон обновлён до v0.9.68 и запущен заново.");
        Assert(harness.Lines.Count == 1 && harness.Lines[0].Contains("Демон обновлён", StringComparison.Ordinal),
            "daemon/headless console output keeps the legacy passthrough");

        using (ConsoleOutput.BeginRemote())
            Ui.Info("  ◦ с сайта выполняется задача");
        Assert(harness.Lines.Count == 1, "web task output is never written even without a TUI owner");
        return Task.CompletedTask;
    }

    /// <summary>
    /// Прямые Console.Write (журнал демона, меню, команды) идут через гейт Console.Out, который проверяет
    /// того же владельца: при открытом окне и во время ввода фоновый вывод отбрасывается.
    /// </summary>
    private static Task DirectConsoleGateAsync()
    {
        using var harness = UseSurface();
        var surface = harness.Surface;

        surface.SetOwner(ConsoleOwner.VisualDesktop, consoleVisible: false);
        Assert(!ConsoleOutput.DirectConsoleWriteAllowed, "while the visual window owns the UI direct writes are dropped");

        surface.SetOwner(ConsoleOwner.InteractiveConsole, consoleVisible: true);
        Assert(ConsoleOutput.DirectConsoleWriteAllowed, "an idle console prompt accepts direct writes as before");

        surface.SetPrompt(true);
        Assert(!ConsoleOutput.DirectConsoleWriteAllowed, "background direct writes are dropped while the input prompt is active");
        surface.SetPrompt(false);

        surface.SetOwner(ConsoleOwner.None, consoleVisible: true);
        Assert(ConsoleOutput.DirectConsoleWriteAllowed, "daemon/headless keep the legacy direct-write behavior");
        return Task.CompletedTask;
    }

    /// <summary>
    /// Вызов инструмента принадлежит задаче с сайта, если это не вызов открытого локального хода. Правило
    /// чинит и служебный turn_diff, который сервер присылает без пометки ToolRemote.
    /// </summary>
    private static Task WebTaskCallRuleAsync()
    {
        var local = Guid.NewGuid();
        var other = Guid.NewGuid();

        Assert(!ConsoleOwnership.IsWebTaskCall(false, false, true, local, local),
            "a tool call of the open local turn is local");
        Assert(ConsoleOwnership.IsWebTaskCall(false, false, true, local, other),
            "a call with another task id is a web task call");
        Assert(ConsoleOwnership.IsWebTaskCall(false, false, false, local, local),
            "a call after the local turn ended is a web task call");
        Assert(ConsoleOwnership.IsWebTaskCall(false, false, true, null, local),
            "a call without a local task id is a web task call");
        Assert(ConsoleOwnership.IsWebTaskCall(true, false, true, local, local),
            "the server's ToolRemote mark always makes the call a web task call");
        Assert(ConsoleOwnership.IsWebTaskCall(false, true, true, local, local),
            "daemon calls are always web task calls");
        return Task.CompletedTask;
    }
}
