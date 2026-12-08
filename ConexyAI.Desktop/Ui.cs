using System.Diagnostics;
using System.Runtime.InteropServices;
using System.Text;
using System.Text.Json;
using ConexyAI.Desktop.Tools;

namespace ConexyAI.Desktop;

/// <summary>Цвета, баннер, спиннер и оформление вызовов инструментов в консоли (ANSI).</summary>
public static partial class Ui
{
    // OPENCODE_TUI: палитра темы opencode (truecolor) вместо прежней 256-цветной гаммы.
    private const string Orange = OcPrimary;
    private const string Dim = OcMuted;
    private const string Green = OcSuccess;
    private const string Red = OcError;
    private const string Yellow = OcWarning;
    private const string Cyan = OcInfo;
    private const string PromptBg = OcPanelBg;

    private static readonly object Gate = new();
    private static CancellationTokenSource? _spin;

    // Ansi — свойство самого терминала (и определяется один раз в Init), а не сеанса: все сеансы
    // процесса пишут в одну консоль, поэтому это намеренно оставлено статическим.

    public static bool Ansi { get; private set; }

    // Состояние сеанса приходит из ambient-скоупа. У каждого AgentSession свой объект, поэтому
    // демон и интерактивный сеанс в одном процессе больше не переключают режимы друг другу.

    /// <summary>Включён ли оркестр агентов в текущем сеансе (для подсказки под вводом).</summary>
    public static bool TeamMode
    {
        get => DesktopSessionScope.Current.TeamMode;
        set => DesktopSessionScope.Current.TeamMode = value;
    }

    /// <summary>Агент чата текущего сеанса (для подсказки под вводом): coder или cowork.</summary>
    public static string AgentMode
    {
        get => DesktopSessionScope.Current.AgentMode;
        set => DesktopSessionScope.Current.AgentMode = value;
    }

    /// <summary>Режим плана текущего сеанса (для подсказки под вводом).</summary>
    public static bool PlanMode
    {
        get => DesktopSessionScope.Current.PlanMode;
        set => DesktopSessionScope.Current.PlanMode = value;
    }

    public static string Version =>
        typeof(Ui).Assembly.GetName().Version is { } v ? $"{v.Major}.{v.Minor}.{v.Build}" : "0";

    /// <summary>Для самопроверки отрисовки (teamtest) при перенаправленном выводе.</summary>
    public static void ForceAnsi() => Ansi = true;

    public static void Init()
    {
        // InputEncoding намеренно не трогаем: UTF-8 на входе в conhost превращает кириллицу в нули (0x00).
        Console.OutputEncoding = Encoding.UTF8;

        if (Console.IsOutputRedirected || Environment.GetEnvironmentVariable("NO_COLOR") is { Length: > 0 })
            return;

        if (!OperatingSystem.IsWindows())
        {
            Ansi = true;
            return;
        }

        var handle = GetStdHandle(-11);
        Ansi = GetConsoleMode(handle, out var mode) && SetConsoleMode(handle, mode | 0x0004);
        EnableQuickEdit();
    }

    /// <summary>
    /// Выделение текста мышью в классической консоли Windows — это QuickEdit. Раньше мы его выключали: пока
    /// идёт выделение, conhost ставит вывод на паузу. Теперь включаем: пауза длится только до Enter/правого
    /// клика (копирование) или Esc. ENABLE_MOUSE_INPUT снимаем, чтобы колесо прокручивало окно.
    /// В Windows Terminal выделение своё и не паузит.
    /// </summary>
    private static void EnableQuickEdit()
    {
        if (Console.IsInputRedirected)
            return;
        var input = GetStdHandle(-10);
        if (!GetConsoleMode(input, out var original))
            return;
        const uint mouseInput = 0x0010, quickEdit = 0x0040, extendedFlags = 0x0080;
        var wanted = (original | extendedFlags | quickEdit) & ~mouseInput;
        if (wanted != original && SetConsoleMode(input, wanted))
            AppDomain.CurrentDomain.ProcessExit += (_, _) => SetConsoleMode(input, original);
    }

    [DllImport("kernel32.dll")]
    private static extern IntPtr GetStdHandle(int handle);

    [DllImport("kernel32.dll")]
    private static extern bool GetConsoleMode(IntPtr handle, out uint mode);

    [DllImport("kernel32.dll")]
    private static extern bool SetConsoleMode(IntPtr handle, uint mode);

    private static string C(string color, string text) => Ansi ? $"\x1b[{color}m{text}\x1b[0m" : text;

    public static string Accent(string text) => C(Orange, text);
    public static string Muted(string text) => C(Dim, text);
    public static string Bold(string text) => Ansi ? $"\x1b[1m{text}\x1b[0m" : text;

    /// <summary>Ответ агента в виде оформленного markdown (буфер текущего сеанса).</summary>
    public static MarkdownWriter Md => DesktopSessionScope.Current.Md;

    public static void FlushText() => Md.Flush();

    /// <summary>
    /// Убирает символы, которых нет в шрифте старой консоли Windows (эмодзи и символы из блока Dingbats рисуются
    /// квадратиками). В Windows Terminal всё отображается, поэтому там текст не трогаем.
    /// </summary>
    public static string Sanitize(string text)
    {
        if (!OperatingSystem.IsWindows() || Environment.GetEnvironmentVariable("WT_SESSION") is { Length: > 0 })
            return text;

        var sb = new StringBuilder(text.Length);
        for (var i = 0; i < text.Length; i++)
        {
            var c = text[i];
            if (char.IsHighSurrogate(c))
            {
                i++; // вторая половина пары: эмодзи — пропускаем целиком
                continue;
            }
            switch (c)
            {
                case '\u2713' or '\u2714': sb.Append('√'); break;
                case '\u2717' or '\u2718' or '\u274c': sb.Append('×'); break;
                case '\uFE0F' or '\u200D': break;
                case >= '\u2600' and <= '\u27BF': break;
                default: sb.Append(c); break;
            }
        }
        return sb.ToString();
    }

    public static int Width()
    {
        try { return Math.Clamp(Console.WindowWidth - 1, 30, 110); }
        catch (IOException) { return 80; }
    }

    private static string Rule() => C(Dim, new string('─', Width()));

    // Логотип — двойной шеврон, пиксель-арт 16×10; две строки пикселей = одна строка терминала («▀» с цветом фона).
    private static readonly string[] Crow =
    [
        ".......ww.......",
        ".....wwwwww.....",
        "...wwww..wwww...",
        ".wwww......wwww.",
        "................",
        ".......ww.......",
        ".....wwwwww.....",
        "...wwww..wwww...",
        ".wwww......wwww.",
        "................",
    ];

    private static bool CrowPixel(char c) => c == 'w';

    // OPENCODE_TUI: знак бренда оставляем БЕЛЫМ (по просьбе владельца), остальная лента — в теме opencode.
    private static string CrowRow(int row)
    {
        var sb = new StringBuilder();
        for (var x = 0; x < Crow[0].Length; x++)
        {
            var top = CrowPixel(Crow[row * 2][x]);
            var bottom = CrowPixel(Crow[row * 2 + 1][x]);
            if (!top && !bottom)
                sb.Append(' ');
            else if (!bottom)
                sb.Append($"\x1b[{OcText}m▀\x1b[0m");
            else if (!top)
                sb.Append($"\x1b[{OcText}m▄\x1b[0m");
            else
                sb.Append($"\x1b[{OcText}m█\x1b[0m");
        }
        return sb.ToString();
    }

