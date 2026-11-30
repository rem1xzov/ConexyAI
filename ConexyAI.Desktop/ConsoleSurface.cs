using System.Text;

namespace ConexyAI.Desktop;

// CONSOLE_OWNERSHIP: добавлено 2026-11-30 — у консольного TUI ровно один владелец в процессе: либо
// интерактивный ход/подсказка ввода, либо визуальный десктоп (веб-окно, задачи с сайта). Раньше каждая
// точка вывода решала сама, печатать ли строку, поэтому задачи с сайта («◦ с сайта выполняется задача…»,
// сырой JSON turn_diff, панель команды) дописывались в скрытую консоль и оставались там мусором к моменту
// возврата в терминал. Теперь весь вывод Ui идёт через IConsoleSurface, а владелец и происхождение строки
// решают, увидит ли её терминал.
//
// Правила:
//  • OutputOrigin.Remote (задача с сайта) в консоль не попадает НИКОГДА: её рисует веб-окно. Это не
//    «буферизация на потом» — строка отбрасывается сразу, при возврате в консоль её не перерисовывают.
//  • OutputOrigin.Console (локальный ход, команды, подсказка) виден, только когда терминалом владеет
//    интерактивная консоль. Пока открыто визуальное окно, локальный вывод тоже не засоряет скрытый буфер:
//    при возврате в консоль просится чистая строка ввода.
//  • OutputOrigin.Notice — осознанное сообщение о переключении режима (/visual, /console): оно пишется
//    даже в скрытую консоль, потому что пользователь ждёт ответа на свою команду, а не «поток» задачи.
//  • ConsoleOwner.None (демон/headless) сохраняет прежнее поведение: у них нет TUI-владельца, и вывод
//    идёт как раньше.

/// <summary>Кто сейчас владеет консольным TUI в этом процессе.</summary>
public enum ConsoleOwner
{
    /// <summary>Нет TUI: фоновый демон или headless-прогон. Вывод идёт как до появления владельца.</summary>
    None,

    /// <summary>Интерактивный клиент: подсказка ввода и локальный ход владеют терминалом.</summary>
    InteractiveConsole,

    /// <summary>Открыто визуальное окно (веб-версия): оно единственный интерфейс, консоль скрыта.</summary>
    VisualDesktop,
}

/// <summary>Откуда пришла строка консольного TUI.</summary>
public enum OutputOrigin
{
    /// <summary>Локальный ход, команда пользователя, подсказка ввода, старт клиента.</summary>
    Console,

    /// <summary>Задача с сайта/из веба, выполняемая на этом ПК. Рисуется только в веб-интерфейсе.</summary>
    Remote,

    /// <summary>Сообщение о переключении режима (/visual, /console) — его ждёт пользователь.</summary>
    Notice,
}

/// <summary>
/// Консольная поверхность: единственная точка, через которую TUI пишет в терминал. Реализация по
/// умолчанию — <see cref="ConsoleSurface"/>; тесты подменяют её (или её приёмник вывода) через
/// <see cref="ConsoleOutput"/>.
/// </summary>
public interface IConsoleSurface
{
    /// <summary>Текущий владелец консольного TUI.</summary>
    ConsoleOwner Owner { get; }

    /// <summary>Виден ли терминал пользователю (не скрыт визуальным окном).</summary>
    bool IsConsoleVisible { get; }

    /// <summary>На экране рамка ввода: фоновый вывод должен молчать, чтобы не затирать ввод.</summary>
    bool IsPromptActive { get; }

    /// <summary>Терминалом владеет интерактивная консоль (подсказка/локальный ход).</summary>
    bool IsConsoleOwner { get; }

    /// <summary>Консоль — активный интерфейс: ею владеет интерактивный ход и она не скрыта визуальным окном.</summary>
    bool IsActive => IsConsoleOwner && IsConsoleVisible;

    /// <summary>Можно ли рисовать TUI-элементы (спиннер, панель оркестра).</summary>
    bool CanRenderUi { get; }

    /// <summary>Переключает владельца TUI (визуальное окно открылось/закрылось, консоль скрыта/возвращена).</summary>
    void SetOwner(ConsoleOwner owner, bool consoleVisible);

    /// <summary>Пишет строку/фрагмент, если владелец и происхождение это разрешают. false — строка отброшена.</summary>
    bool TryWrite(string text, OutputOrigin origin = OutputOrigin.Console);

