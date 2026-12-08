namespace ConexyAI.Desktop;

/// <summary>
/// OPENCODE_TUI: добавлено 2026-12-07 — дизайн консольного клиента под TUI opencode
/// (packages/tui: тема assets/opencode.json, spinner-frames.ts,
/// routes/session/message-parts.tsx; MIT). Язык: приглушённые строки с отступом 3,
/// бреиль-спиннер, размышление — блок с левой линейкой
/// в warning-цвете, инструменты — иконка 2 клетки + приглушённый аргумент, ввод — рамка
/// со скруглёнными углами и строка подсказок под ней.
/// NO_FLICKER: подписи статуса статичны — световая волна по символам убрана из-за мерцания.
/// </summary>
public static partial class Ui
{
    // Палитра темы opencode (dark), truecolor.
    public const string OcText = "38;2;238;238;238";
    public const string OcMuted = "38;2;128;128;128";
    public const string OcPrimary = "38;2;250;178;131";
    public const string OcSecondary = "38;2;92;156;245";
    public const string OcAccent = "38;2;157;124;216";
    public const string OcError = "38;2;224;108;117";
    public const string OcWarning = "38;2;245;167;66";
    public const string OcSuccess = "38;2;127;216;143";
    public const string OcInfo = "38;2;86;182;194";
    public const string OcBorder = "38;2;72;72;72";
    public const string OcBorderSubtle = "38;2;60;60;60";
    public const string OcPanelBg = "48;2;20;20;20";
    public const string OcElementBg = "48;2;30;30;30";
    public const string OcTextBold = "1;38;2;238;238;238";
    public const string OcUserLine = "48;2;20;20;20;38;2;238;238;238";

    /// <summary>Отступ ленты ответов и инструментов — как paddingLeft=3 в opencode.</summary>
    public const string Pad = "   ";

    /// <summary>Кадры спиннера opencode (spinner-frames.ts).</summary>
    public static readonly string[] SpinnerFrames = ["⠋", "⠙", "⠹", "⠸", "⠼", "⠴", "⠦", "⠧", "⠇", "⠏"];

    // NO_FLICKER: световая волна по символам (Shimmer/ShimmerWarning) удалена — в классической
    // консоли Windows перекраска каждого символа каждые 80 мс выглядела как сильное мерцание
    // всей строки вместе со спиннером. Подписи статуса теперь статичны, кадр спиннера меняется
    // раз в секунду (см. Busy в Ui.cs).

    /// <summary>Иконка инструмента в две клетки — как INLINE_TOOL_ICON_WIDTH в opencode.</summary>
    public static string ToolIcon(string tool) => tool switch
    {
        "bash" or "shell" or "terminal_exec" or "cmd_exec" => "$ ",
        "read" or "file_read" or "pc_read_file" => "≡ ",
        "edit" or "write" or "file_write" or "file_patch" or "apply_patch" => "✎ ",
        "grep" or "glob" or "search" or "web_search" => "⌕ ",
        "webfetch" or "fetch_web_page" or "http_request" => "⇣ ",
        "download_file" => "↓ ",
        "install_software" => "⚙ ",
        "screen_capture" or "page_screenshot" => "▣ ",
        _ => "· ",
    };

    /// <summary>
    /// Завершённое размышление: строка «+ Thought: сводка · N с» в warning-цвете и тело
    /// с левой линейкой приглушённым текстом (ReasoningPart в message-parts.tsx).
    /// </summary>
    public static void Thought(string summary, TimeSpan duration, string? body = null)
    {
        if (!CanRender)
            return;
        Idle();
        var secs = Math.Max(1, (int)Math.Round(duration.TotalSeconds));
        OutLine(Pad + C(OcWarning, $"+ Thought: {summary} · {secs} с"));
        if (body is null || body.Trim().Length == 0)
            return;
        foreach (var raw in body.Split('\n'))
        {
            var line = Sanitize(raw).TrimEnd('\r');
            if (line.Trim().Length == 0)
                continue;
            OutLine(Pad + C(OcBorderSubtle, "│ ") + C(OcMuted, line));
        }
    }

    /// <summary>Живое размышление: бреиль-спиннер и статичная подпись в warning-цвете (без мерцания).</summary>
    public static void ThoughtLive(string label, int frame)
    {
        if (!CanRender)
            return;
        Out($"\r\x1b[2K" + Pad + C(OcWarning, SpinnerFrames[frame % SpinnerFrames.Length] + " ") + C(OcWarning, label));
    }

    // ── Рамка ввода: скруглённый бокс и строка подсказок под ним ────────────────

    public static string PromptTop() => C(OcBorder, "╭" + new string('─', Math.Max(10, Width() - 2)) + "╮");
    public static string PromptBottom() => C(OcBorder, "╰" + new string('─', Math.Max(10, Width() - 2)) + "╯");

    /// <summary>Строка ввода внутри рамки: боковые линейки и приглашение primary-цвета.</summary>
    public static string PromptLine(string shown, int avail) =>
        C(OcBorder, "│ ") + C(OcPrimary, "› ") + shown.PadRight(Math.Max(0, avail - 2)) + C(OcBorder, "│");

    /// <summary>Подсказки под рамкой: жирные команды, приглушённые разделители — как footer hints.</summary>
    public static string PromptFooter(string modes, string status) =>
        "  " + modes + (status.Length > 0 ? Muted(status) + Muted(" · ") : string.Empty)
        + C(OcTextBold, "/visual") + Muted(" · ") + C(OcTextBold, "/help");

    /// <summary>Статичный кадр рамки для демо/самопроверки (без чтения клавиш).</summary>
    public static void PromptPreview(string status = "", string placeholder = "")
    {
        var modes = (AgentMode == "cowork" ? C(Green, "cowork") : C(Orange, "coder")) + " ";
        OutLine();
        OutLine(PromptTop());
        var avail = Math.Max(10, Width() - 3);
        OutLine(PromptLine(placeholder, avail));
        OutLine(PromptBottom());
        OutLine(PromptFooter(modes, status));
    }
}