    // CONSOLE_OWNERSHIP: единственная точка вывода TUI. Все методы Ui пишут только через эти помощники,
    // поэтому владелец консоли (интерактивный ход или визуальное окно) проверяется в одном месте, а не
    // в каждой точке вывода. Ambient-происхождение (Console/Remote/Notice) задаёт ConsoleOutput.
    internal static bool CanRender => ConsoleOutput.Surface.CanRenderUi;

    internal static void Out(string text, OutputOrigin? origin = null) =>
        ConsoleOutput.Surface.TryWrite(text, origin ?? ConsoleOutput.CurrentOrigin);

    internal static void OutLine(string text = "", OutputOrigin? origin = null) =>
        ConsoleOutput.Surface.TryWriteLine(text, origin ?? ConsoleOutput.CurrentOrigin);

    internal static void OutErrorLine(string text) =>
        ConsoleOutput.Surface.TryWriteErrorLine(text, ConsoleOutput.CurrentOrigin);

    /// <summary>
    /// Сообщение о переключении режима (/visual, /console): пользователь его ждёт, поэтому оно пишется даже
    /// в скрытую консоль (это обычный вывод в scrollback, а не буфер задач с сайта).
    /// </summary>
    public static void Notice(string text) => OutLine(Muted(text), OutputOrigin.Notice);

    /// <summary>
    /// Возврат из визуального окна: стирает недорисованные TUI-элементы (спиннер/панель команды), которые
    /// остались в скрытой консоли, чтобы восстановленная строка ввода была чистой.
    /// </summary>
    internal static void AfterVisualReturn()
    {
        lock (Gate)
        {
            if (!Ansi || _prompting || !CanRender)
                return;
            if (_drawn > 0)
                EraseTeam();
            else if (_spinnerDrawn)
                Out("\r\x1b[2K");
            _spinnerDrawn = false;
        }
    }

    public static void Banner(string root, string server)
    {
        // CONSOLE_OWNERSHIP: при старте сразу в визуальном окне консоль скрыта — баннер в неё не рисуем
        // (он появился бы мусором при возврате в терминал). /visual печатает своё сообщение через Notice.
        if (!CanRender)
            return;
        // CLEAN_START: clear the launch lines before the logo so the chat starts clean.
        // Only in an interactive terminal: escape codes break piped output.
        if (Ansi && !Console.IsOutputRedirected)
        {
            try { Console.Clear(); } catch (IOException) { }
        }
        OutLine();
        var info = new[]
        {
            string.Empty,
            Bold("ConexyAI") + " " + Muted("v" + Version),
            Muted("Conexy Coder · " + server),
            Muted(root),
            string.Empty,
        };
        for (var i = 0; i < 5; i++)
            OutLine("  " + (Ansi ? CrowRow(i) : new string(' ', 16)) + "  " + info[i]);
        OutLine();
    }

    // ── Тариф и токены (строка состояния под вводом) ───────────────────────────────────────

    /// <summary>
    /// Строка расхода для ТЕКУЩЕГО агента: у Cowork свой пул. Раньше в Cowork показывался пул Coder, и цифра
    /// «не сходилась» с сайтом.
    /// </summary>
    private static string _status
    {
        get
        {
            if (DesktopSessionScope.Current.Usage is not { } u)
                return string.Empty;
            var cowork = AgentMode == "cowork";
            var (used, limit, resets) = cowork ? (u.CoworkUsed, u.CoworkLimit, u.CoworkResetsAt) : (u.AgentUsed, u.AgentLimit, u.AgentResetsAt);
            var tokens = limit >= long.MaxValue / 2 ? $"{FormatTokens(used)} / ∞" : $"{FormatTokens(used)} / {FormatTokens(limit)}";
            var reset = resets.Year > 2000 ? $" · сброс {resets.ToLocalTime():dd.MM}" : string.Empty;
            // BUDGET_UNITS: поля Cowork в DTO несут ЗАПРОСЫ (тарифная единица с 2026-10-27), а не токены —
            // подпись обязана говорить о запросах, иначе «0 / 300 токенов» читается как исчерпанный токен-бюджет.
            return $"{u.Tier} · {(cowork ? "cowork" : "агент")}: {tokens} {(cowork ? "запросов" : "токенов")}{reset}";
        }
    }

    public static string FormatTokens(long n) => n switch
    {
        >= 1_000_000 => (n / 1_000_000d).ToString("0.#", System.Globalization.CultureInfo.InvariantCulture) + "M",
        >= 1_000 => (n / 1_000d).ToString("0.#", System.Globalization.CultureInfo.InvariantCulture) + "K",
        _ => n.ToString(),
    };

    public static void SetUsage(UsageInfo? usage)
    {
        if (usage is not null)
            DesktopSessionScope.Current.Usage = usage;
    }

    public static void PrintStatus()
    {
        if (DesktopSessionScope.Current.Usage is not { } usage || _status.Length == 0)
            return;
        OutLine("  " + C(OcSecondary, _status));
        var cached = AgentMode == "cowork" ? usage.CoworkCachedTokens : usage.AgentCachedTokens;
        OutLine("  " + Muted("Учитывается по цене: повторно отправленный контекст берётся из кэша со скидкой"
            + (usage.CacheHitDiscountPercent > 0 ? $" {usage.CacheHitDiscountPercent}%" : string.Empty)
            + (cached > 0 ? $" (из кэша прочитано {FormatTokens(cached)} — они почти не тратят лимит)" : string.Empty)
            + ", ответ модели дороже входа."));
    }

    // ── Оркестр агентов ──────────────────────────────────────────────────────────

    // Пока команда работает, внизу окна живёт панель: карточка ведущего на всю ширину и по
    // карточке на каждого субагента (в две колонки). Она занимает место однострочного спиннера:
    // Idle() стирает её перед любым выводом, Busy() рисует снова — так она всегда остаётся последней.

    private static readonly string[] AgentColors = [OcInfo, OcAccent, OcSuccess, OcWarning, OcSecondary];
    private const string LeadColor = OcPrimary;
    private const int MaxBoxLines = 6;

    internal sealed class AgentBox(string id, string role, string label, string color)
    {
        public string Id { get; } = id;
        public string Role { get; set; } = role;
        public string Label { get; } = label;
        public string Color { get; } = color;
        public List<(string Text, string Kind)> Lines { get; } = [];
        public DateTime Started { get; } = DateTime.UtcNow;
        public DateTime? Finished { get; set; }
        public int Actions { get; set; }
        /// <summary>Когда начался текущий инструмент на ПК (null — ничего не выполняется).</summary>
        public DateTime? ToolSince { get; set; }

        public void Push(string text, string kind = "step")
        {
            text = Sanitize(string.Join(' ', text.Split(['\r', '\n'], StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries)));
            if (text.Length == 0 || (Lines.Count > 0 && Lines[^1].Text == text))
                return;
            Lines.Add((text, kind));
            if (Lines.Count > MaxBoxLines)
                Lines.RemoveAt(0);
        }
    }

    internal sealed class TeamState
    {
        public AgentBox Lead { get; } = new("lead", "ведущий", "orchestrator", LeadColor);
        public List<AgentBox> Workers { get; } = [];
        public DateTime Started { get; } = DateTime.UtcNow;
    }

    private static int _drawn; // сколько строк занимает нарисованная панель (0 — не нарисована)