    /// <summary>Пишет строку с переводом строки, если владелец и происхождение это разрешают.</summary>
    bool TryWriteLine(string text, OutputOrigin origin = OutputOrigin.Console);

    /// <summary>Пишет строку в stderr, если владелец и происхождение это разрешают.</summary>
    bool TryWriteErrorLine(string text, OutputOrigin origin = OutputOrigin.Console);

    /// <summary>Отмечает, что рамка ввода на экране; <paramref name="repaint"/> перерисовывает её после возврата из окна.</summary>
    void SetPrompt(bool active, Action? repaint = null);

    /// <summary>Перерисовывает рамку ввода, если она сейчас на экране (вызывается при возврате консоли).</summary>
    void RedrawPrompt();
}

/// <summary>
/// Боевая реализация: пишет в <see cref="Console"/> и применяет политику владельца. Приёмники вывода
/// можно подменить в тестах, чтобы проверить политику без настоящего терминала.
/// </summary>
public sealed class ConsoleSurface : IConsoleSurface
{
    private readonly Action<string> _write;
    private readonly Action<string> _writeLine;
    private readonly Action<string> _writeError;
    private readonly object _gate = new();

    private ConsoleOwner _owner = ConsoleOwner.InteractiveConsole;
    private bool _consoleVisible = true;
    private bool _promptActive;
    private Action? _repaint;

    public ConsoleSurface(
        Action<string>? write = null,
        Action<string>? writeLine = null,
        Action<string>? writeError = null)
    {
        // По умолчанию — проверенный владельцем прямой вывод в терминал: GateWriter под Console.Out в этот
        // момент уже может быть установлен (ChatAsync), и поверхность не должна проходить через него второй
        // раз (иначе Notice/подсказка потерялись бы: владелец сменился, а origin уже проверен здесь).
        _write = write ?? ConsoleOutput.TerminalWrite;
        _writeLine = writeLine ?? ConsoleOutput.TerminalWriteLine;
        _writeError = writeError ?? ConsoleOutput.TerminalWriteError;
    }

    public ConsoleOwner Owner
    {
        get { lock (_gate) return _owner; }
    }

    public bool IsConsoleVisible
    {
        get { lock (_gate) return _consoleVisible; }
    }

    public bool IsPromptActive
    {
        get { lock (_gate) return _promptActive; }
    }

    public bool IsConsoleOwner
    {
        get { lock (_gate) return _owner == ConsoleOwner.InteractiveConsole; }
    }

    public bool CanRenderUi
    {
        get { lock (_gate) return RenderAllowedLocked; }
    }

    // Пока рамка ввода на экране, фоновый вывод TUI не рисуется: иначе спиннер/панель/чужая строка затирают
    // ввод (PROMPT_GUARD). Сама рамка рисуется ДО SetPrompt(true), а перерисовка при возврате из окна идёт
    // напрямую через Console — поэтому этот запрет не мешает подсказке.
    private bool RenderAllowedLocked =>
        _owner == ConsoleOwner.None || (_owner == ConsoleOwner.InteractiveConsole && !_promptActive);

    public void SetOwner(ConsoleOwner owner, bool consoleVisible)
    {
        Action? repaint = null;
        lock (_gate)
        {
            var previous = _owner;
            _owner = owner;
            _consoleVisible = consoleVisible;
            // Вернулись из визуального окна в консоль, а рамка ввода уже ждёт нажатия: перерисовываем её
            // целиком (а не только строку) — так на экране не остаётся обрезанных строк прошлого вывода.
            if (previous == ConsoleOwner.VisualDesktop && owner == ConsoleOwner.InteractiveConsole && _promptActive)
                repaint = _repaint;
        }

        repaint?.Invoke();
    }

    public void SetPrompt(bool active, Action? repaint = null)
    {
        lock (_gate)
        {
            _promptActive = active;
            _repaint = active ? repaint : null;
        }
    }

    public void RedrawPrompt()
    {
        Action? repaint;
        lock (_gate)
        {
            if (_owner != ConsoleOwner.InteractiveConsole || !_promptActive)
                return;
            repaint = _repaint;
        }

        repaint?.Invoke();
    }

    public bool TryWrite(string text, OutputOrigin origin = OutputOrigin.Console)
    {
        if (!Allows(origin))
            return false;
        _write(text);
        return true;
    }

    public bool TryWriteLine(string text, OutputOrigin origin = OutputOrigin.Console)
    {
        if (!Allows(origin))
            return false;
        _writeLine(text);
        return true;
    }

