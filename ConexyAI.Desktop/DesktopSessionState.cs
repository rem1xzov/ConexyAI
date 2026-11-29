using ConexyAI.Desktop.Tools;

namespace ConexyAI.Desktop;

// DESKTOP_SESSION_STATE: добавлено 2026-11-29 — состояние одного сеанса вместо статических полей
// Ui/Attachments/CursorFeed/AgentSession. Раньше демон и интерактивный сеанс (и параллельные тесты)
// в одном процессе делили режимы агента/плана/оркестра, вложения композера и ленту курсоров: один
// сеанс менял подсказку и рендер другого, а вложения «улетали» чужому агенту. Теперь каждый
// AgentSession владеет своим объектом, а статические помощники читают его через DesktopSessionScope.
/// <summary>
/// Явное состояние одного серверного сеанса: режимы подсказки ввода (агент/план/оркестр), вложения
/// композера, лента курсоров агентов, тариф/проект для строки состояния и приписка к следующему
/// сообщению. Никаких общих на процесс полей у этих данных больше нет.
/// </summary>
public sealed class DesktopSessionState
{
    /// <summary>Режим плана в подсказке под вводом (сами правки блокирует ToolRunner.PlanMode).</summary>
    public bool PlanMode { get; set; }

    /// <summary>Включён ли оркестр агентов в этом чате (подсказка «* команда»).</summary>
    public bool TeamMode { get; set; }

    /// <summary>Агент чата для подсказки: coder или cowork.</summary>
    public string AgentMode { get; set; } = "coder";

    /// <summary>Вложения, которые уйдут вместе со следующим сообщением этого сеанса.</summary>
    public List<PendingAttachment> Pending { get; } = [];

    // PASTE_DEDUP: счётчик имён картинок и запомненные хеши живут в состоянии сеанса — у каждого
    // композера свои, иначе дубликат, вставленный в другом сеансе, отбрасывался бы здесь.
    public int ClipCounter { get; set; }
    public List<(string Hash, DateTime At)> RecentClipImages { get; } = [];

    /// <summary>Номер изменения буфера обмена: своё «уже видели» у каждого сеанса.</summary>
    public uint ClipboardSequence { get; set; }

    /// <summary>Тариф и расход токенов для строки состояния под вводом.</summary>
    public UsageInfo? Usage { get; set; }

    /// <summary>Имя текущего проекта для подвала панели оркестра.</summary>
    public string Project { get; set; } = string.Empty;

    /// <summary>Служебная приписка к следующему сообщению (/rewind, /compact). Переживает смену чата в сеансе.</summary>
    public string? PendingNote { get; set; }

    /// <summary>Буфер оформления ответа: у каждого сеанса свой, стримы двух сеансов не перемешиваются.</summary>
    public MarkdownWriter Md { get; } = new();

    /// <summary>Последние действия агентов на экране (AGENT_CURSOR): id агента → последняя точка.</summary>
    public Dictionary<string, AgentCursorEntry> CursorEntries { get; } = new(StringComparer.Ordinal);

    /// <summary>Панель оркестра агентов этого сеанса (карточки ведущего и субагентов).</summary>
    internal Ui.TeamState? Team { get; set; }

    /// <summary>Подпись текущего спиннера («Думаю», «Команда работает», «Выполняю»).</summary>
    internal string Label { get; set; } = "Думаю";

    /// <summary>Когда начался выполняемый сейчас инструмент ведущего (null — ничего не выполняется).</summary>
    internal DateTime? ToolSince { get; set; }

    /// <summary>Замок словаря курсоров: событие агента и легенда инструмента могут идти параллельно.</summary>
    internal object CursorSync { get; } = new();

    // ORCHESTRA: какой субагент выполняет инструмент, — это свойство ПОТОКА, а не сеанса: вызовы
    // субагентов идут параллельно, и без AsyncLocal карточки на панели перепутались бы. Ключ при этом
    // принадлежит состоянию сеанса, поэтому два сеанса не видят значения друг друга.
    private readonly AsyncLocal<(string Id, string Role)?> _currentAgent = new();

    /// <summary>Субагент, чей инструмент сейчас выполняется в этом async-потоке (null — ведущий/никто).</summary>
    public (string Id, string Role)? CurrentAgent
    {
        get => _currentAgent.Value;
        set => _currentAgent.Value = value;
    }

    /// <summary>Закрытие/отмена сеанса: вложения, курсоры и буферы не должны пережить его.</summary>
    public void Clear()
    {
        Pending.Clear();
        RecentClipImages.Clear();
        lock (CursorSync)
            CursorEntries.Clear();
        Md.Begin();
        CurrentAgent = null;
        Team = null;
        Label = "Думаю";
        ToolSince = null;
        PendingNote = null;
        Usage = null;
        Project = string.Empty;
        TeamMode = false;
        AgentMode = "coder";
        PlanMode = false;
        ClipCounter = 0;
        ClipboardSequence = 0;
    }
}

/// <summary>
/// Ambient-скоуп состояния сеанса. Агентский сеанс входит в него при подключении и на каждом ходе,
/// а обработчики событий сервера — на время обработки события; статические помощники
/// <see cref="Ui"/>/<see cref="Attachments"/>/<see cref="CursorFeed"/> читают текущий сеанс.
/// Вне сеанса (selftest, cliptest, старые тесты) работает состояние консоли по умолчанию — ровно
/// так же, как вели себя прежние статические поля.
/// </summary>
public static class DesktopSessionScope
{
    private static readonly AsyncLocal<DesktopSessionState?> Ambient = new();

    /// <summary>Состояние консоли по умолчанию для кода вне сеанса.</summary>
    private static readonly DesktopSessionState ConsoleState = new();

    /// <summary>Текущее состояние: сеанса из скоупа или консольное, если скоупа нет.</summary>
    public static DesktopSessionState Current => Ambient.Value ?? ConsoleState;

    /// <summary>Консольное состояние по умолчанию — нужно только для переноса стартовых вложений.</summary>
    internal static DesktopSessionState DefaultState => ConsoleState;

    /// <summary>Активен ли явный скоуп сеанса (false — работаем с консольным состоянием по умолчанию).</summary>
    public static bool InSessionScope => Ambient.Value is not null;

    /// <summary>Входит в состояние сеанса до освобождения возвращённого объекта. Вложенные скоупы восстанавливают внешний.</summary>
    public static IDisposable Enter(DesktopSessionState state)
    {
        ArgumentNullException.ThrowIfNull(state);
        var previous = Ambient.Value;
        Ambient.Value = state;
        return new Restore(previous);
    }

    private sealed class Restore(DesktopSessionState? previous) : IDisposable
    {
        private bool _done;

        public void Dispose()
        {
            if (_done)
                return;
            _done = true;
            Ambient.Value = previous;
        }
    }
}