    // Панель оркестра, подпись спиннера и таймер инструмента — тоже состояние сеанса: демон/второй
    // сеанс не должен перетирать карточки и таймеры интерактивного. _drawn остаётся общим: это факт
    // о САМОМ терминале (сколько строк панели на экране), а консоль в процессе одна.
    private static TeamState? Team
    {
        get => DesktopSessionScope.Current.Team;
        set => DesktopSessionScope.Current.Team = value;
    }

    private static string Label
    {
        get => DesktopSessionScope.Current.Label;
        set => DesktopSessionScope.Current.Label = value;
    }

    private static DateTime? ToolSince
    {
        get => DesktopSessionScope.Current.ToolSince;
        set => DesktopSessionScope.Current.ToolSince = value;
    }

    // ORCHESTRA: какой субагент сейчас действует, — свойство async-потока внутри состояния сеанса.
    // Параллельные вызовы субагентов не перетирают друг друга, а два сеанса не видят чужих значений.
    public static (string Id, string Role)? CurrentAgent
    {
        get => DesktopSessionScope.Current.CurrentAgent;
        set => DesktopSessionScope.Current.CurrentAgent = value;
    }

    public static void SetProject(string root) =>
        DesktopSessionScope.Current.Project = Path.GetFileName(root.TrimEnd('\\', '/'));

    private static AgentBox Worker(TeamState team, string id, string role)
    {
        var box = team.Workers.FirstOrDefault(w => w.Id == id);
        if (box is null)
        {
            var n = team.Workers.Count;
            box = new AgentBox(id, role, "#" + (n + 1), AgentColors[n % AgentColors.Length]);
            team.Workers.Add(box);
        }
        else if (role.Length > 0 && role != id)
        {
            box.Role = role;
        }
        return box;
    }

    public static void TeamRoster(IReadOnlyList<(string Id, string Role, string Brief, string Scope)> agents)
    {
        // CONSOLE_OWNERSHIP: состав команды — часть локального TUI; пока интерфейс у визуального окна,
        // консоль не засоряем (панель потом нарисуется, если ход продолжится в консоли).
        if (!CanRender)
            return;
        Idle();
        FlushText();
        var width = Width();
        OutLine();
        OutLine(C(Orange, "● ") + Bold($"Оркестр: ведущий + {agents.Count} субагента(ов)"));
        lock (Gate)
        {
            var team = Team ??= new TeamState();
            foreach (var a in agents)
            {
                var box = Worker(team, a.Id, a.Role);
                var brief = a.Brief.Replace('\n', ' ');
                if (brief.Length > width - 8)
                    brief = brief[..Math.Max(0, width - 9)] + "…";
                OutLine("  " + C(box.Color, ">_ " + box.Role) + (a.Scope.Length > 0 ? Muted("  [" + a.Scope + "]") : string.Empty));
                OutLine("     " + Muted(brief));
            }
            team.Lead.Push("собрал команду: " + string.Join(", ", agents.Select(a => a.Role)));
        }
        OutLine();
    }

    public static void AgentStatus(string id, string role, string stage, string label)
    {
        if (!CanRender || label.Length == 0)
            return;
        if (!Ansi && stage != "thinking")
            OutLine($"  [{role}] {(stage == "idle" ? "√ " : string.Empty)}{label}");
        var finishedAll = false;
        lock (Gate)
        {
            var team = Team ??= new TeamState();
            var box = Worker(team, id, role);
            if (stage == "idle")
            {
                box.Finished ??= DateTime.UtcNow;
                box.Push(label, "done");
                finishedAll = team.Workers.All(w => w.Finished is not null);
            }
            else if (stage != "thinking" || box.Lines.Count == 0)
            {
                box.Push(label);
            }
        }
        if (finishedAll)
            TeamEnd();
    }

    /// <summary>Локальный инструмент субагента завершился — короткий итог в его карточку, а не в общую ленту.</summary>
    public static void AgentToolResult(string id, string role, ToolResult result)
    {
        if (!CanRender)
            return;
        var first = FirstHumanToolLine(result);
        lock (Gate)
        {
            var box = Worker(Team ??= new TeamState(), id, role);
            var took = box.ToolSince is { } since ? Took(DateTime.UtcNow - since) : string.Empty;
            box.ToolSince = null;
            box.Push((first ?? (result.IsError ? "ошибка" : "готово")) + took, result.IsError ? "error" : "result");
        }
    }

    /// <summary>Первая строка результата, пригодная человеку: сырой JSON-пейлоад (turn_diff) в консоль не идёт.</summary>
    private static string? FirstHumanToolLine(ToolResult result)
    {
        if (TryHumanizeTurnDiff(result.Output, out var summary))
            return summary;
        return result.Output.Split('\n', StringSplitOptions.TrimEntries | StringSplitOptions.RemoveEmptyEntries).FirstOrDefault();
    }

    /// <summary>
    /// Команда закончила (или ход завершён): панель остаётся в истории последним снимком,
    /// а дальше снова работает обычный спиннер ведущего.
    /// </summary>
    public static void TeamEnd()
    {
        lock (Gate)
        {
            if (Team is not { } team)
                return;
            // CONSOLE_OWNERSHIP: если интерфейс у визуального окна, панель в скрытую консоль не рисуем —
            // только чистим состояние. _drawn НЕ сбрасываем: он говорит, что на скрытом экране осталась
            // панель, и её сотрёт AfterVisualReturn при возврате в терминал.
            if (CanRender)
            {
                if (Ansi && team.Workers.Count > 0)
                {
                    DrawTeam(frame: 0, final: true);
                    OutLine();
                }
                _drawn = 0;
            }
            Team = null;
            Label = "Думаю";
        }
    }

    private static string Fit(string text, int width) =>
        text.Length > width ? text[..Math.Max(0, width - 1)] + "…" : text.PadRight(width);

    private static string Clock(TimeSpan t) =>
        t.TotalHours >= 1 ? $"{(int)t.TotalHours}h {t.Minutes:00}m" : $"{t.Minutes}m {t.Seconds:00}s";

    private static string LineColor(string kind) => kind switch
    {
        "error" => Red,
        "done" => Green,
        "result" => Dim,
        _ => "38;5;252",
    };

    // Карточка шириной width: заголовок, body строк действий, строка состояния, нижняя граница.
    private static List<string> RenderBox(AgentBox box, int width, int body, int frame, bool final, bool lead)
    {
        var inner = width - 4;
        var rows = new List<string>();

        var title = ">_ " + box.Role;
        var tail = " " + box.Label + " ";
        if (title.Length + tail.Length + 6 > width)
            title = Fit(title, Math.Max(4, width - tail.Length - 6)).TrimEnd();
        var dashes = Math.Max(1, width - 5 - title.Length - tail.Length);
        rows.Add(C(box.Color, "╭─ ") + Bold(C(box.Color, title)) + C(box.Color, " " + new string('─', dashes)) + Muted(tail) + C(box.Color, "╮"));

        var shown = box.Lines.TakeLast(body).ToList();
        for (var i = 0; i < body; i++)
        {
            string content;
            if (i < shown.Count)
            {
                var (text, kind) = shown[i];
                // Долгая команда субагента: таймер в её строке, чтобы было видно, что она ещё идёт.
                if (i == shown.Count - 1 && kind == "step" && !final && RunningFor(box.ToolSince) is { } running)
                {
                    var timer = $" ⏱ {running}";
                    content = C(LineColor(kind), Fit("• " + text, Math.Max(4, inner - timer.Length))) + C(Yellow, timer);
                    rows.Add(C(box.Color, "│ ") + content + C(box.Color, " │"));
                    continue;
                }
                var mark = kind switch { "error" => "× ", "done" => "√ ", "result" => "  ", _ => "• " };
                content = C(LineColor(kind), Fit(mark + text, inner));
            }
            else
            {
                content = new string(' ', inner);
            }
            rows.Add(C(box.Color, "│ ") + content + C(box.Color, " │"));
        }

        var done = box.Finished is not null;
        var elapsed = (box.Finished ?? DateTime.UtcNow) - box.Started;
        var spinner = SpinnerFrames;
        var icon = done ? "√" : final ? (lead ? "●" : "■") : spinner[frame % spinner.Length];
        var state = done ? "готово" : lead ? (final ? "собирает отчёты" : "координирует") : final ? "остановлен" : "работает";
        var actions = box.Actions > 0 ? $" · {box.Actions} действ." : string.Empty;
        var status = Fit($"{icon} {state} {Clock(elapsed)}{actions}", inner);
        rows.Add(C(box.Color, "│ ") + C(done ? Green : Dim, status) + C(box.Color, " │"));
        rows.Add(C(box.Color, "╰" + new string('─', width - 2) + "╯"));
        return rows;
    }