    public bool TryWriteErrorLine(string text, OutputOrigin origin = OutputOrigin.Console)
    {
        if (!Allows(origin))
            return false;
        _writeError(text);
        return true;
    }

    private bool Allows(OutputOrigin origin)
    {
        lock (_gate)
        {
            return origin switch
            {
                // Задачи с сайта рисует веб-окно: в консольный TUI они не попадают никогда и никуда не
                // откладываются (не «покажем, когда вернётся терминал», а отбрасываем сразу).
                OutputOrigin.Remote => false,
                // Сообщение о переключении режима — прямой ответ на команду пользователя: пишем даже в
                // скрытую консоль (это не буфер и не воспроизведение позже, а обычный вывод в scrollback).
                OutputOrigin.Notice => true,
                // Локальный вывод виден, только пока терминалом владеет интерактивная консоль и рамка ввода
                // не на экране. Демону и headless владелец не нужен (None) — у них сохраняется прежнее поведение.
                _ => RenderAllowedLocked,
            };
        }
    }
}

/// <summary>
/// Единая на процесс точка доступа к консольному TUI: текущая поверхность и ambient-происхождение
/// вывода. Весь Ui пишет через неё, поэтому новым точкам вывода не нужно знать про визуальное окно.
/// </summary>
public static class ConsoleOutput
{
    private static readonly AsyncLocal<OutputOrigin?> AmbientOrigin = new();
    private static IConsoleSurface _surface = new ConsoleSurface();

    /// <summary>Текущая консольная поверхность. Тесты подменяют её своей (или приёмником вывода).</summary>
    internal static IConsoleSurface Surface
    {
        get => Volatile.Read(ref _surface);
        set => Volatile.Write(ref _surface, value ?? throw new ArgumentNullException(nameof(value)));
    }

    /// <summary>Кто сейчас владеет консольным TUI.</summary>
    public static ConsoleOwner Owner => Surface.Owner;

    /// <summary>Визуальное окно сейчас владеет интерфейсом (консоль скрыта).</summary>
    public static bool IsVisualOwner => Surface.Owner == ConsoleOwner.VisualDesktop;

    /// <summary>Можно ли рисовать спиннер/панель команды: консоль — активный интерфейс.</summary>
    public static bool CanRenderUi => Surface.CanRenderUi;

    /// <summary>Происхождение текущего вывода (по умолчанию — локальная консоль).</summary>
    public static OutputOrigin CurrentOrigin => AmbientOrigin.Value ?? OutputOrigin.Console;

    /// <summary>Помечает вывод внутри скоупа как принадлежащий задаче с сайта: консольный TUI его отбросит.</summary>
    internal static IDisposable BeginRemote() => new OriginScope(OutputOrigin.Remote);

    /// <summary>Переключает владельца TUI (см. <see cref="IConsoleSurface.SetOwner"/>).</summary>
    internal static void SetOwner(ConsoleOwner owner, bool consoleVisible = true) => Surface.SetOwner(owner, consoleVisible);

    /// <summary>Подменяет поверхность (тесты), возвращая предыдущую для восстановления.</summary>
    internal static IConsoleSurface UseSurface(IConsoleSurface surface)
    {
        var previous = Surface;
        Surface = surface;
        return previous;
    }

    private sealed class OriginScope : IDisposable
    {
        private readonly OutputOrigin? _previous;
        private bool _done;

        public OriginScope(OutputOrigin origin)
        {
            // Запоминаем происхождение вызывающего, чтобы вложенные скоупы (и возврат после Dispose)
            // не теряли внешнее значение.
            _previous = AmbientOrigin.Value;
            AmbientOrigin.Value = origin;
        }

        public void Dispose()
        {
            if (_done)
                return;
            _done = true;
            AmbientOrigin.Value = _previous;
        }
    }

    // ── Перехват прямого Console.Write ─────────────────────────────────────
    // CONSOLE_OWNERSHIP: не весь вывод TUI идёт через Ui — есть прямые Console.Write (журнал демона,
    // меню подтверждений, команды, обновление). Чтобы они тоже уважали владельца, интерактивный клиент
    // ставит на Console.Out/Error тонкий GatedWriter, который пропускает строку только когда консоль —
    // активный интерфейс. Вывод самой консольной поверхности и подсказки ввода пишется в обход гейта
    // (он уже проверен политикой владельца) — поэтому нет ни двойных проверок, ни потери Notice.

    private static readonly object GateSync = new();
    private static volatile TextWriter? _terminalOut;
    private static volatile TextWriter? _terminalError;
    private static bool _consoleGateInstalled;