    // Вызывается под lock(Gate). Перерисовывает панель на месте предыдущей (без мерцания).
    private static void DrawTeam(int frame, bool final = false)
    {
        var team = Team!;
        var width = Width();
        var cols = width >= 72 && team.Workers.Count > 1 ? 2 : 1;
        var colWidth = cols == 2 ? (width - 1) / 2 : width;
        var gridRows = (team.Workers.Count + cols - 1) / cols;

        // Панель должна помещаться в окно, иначе курсор не сможет вернуться к её началу.
        int height;
        try { height = Console.WindowHeight; }
        catch (IOException) { height = 40; }
        var budget = height - 2 - 1 - 5; // подвал + карточка ведущего с 2 строками
        var body = gridRows == 0 ? 3 : Math.Clamp(budget / gridRows - 3, 1, 3);
        var leadBody = budget - gridRows * (body + 3) >= 2 ? 2 : 1;

        var lines = new List<string>();
        lines.AddRange(RenderBox(team.Lead, width, leadBody, frame, final, lead: true));
        for (var r = 0; r < gridRows; r++)
        {
            var left = RenderBox(team.Workers[r * cols], colWidth, body, frame, final, lead: false);
            if (cols == 2 && r * cols + 1 < team.Workers.Count)
            {
                var right = RenderBox(team.Workers[r * cols + 1], colWidth, body, frame, final, lead: false);
                for (var i = 0; i < left.Count; i++)
                    lines.Add(left[i] + " " + right[i]);
            }
            else
            {
                lines.AddRange(left);
            }
        }

        var working = team.Workers.Count(w => w.Finished is null);
        var dot = working > 0 && !final ? C(Green, "●") : C(Dim, "●");
        var project = DesktopSessionScope.Current.Project;
        var footer = final
            ? $" {team.Workers.Count - working}/{team.Workers.Count} готово · {project} · {Clock(DateTime.UtcNow - team.Started)}"
            : $" {working}/{team.Workers.Count} работают · {project} · {Clock(DateTime.UtcNow - team.Started)}";
        lines.Add(dot + Muted(footer + (final ? string.Empty : " · Ctrl+C — остановить")));

        var sb = new StringBuilder();
        if (_drawn > 0)
            sb.Append('\r').Append(_drawn > 1 ? $"\x1b[{_drawn - 1}A" : string.Empty);
        for (var i = 0; i < lines.Count; i++)
        {
            if (i > 0) sb.Append('\n');
            sb.Append("\x1b[2K").Append(lines[i]);
        }
        sb.Append("\x1b[J");
        // NO_FLICKER: панель перерисовывается только при реальном изменении содержимого (раз в
        // секунду — таймеры/кадр спиннера), а не каждые 250 мс поверх самой себя.
        var render = sb.ToString();
        if (_drawn == lines.Count && render == _lastTeamRender)
            return;
        Out(render);
        _lastTeamRender = render;
        _drawn = lines.Count;
    }

    private static string _lastTeamRender = string.Empty;

    private static void EraseTeam()
    {
        if (_drawn == 0)
            return;
        Out("\r" + (_drawn > 1 ? $"\x1b[{_drawn - 1}A" : string.Empty) + "\x1b[J");
        _drawn = 0;
        _lastTeamRender = string.Empty;
    }

    public static void HistoryLine(string role, string content)
    {
        content = Sanitize(content);
        var flat = string.Join(' ', content.Split(['\r', '\n'], StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries));
        var max = role == "user" ? 160 : 260;
        if (flat.Length > max)
            flat = flat[..max] + "…";
        // OPENCODE_TUI: реплика пользователя — левая линейка primary и панельный фон, как user-message в opencode.
        OutLine(role == "user"
            ? "  " + C(OcPrimary, "│") + C(OcUserLine, " " + flat + " ")
            : Pad + Muted(flat));
    }

    public static string Highlight(string text) => C(Orange, text);

    public static string Green_(string text) => C(Green, text);

    public static void Info(string text) => OutLine(Muted(text));

    public static void Error(string text)
    {
        Idle();
        OutErrorLine(C(Red, "× " + text));
    }

    // ── Ввод ────────────────────────────────────────────────────────────────

    /// <summary>Рисует рамку ввода с подсказкой под ней и возвращает введённую строку.</summary>
    public static string? ReadPrompt(bool autoMode, string root)
    {
        // CONSOLE_OWNERSHIP: пока интерфейсом владеет визуальное окно, рамку ввода в скрытую консоль не
        // рисуем — ждём, когда пользователь вернётся в терминал (/console, кнопка «В консоль», закрытие
        // окна). Тогда рамка появляется сразу в чистом виде, а не поверх мусора задач с сайта.
        WaitForConsoleOwnership();

        if (!Ansi || Console.IsInputRedirected)
        {
            Out("> ");
            return Console.ReadLine();
        }

        var modes = (AgentMode == "cowork" ? C(Green, "cowork") : C(Orange, "coder")) + " "
                    + (autoMode ? C(Yellow, ">> авто") + " " : string.Empty)
                    + (TeamMode && AgentMode == "coder" ? C(OcAccent, "* команда") + " " : string.Empty)
                    + (PlanMode ? C(Cyan, "◆ план") + " " : string.Empty);
        // VISUAL_DESKTOP: /visual — такая же важная команда, как /help: переключение между консолью
        // и окном должно быть на виду, а не только в справке.
        var footer = PromptFooter(modes, _status);

        // Ввод возможен ТОЛЬКО в строке внутри рамки: набранное пока агент работал отбрасываем, а саму строку
        // редактируем сами (ReadKey), чтобы текст никогда не попадал на рамку или в подсказку.
        while (Console.KeyAvailable)
            Console.ReadKey(intercept: true);

        // PROMPT_GUARD: спиннер агента (если ещё жив после остановки) стираем ДО отрисовки рамки.
        Idle();
        _prompting = true;
        OutLine();
        if (Attachments.Pending.Count > 0)
        {
            var chips = Attachments.Describe();
            OutLine("  " + C(Cyan, chips.Length > Width() - 4 ? chips[..(Width() - 5)] + "…" : chips) + Muted("  /detach"));
        }
        // OPENCODE_TUI: рамка ввода — скруглённый бокс с боковыми линейками, подсказки под ним.
        OutLine(PromptTop());
        OutLine(PromptLine(string.Empty, Math.Max(10, Width() - 3)));
        OutLine(PromptBottom());
        Out(footer);
        var row = Console.CursorTop - 2; // строка ввода (абсолютный номер, не зависит от прокрутки)

        var text = new StringBuilder();
        var pos = 0;
        var start = 0;

        void Redraw()
        {
            // CONSOLE_OWNERSHIP: отрисовка рамки ввода — вывод самого владельца: гейт прямого Console.Write
            // (он молчит, пока рамка на экране) для этих строк обходим.
            using var direct = ConsoleOutput.BeginTerminalWrite();
            var avail = Math.Max(10, Width() - 5);
            if (pos < start) start = pos;
            if (pos > start + avail) start = pos - avail;
            var shown = text.ToString(start, Math.Min(avail, text.Length - start));
            lock (Gate)
            {
                Console.SetCursorPosition(0, row);
                Console.Write(PromptLine(shown, Math.Max(10, Width() - 3)) + "\x1b[K");
                Console.SetCursorPosition(4 + pos - start, row);
            }
        }

        // CONSOLE_OWNERSHIP: при возврате из визуального окна рамка ввода перерисовывается ЦЕЛИКОМ: сначала
        // стираем всё ниже её начала, затем заново рисуем линейку/строку/линейку/подсказку. Так на экране
        // не остаётся обрезанных строк от прежнего вывода (спиннер, панель команды).
        void RepaintPrompt()
        {
            // См. Redraw: это отрисовка владельца, а не фоновый вывод.
            using var direct = ConsoleOutput.BeginTerminalWrite();
            var width = Width();
            var avail = Math.Max(10, width - 5);
            lock (Gate)
            {
                try
                {
                    var top = Math.Max(0, row - 1);
                    Console.SetCursorPosition(0, top);
                    Console.Write("\x1b[J");
                    Console.Write(PromptTop() + Environment.NewLine);
                    if (pos < start) start = pos;
                    if (pos > start + avail) start = pos - avail;
                    var shown = text.ToString(start, Math.Min(avail, text.Length - start));
                    Console.Write(PromptLine(shown, Math.Max(10, width - 3)) + "\x1b[K" + Environment.NewLine);
                    Console.Write(PromptBottom() + Environment.NewLine);
                    Console.Write(footer);
                    Console.SetCursorPosition(4 + pos - start, top + 1);
                }
                catch (Exception ex) when (ex is IOException or ArgumentOutOfRangeException or InvalidOperationException)
                {
                    // Окно терминала могло исчезнуть/переехать/изменить размер — перерисовка не должна
                    // ломать ввод и не должна ронять поток, который вернул консоль.
                }
            }
        }

        // Сообщение в строку подсказки под рамкой («Прикреплено: …» или ошибка).
        void Hint(string message, bool ok)
        {
            using var direct = ConsoleOutput.BeginTerminalWrite();
            var full = ok
                ? $"{message} · вложений: {Attachments.Pending.Count} · добавьте ещё или допишите текст, Enter — отправить"
                : message;
            if (full.Length > Width() - 3)
                full = full[..(Width() - 4)] + "…";
            lock (Gate)
            {
                Console.SetCursorPosition(0, row + 2);
                Console.Write("\x1b[2K  " + C(ok ? Green : Red, full));
            }
        }

        // Рамка уже на экране: с этого момента возврат консоли из визуального окна обязан её перерисовать.
        ConsoleOutput.Surface.SetPrompt(true, RepaintPrompt);

        // Терминал присылает вставку (Ctrl+V в Windows Terminal, перетаскивание файла) как пачку нажатий.
        // В ней может быть перевод строки — раньше он срабатывал как Enter и картинка сразу улетала
        // агенту. Теперь Enter внутри пачки — пробел, а после пачки пути файлов сразу становятся
        // вложениями: можно добавить ещё и дописать текст.
        var burst = 0;

        void AttachPasted()
        {
            var before = Attachments.Pending.Count;
            var errors = new List<string>();
            var rest = Attachments.ExtractFiles(text.ToString(), root, errors);
            if (Attachments.Pending.Count > before)
            {
                text.Clear().Append(rest.Length > 0 ? rest + " " : string.Empty);
                pos = text.Length;
                Hint("Прикреплено: " + string.Join(", ", Attachments.Pending.Skip(before).Select(a => a.FileName)), true);
            }
            else if (errors.Count > 0)
            {
                Hint(errors[0], false);
            }
        }

        // Ctrl+V в Windows Terminal перехватывает терминал: текст он вставляет как клавиши,
        // а картинку или файлы из Проводника не присылает вовсе. Поэтому буфер обмена
        // проверяем сами, пока ждём нажатия, — скопированное фото/файл прикрепляется сразу.
        Attachments.WatchClipboardFromNow();
        Redraw();
        while (true)
        {
            // `queued` — как и раньше: в очереди уже была пачка нажатий (вставка), а не
            // одиночное нажатие человека. Раз ждали — значит нажатие одиночное.
            var waited = false;
            while (!Console.KeyAvailable)
            {
                waited = true;
                if (Attachments.PollClipboard(out var notice))
                {
                    Hint(notice, true);
                    Redraw();
                }
                Thread.Sleep(25);
            }

            var queued = !waited;
            var key = Console.ReadKey(intercept: true);
            if (queued)
                burst++;

            if (key.Key == ConsoleKey.Enter)
            {
                // Человек нажал Enter только тогда, когда за ним ничего не идёт сразу же.
                if (!queued)
                    Thread.Sleep(15);
                if (queued || Console.KeyAvailable)
                {
                    if (text.Length > 0 && pos > 0 && text[pos - 1] != ' ')
                        text.Insert(pos++, ' ');
                    burst++;
                }
                else if (burst > 0)
                {
                    // Вставка закончилась переводом строки — не отправляем.
                    burst = 0;
                    AttachPasted();
                    Redraw();
                    continue;
                }
                else
                {
                    break;
                }
            }
            // Ctrl+V (или Alt+V — когда Ctrl+V забрал терминал): картинка или файлы из буфера
            // прикрепляются без отправки, текст вставляется в строку. Обычно же картинку ловит
            // опрос буфера выше, поэтому Ctrl+V нужен в основном для текста.
            else if (key.KeyChar == '\u0016' || (key.Key == ConsoleKey.V &&
                     (key.Modifiers.HasFlag(ConsoleModifiers.Control) || key.Modifiers.HasFlag(ConsoleModifiers.Alt))))
            {
                var (pasted, message) = Attachments.PasteFromClipboard();
                if (pasted is not null)
                {
                    text.Insert(pos, pasted);
                    pos += pasted.Length;
                    AttachPasted();
                }
                else if (message is not null)
                {
                    Hint(message, message.StartsWith("Прикреплено"));
                }
                // Если терминал вдобавок прислал ту же вставку сам, она уже лежит в очереди целиком
                // (PowerShell читает буфер дольше), поэтому её Enter попадёт в ветку «внутри пачки».
                burst = 0;
                Redraw();
                continue;
            }
            else
            {
                HandleEditKey(key);
            }

            if (Console.KeyAvailable)
                continue; // идёт вставка — перерисуем один раз в конце
            if (burst > 1)
                AttachPasted();
            burst = 0;
            Redraw();
        }

        void HandleEditKey(ConsoleKeyInfo key)
        {

            switch (key.Key)
            {
                case ConsoleKey.Backspace:
                    if (pos > 0) text.Remove(--pos, 1);
                    break;
                case ConsoleKey.Delete:
                    if (pos < text.Length) text.Remove(pos, 1);
                    break;
                case ConsoleKey.LeftArrow:
                    if (pos > 0) pos--;
                    break;
                case ConsoleKey.RightArrow:
                    if (pos < text.Length) pos++;
                    break;
                case ConsoleKey.Home:
                    pos = 0;
                    break;
                case ConsoleKey.End:
                    pos = text.Length;
                    break;
                case ConsoleKey.Escape:
                    text.Clear();
                    pos = 0;
                    break;
                default:
                    if (key.Key == ConsoleKey.U && key.Modifiers.HasFlag(ConsoleModifiers.Control))
                    {
                        text.Remove(0, pos);
                        pos = 0;
                    }
                    // Ctrl+Z — убрать последнее вложение (фото/файл, вставленный в строку):
                    // отменить вставку можно без чистки текста и без /detach.
                    // Кроме Modifiers ловим и классический control-символ SUB (\u001a): терминалы
                    // по-разному отдают модификатор, а символ приходит всегда.
                    else if ((key.Key == ConsoleKey.Z && key.Modifiers.HasFlag(ConsoleModifiers.Control)) ||
                             key.KeyChar == '\u001a')
                    {
                        var removed = Attachments.RemoveLast();
                        Hint(removed is null
                            ? "Вложений нет."
                            : $"Убрано вложение: {removed} · вложений: {Attachments.Pending.Count}", removed is not null);
                    }
                    else if (!char.IsControl(key.KeyChar))
                    {
                        text.Insert(pos++, key.KeyChar);
                    }
                    break;
            }
        }

        var line = text.ToString();

        // Рамка больше не на экране: возврат из визуального окна уже не должен её перерисовывать.
        ConsoleOutput.Surface.SetPrompt(false);

        // Заменяем рамку на выделенную строку ввода и чистим нижнюю линию с подсказкой.
        using (ConsoleOutput.BeginTerminalWrite())
        {
            lock (Gate)
            {
                Console.SetCursorPosition(0, row);
                if (line.Length > 0 && line.Length + 3 < Width())
                    Console.Write($"\x1b[{PromptBg}m\x1b[38;5;255m› {line}\x1b[K\x1b[0m");
                else
                    Console.Write(C(Orange, "› ") + line + "\x1b[K");
                Console.SetCursorPosition(0, row + 1);
                Console.Write("\x1b[2K");
                Console.SetCursorPosition(0, row + 2);
                Console.Write("\x1b[2K");
                Console.SetCursorPosition(0, row + 1);
            }
        }
        if (Attachments.Pending.Count > 0)
            OutLine("  " + C(Cyan, "+ " + Attachments.Describe()));
        _prompting = false;
        return line;
    }