    // Прямые Console.Write, помеченные как отрисовка самого владельца (рамка ввода, её перерисовка при
    // возврате из окна), должны проходить гейт, даже когда рамка на экране. Счётчик потоковый: отрисовка
    // синхронна, и вложенные скоупы не мешают друг другу.
    [ThreadStatic] private static int _terminalBypassDepth;

    /// <summary>
    /// Ставит гейт на прямой Console.Write/Error. Вызывается только интерактивным клиентом (ChatAsync):
    /// для демона, headless и CLI вывод обязан остаться прежним.
    /// </summary>
    internal static void InstallConsoleGate()
    {
        lock (GateSync)
        {
            if (_consoleGateInstalled)
                return;
            _terminalOut = Console.Out;
            _terminalError = Console.Error;
            Console.SetOut(new GatedWriter(_terminalOut));
            Console.SetError(new GatedWriter(_terminalError));
            _consoleGateInstalled = true;
        }
    }

    /// <summary>Пропускает ли гейт прямой Console.Write в текущий момент (владелец консоли/рамка ввода).</summary>
    internal static bool DirectConsoleWriteAllowed
    {
        get
        {
            if (_terminalBypassDepth > 0)
                return true;
            var surface = Surface;
            return surface.Owner == ConsoleOwner.None
                   || (surface.Owner == ConsoleOwner.InteractiveConsole && !surface.IsPromptActive);
        }
    }

    /// <summary>
    /// Помечает прямые Console.Write внутри скоупа как отрисовку самого владельца (рамка ввода при возврате
    /// из окна): они не должны отбрасываться гейтом «пока рамка на экране фоновый вывод молчит».
    /// </summary>
    internal static IDisposable BeginTerminalWrite()
    {
        _terminalBypassDepth++;
        return new TerminalWriteScope();
    }

    /// <summary>Вывод, уже проверенный политикой владельца: пишется в терминал в обход гейта.</summary>
    public static void TerminalWrite(string text) => CurrentTerminalOut().Write(text);

    /// <summary>Строка, уже проверенная политикой владельца: пишется в терминал в обход гейта.</summary>
    public static void TerminalWriteLine(string text) => CurrentTerminalOut().WriteLine(text);

    /// <summary>Ошибка, уже проверенная политикой владельца: пишется в stderr в обход гейта.</summary>
    public static void TerminalWriteError(string text) => CurrentTerminalError().WriteLine(text);

    private static TextWriter CurrentTerminalOut() => _terminalOut ?? Console.Out;
    private static TextWriter CurrentTerminalError() => _terminalError ?? Console.Error;

    private sealed class TerminalWriteScope : IDisposable
    {
        private bool _done;

        public void Dispose()
        {
            if (_done)
                return;
            _done = true;
            _terminalBypassDepth--;
        }
    }

    /// <summary>TextWriter поверх настоящего вывода: отбрасывает прямые записи, пока их не ждёт интерфейс.</summary>
    private sealed class GatedWriter(TextWriter target) : TextWriter
    {
        public override Encoding Encoding => target.Encoding;

        private static bool Allow => DirectConsoleWriteAllowed;

        public override void Write(char value)
        {
            if (Allow)
                target.Write(value);
        }

        public override void Write(string? value)
        {
            if (value is not null && Allow)
                target.Write(value);
        }

        public override void WriteLine(string? value)
        {
            if (Allow)
                target.WriteLine(value);
        }

        public override void WriteLine()
        {
            if (Allow)
                target.WriteLine();
        }

        public override void Flush() => target.Flush();
    }
}

/// <summary>
/// Чистые правила маршрутизации вывода задач: их проверяют тесты и использует AgentSession, чтобы
/// отличить вызовы открытого локального хода от задач с сайта.
/// </summary>
public static class ConsoleOwnership
{
    /// <summary>
    /// Вызов инструмента принадлежит задаче с сайта, если это не вызов открытого локального хода
    /// (у локального хода есть свой taskId, и события приходят только пока он идёт). Сервер помечает
    /// веб-вызовы событием ToolRemote, но служебные вызовы (turn_diff) приходят без него — раньше
    /// из-за этого их JSON печатался в консоль как результат локального инструмента.
    /// </summary>
    public static bool IsWebTaskCall(bool markedRemote, bool daemon, bool inLocalTurn, Guid? localTaskId, Guid taskId) =>
        markedRemote || daemon || !(inLocalTurn && localTaskId == taskId);
}