    /// <summary>
    /// CONSOLE_OWNERSHIP: ждёт, пока терминал снова станет активным интерфейсом (возврат из визуального
    /// окна), и только тогда разрешает рисовать рамку ввода. Если окно закрыли внешне, а наблюдатель ещё
    /// не успел вернуть консоль, возвращаем владение сами — иначе клиент «завис» бы без подсказки.
    /// </summary>
    private static void WaitForConsoleOwnership()
    {
        var waited = false;
        while (!ConsoleOutput.Surface.IsConsoleOwner)
        {
            if (ConsoleOutput.Surface.Owner == ConsoleOwner.None)
                return; // демон/headless: понятия «рамка ввода» нет, поведение прежнее
            if (!VisualDesktop.IsSupported)
            {
                // Визуального окна на этой ОС нет: владение не может принадлежать ему, не ждём вечно.
                ConsoleOutput.SetOwner(ConsoleOwner.InteractiveConsole);
                break;
            }
            waited = true;
            if (!VisualDesktop.IsOpen)
            {
                // Окно визуального десктопа уже закрыто, но наблюдатель ещё не вернул терминал: делаем это
                // сами (RestoreConsoleWindow и переключит владельца, и покажет окно терминала).
                VisualDesktop.RestoreConsoleWindow();
                break;
            }
            Thread.Sleep(150);
        }
        if (waited)
            ConsoleOutput.Surface.RedrawPrompt();
    }

    // ── Спиннер ─────────────────────────────────────────────────────────────

    // PROMPT_GUARD: пока на экране рамка ввода, спиннер не рисуется вообще. После остановки агента приходили
    // запоздалые статусы, Busy() заново запускал спиннер, и его строка «Думаю…» затирала строку ввода —
    // написать что-либо было невозможно до перезапуска окна.
    private static volatile bool _prompting;

    // Пока открыто меню подтверждения, спиннер и панель оркестра не рисуются: иначе другой
    // субагент (его результат вызывает Busy) закрашивал меню, и клиент «висел» в ожидании ответа,
    // которого не видно.
    private static volatile bool _confirming;

    // CONSOLE_OWNERSHIP: на экране сейчас нарисована строка спиннера. Нужна, чтобы при возврате из
    // визуального окна стереть недорисованную строку, а не оставить её над чистой подсказкой.
    private static bool _spinnerDrawn;

    public static void Busy(string? label = null)
    {
        // CONSOLE_OWNERSHIP: спиннер — элемент локального TUI; пока интерфейсом владеет визуальное окно,
        // он не должен ни рисоваться, ни крутиться в скрытую консоль.
        if (!Ansi || _prompting || !CanRender)
            return;

        CancellationTokenSource cts;
        lock (Gate)
        {
            if (label is not null)
                Label = label;
            if (_spin is not null || _confirming)
                return;
            cts = _spin = new CancellationTokenSource();
        }

        var watch = Stopwatch.StartNew();
        _ = Task.Run(async () =>
        {
            var frames = SpinnerFrames;
            // NO_FLICKER: строка статуса перерисовывается ТОЛЬКО когда её содержимое изменилось.
            // Раньше световая волна (Shimmer) меняла цвет каждого символа каждые 80 мс, и вся
            // строка вместе со спиннером непрерывно мерцала. Теперь подпись статична, а кадр
            // спиннера и счётчик секунд меняются раз в секунду — спокойный тик вместо мерцания.
            var lastLine = string.Empty;
            while (!cts.IsCancellationRequested)
            {
                // Пользователь прокрутил окно вверх — не перерисовываем: классическая консоль на любой
                // вывод возвращает окно к курсору, и спиннер 4–8 раз в секунду сдёргивал его вниз.
                if (ScrolledAway())
                {
                    await Task.Delay(250);
                    continue;
                }
                var teamMode = false;
                lock (Gate)
                {
                    // Рамка ввода на экране — ничего не пишем: иначе строка статуса затрёт поле ввода.
                    if (cts.IsCancellationRequested || _confirming || _prompting)
                        break;
                    // Визуальное окно забрало интерфейс — молча выходим; после возврата консоли ход
                    // снова вызовет Busy, если он ещё идёт.
                    if (!CanRender)
                        break;
                    var seconds = (int)watch.Elapsed.TotalSeconds;
                    var frame = frames[seconds % frames.Length];
                    // Пока работает команда — вместо строки спиннера живая панель агентов.
                    if (Team is { Workers.Count: > 0 })
                    {
                        teamMode = true;
                        DrawTeam(seconds);
                    }
                    else if (ToolSince is { } toolSince)
                    {
                        // Идёт инструмент: первые 10 с — только спиннер, дальше таймер рядом с командой.
                        var running = RunningFor(toolSince);
                        var line = $"\r\x1b[2K  {C(Dim, frame)} " + (running is null
                            ? Muted("выполняется…")
                            : Muted("выполняется") + C(Yellow, $" ⏱ {running}") + Muted(" · Ctrl+C — остановить"));
                        if (line != lastLine)
                        {
                            Out(line);
                            lastLine = line;
                        }
                        _spinnerDrawn = true;
                    }
                    else
                    {
                        // OPENCODE_TUI: бреиль-спиннер и подпись статуса; NO_FLICKER — без световой волны.
                        var line = $"\r\x1b[2K{C(Dim, frame)} " + Muted($"{Label}… ({seconds} с · Ctrl+C — остановить)");
                        if (line != lastLine)
                        {
                            Out(line);
                            lastLine = line;
                        }
                        _spinnerDrawn = true;
                    }
                }
                await Task.Delay(teamMode ? 250 : 120);
            }
        });
    }

    /// <summary>Останавливает спиннер и стирает панель, даже если цикл спиннера уже вышел сам.</summary>
    private static void StopSpinner()
    {
        lock (Gate)
        {
            _spin?.Cancel();
            _spin = null;
            // PROMPT_GUARD: после остановки агента спиннер уже не наш — рамку ввода не трогаем.
            if (!Ansi || _prompting)
                return;
            // CONSOLE_OWNERSHIP: в скрытую консоль не пишем; недорисованную строку сотрёт AfterVisualReturn.
            if (!CanRender)
                return;
            if (_drawn > 0)
                EraseTeam();
            else
                Out("\r\x1b[2K");
            _spinnerDrawn = false;
        }
    }

    /// <summary>Окно прокручено так, что курсор (низ вывода) не виден.</summary>
    private static bool ScrolledAway()
    {
        if (!OperatingSystem.IsWindows())
            return false;
        try
        {
            var top = Console.WindowTop;
            var cursor = Console.CursorTop;
            return cursor < top || cursor >= top + Console.WindowHeight;
        }
        catch (IOException)
        {
            return false;
        }
    }

    public static void Idle()
    {
        lock (Gate)
        {
            if (_spin is null)
                return;
            _spin.Cancel();
            _spin = null;
            if (!Ansi || _prompting || !CanRender)
                return;
            if (_drawn > 0)
                EraseTeam();
            else
                Out("\r\x1b[2K");
            _spinnerDrawn = false;
        }
    }

    // ── Ответ агента и инструменты ──────────────────────────────────────────

    public static void AssistantStart()
    {
        Idle();
        // OPENCODE_TUI: ответ без маркера-кружка — просто текст с отступом 3, как paddingLeft у opencode.
        Out("\n");
        // Буфер оформления ведём всегда (даже когда вывод скрыт): LastAnswer должен оставаться полным.
        Md.Begin();
    }

    public static void ToolCall(string described)
    {
        // CONSOLE_OWNERSHIP: инструменты локального хода — часть TUI. Пока интерфейс у визуального окна,
        // ленту не трогаем; после возврата в консоль ход продолжит рисоваться в ней.
        if (!CanRender)
            return;

        // Инструмент субагента — в его карточку, общую ленту ведущего не засоряем.
        if (CurrentAgent is { } worker)
        {
            lock (Gate)
            {
                var box = Worker(Team ??= new TeamState(), worker.Id, worker.Role);
                box.Actions++;
                box.Push(ToolLabel(described));
                box.ToolSince = DateTime.UtcNow;
            }
            return;
        }

        lock (Gate)
        {
            if (Team is { } lead)
            {
                lead.Lead.Actions++;
                lead.Lead.Push(ToolLabel(described));
                lead.Lead.ToolSince = DateTime.UtcNow;
            }
        }

        Idle();
        FlushText();
        var space = described.IndexOf(' ');
        var tool = space < 0 ? described : described[..space];
        var arg = space < 0 ? string.Empty : described[(space + 1)..];
        // OPENCODE_TUI: строка инструмента — иконка в две клетки приглушённым, имя текстом, аргумент приглушённым.
        OutLine("\n" + Pad + C(Dim, ToolIcon(tool)) + C(OcText, ToolName(tool)) + (arg.Length > 0 ? Muted(" " + arg) : string.Empty));

        // Пока инструмент выполняется — строка под ним с таймером (после 10 с), иначе долгая сборка выглядит как зависание.
        lock (Gate)
            ToolSince = DateTime.UtcNow;
        Busy();
    }

    /// <summary>Таймер показываем только для команд длиннее 10 с — быстрые не мелькают.</summary>
    private static string? RunningFor(DateTime? since) =>
        since is { } s && DateTime.UtcNow - s is { TotalSeconds: >= 10 } t ? Duration(t) : null;

    private static string Duration(TimeSpan t) =>
        t.TotalHours >= 1 ? $"{(int)t.TotalHours} ч {t.Minutes:00} мин"
        : t.TotalMinutes >= 1 ? $"{(int)t.TotalMinutes} мин {t.Seconds:00} с"
        : $"{(int)t.TotalSeconds} с";

    private static string Took(TimeSpan t) => t.TotalSeconds >= 10 ? $" · за {Duration(t)}" : string.Empty;

    private static string ToolName(string tool) =>
        tool switch
        {
            "file_read" => "Read",
            "file_write" => "Write",
            "file_patch" or "apply_patch" or "str_replace_editor" => "Edit",
            "workspace_list_files" => "List",
            "grep" => "Search",
            "glob" => "Glob",
            "bash" or "terminal_exec" => "Bash",
            "run_tests" => "Tests",
            "get_diagnostics" => "Diagnostics",
            "cmd_exec" => "Cmd",
            "bg_start" => "Start",
            "bg_logs" => "Logs",
            "bg_stop" => "Stop",
            "http_request" => "HTTP",
            "page_screenshot" => "Screenshot",
            "window_list" => "Windows",
            "window_focus" => "Focus",
            "screen_capture" => "Capture",
            "window_keys" => "Keys",
            "computer_screen" => "Screen",
            "computer_click" => "Click",
            "computer_move" => "Move",
            "computer_drag" => "Drag",
            "computer_scroll" => "Scroll",
            "computer_type" => "Type",
            "computer_key" => "Key",
            "computer_open" => "Open",
            "computer_wait" => "Wait",
            "pc_list_dir" => "PC List",
            "pc_read_file" => "PC Read",
            "pc_copy_to_project" => "Copy",
            "download_file" => "Download",
            "install_software" => "Install",
            "web_search" => "Web Search",
            "fetch_web_page" => "Fetch",
            "search_user_chats" => "Chats",
            "search_documents" => "Docs",
            "file_write_bytes" => "Save",
            "file_read_bytes" => "Read",
            _ => tool,
        };

    private static string ToolLabel(string described)
    {
        var space = described.IndexOf(' ');
        var tool = space < 0 ? described : described[..space];
        var arg = space < 0 ? string.Empty : described[(space + 1)..];
        return ToolName(tool) + (arg.Length > 0 ? " " + arg : string.Empty);
    }

    public static void ShowToolResult(ToolResult result, string? tool = null)
    {
        string took;
        lock (Gate)
        {
            took = ToolSince is { } since ? Took(DateTime.UtcNow - since) : string.Empty;
            ToolSince = null;
            if (Team is { } team)
                team.Lead.ToolSince = null;
        }
        // CONSOLE_OWNERSHIP: результат локального инструмента — часть TUI; в скрытую консоль не пишем.
        // Таймер инструмента сбрасываем всегда (выше), чтобы не «тикать» на скрытой консоли.
        if (!CanRender)
            return;

        // RAW_PAYLOAD: служебный ответ turn_diff — это JSON `{"files":[...],"truncated":...}`, а не текст для
        // человека. Раньше он печатался как три строки сырого JSON (в том числе в скрытую консоль). Теперь
        // такой ответ превращается в компактную человеческую строку «изменений: N · файл (статус)».
        if (TryHumanizeTurnDiff(result.Output, out var diffSummary))
        {
            var diffColor = result.IsError ? Red : Dim;
            OutLine(Pad + C(OcBorderSubtle, "│ ") + C(diffColor, diffSummary) + Muted(took));
            return;
        }
        // Служебный отчёт turn_diff в любой другой форме — тоже не сырой JSON: максимум «отчёт скрыт».
        if (tool == "turn_diff" && result.Output.TrimStart().StartsWith('{'))
        {
            OutLine(Pad + C(OcBorderSubtle, "│ ") + Muted("изменения на ПК (служебный отчёт, подробности в веб-окне)") + Muted(took));
            return;
        }

        var lines = result.Output.Split('\n', StringSplitOptions.TrimEntries | StringSplitOptions.RemoveEmptyEntries);
        var color = result.IsError ? Red : Dim;
        if (lines.Length == 0)
        {
            OutLine(Pad + C(OcBorderSubtle, "│ ") + C(color, result.IsError ? "ошибка" : "готово") + Muted(took));
            return;
        }

        const int show = 3;
        for (var i = 0; i < Math.Min(show, lines.Length); i++)
        {
            var text = lines[i].Length > 110 ? lines[i][..110] + "…" : lines[i];
            OutLine(Pad + C(OcBorderSubtle, "│ ") + C(color, text) + (i == 0 ? Muted(took) : string.Empty));
        }
        if (lines.Length > show)
            OutLine(Pad + C(OcBorderSubtle, "│ ") + Muted($"… ещё {lines.Length - show} строк"));
    }

    /// <summary>
    /// Контракт turn_diff: <c>{"files":[{"path","status","diff"}],"truncated":bool}</c>. Возвращает true и
    /// человеческую сводку (пути и статусы, без diff и без JSON), если ответ имеет этот вид.
    /// </summary>
    internal static bool TryHumanizeTurnDiff(string output, out string summary)
    {
        summary = string.Empty;
        var trimmed = output.TrimStart();
        if (trimmed.Length < 2 || trimmed[0] != '{')
            return false;
        try
        {
            using var doc = JsonDocument.Parse(trimmed);
            var root = doc.RootElement;
            if (root.ValueKind != JsonValueKind.Object
                || !root.TryGetProperty("files", out var files)
                || files.ValueKind != JsonValueKind.Array)
                return false;

            var names = new List<string>();
            var count = 0;
            var statuses = new Dictionary<string, int>(StringComparer.Ordinal);
            foreach (var file in files.EnumerateArray())
            {
                count++;
                if (file.ValueKind != JsonValueKind.Object)
                    continue;
                var path = file.TryGetProperty("path", out var p) && p.ValueKind == JsonValueKind.String ? p.GetString() : null;
                var status = file.TryGetProperty("status", out var s) && s.ValueKind == JsonValueKind.String ? s.GetString() : null;
                var human = status switch
                {
                    "added" => "добавлен",
                    "deleted" => "удалён",
                    _ => "изменён",
                };
                if (status is not null)
                    statuses[human] = statuses.GetValueOrDefault(human) + 1;
                if (names.Count < 3 && !string.IsNullOrWhiteSpace(path))
                    names.Add($"{Path.GetFileName(path)} ({human})");
            }

            var truncated = root.TryGetProperty("truncated", out var t) && t.ValueKind == JsonValueKind.True;
            var breakdown = statuses.Count > 1
                ? " · " + string.Join(", ", statuses.Select(s => $"{s.Key}: {s.Value}"))
                : string.Empty;
            summary = count == 0
                ? "изменений нет"
                : $"изменений: {count}{breakdown}"
                  + (names.Count > 0 ? " · " + string.Join(", ", names) + (count > names.Count ? "…" : string.Empty) : string.Empty)
                  + (truncated ? " (список обрезан)" : string.Empty);
            return true;
        }
        catch (JsonException)
        {
            // Не JSON-контракт turn_diff — печатаем как обычный текст, ничего не выдумываем.
            return false;
        }
    }


    // ── Подтверждение команды ───────────────────────────────────────────────

    /// <summary>Меню «Да / Да, всегда / Нет» со стрелками. Возвращает 0, 1 или 2; -1 — отмена.</summary>
    public static async Task<int> ConfirmAsync(string title, string command, string folder, CancellationToken ct,
        bool allowAuto = true, string? rememberRule = null, string? description = null)
    {
        lock (Gate)
            _confirming = true;
        try
        {
            return await ConfirmCoreAsync(title, command, folder, ct, allowAuto, rememberRule, description);
        }
        finally
        {
            // Время раздумий человека над подтверждением в таймер команды не входит.
            lock (Gate)
            {
                _confirming = false;
                if (ToolSince is not null)
                    ToolSince = DateTime.UtcNow;
                if (CurrentAgent is { } asker && Team is { } team)
                    Worker(team, asker.Id, asker.Role).ToolSince = DateTime.UtcNow;
            }
        }
    }

    private static async Task<int> ConfirmCoreAsync(string title, string command, string folder, CancellationToken ct, bool allowAuto, string? rememberRule, string? description)
    {
        StopSpinner();
        FlushText();
        // Нажатое, пока меню ещё не показано, не должно случайно стать ответом «да».
        while (Console.KeyAvailable)
            Console.ReadKey(intercept: true);
        // Команду просит субагент — пишем какой, чтобы было понятно, кому разрешаем.
        if (CurrentAgent is { } asker)
            title = $"{title} · {asker.Role}";
        var width = Width();
        OutLine();
        OutLine(C(Yellow, $"╭─ {title} ") + C(Yellow, new string('─', Math.Max(0, width - 4 - title.Length))));
        // BASH_DESCRIPTION: сначала «что это за шаг» по-человечески, потом сама команда.
        if (!string.IsNullOrWhiteSpace(description))
        {
            foreach (var line in description.Split('\n'))
                OutLine(C(Yellow, "│ ") + C(Dim, line.TrimEnd('\r')));
            OutLine(C(Yellow, "│"));
        }
        foreach (var line in command.Split('\n'))
            OutLine(C(Yellow, "│ ") + line.TrimEnd('\r'));
        OutLine(C(Yellow, "╰" + new string('─', width - 1)));
        OutLine(Muted(allowAuto ? "  в " + folder : "  " + folder));

        // Коды ответа: 0 — да, 3 — да и запомнить правило, 1 — авто-режим, 2 — нет.
        var options = new List<(string Label, int Code)> { ("Да", 0) };
        if (rememberRule is not null)
            options.Add(($"Да, и всегда разрешать «{rememberRule}…» в этом проекте", 3));
        if (allowAuto)
            options.Add(("Да, и больше не спрашивать (авто-режим)", 1));
        options.Add(("Нет", 2));

        var picked = await PickAsync(options.Select(o => o.Label).ToArray(), ct, key => char.ToLowerInvariant(key) switch
        {
            'y' or 'д' => 0,
            'n' or 'н' => options.Count - 1,
            'a' or 'ф' when allowAuto => options.FindIndex(o => o.Code == 1),
            _ => (int?)null,
        });
        return picked switch
        {
            null => -1,
            -2 => 2, // Esc
            var i => options[i.Value].Code,
        };
    }

    public static void Decision(bool allowed) =>
        OutLine(allowed ? C(Green, "  √ разрешено") : C(Red, "  × отклонено"));
}
