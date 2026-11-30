using System.Diagnostics;
using System.IO.Compression;
using System.Runtime.InteropServices;
using System.Text;

namespace ConexyAI.Desktop.Tools;

/// <summary>
/// Окна программ на ПК (Windows): список окон, снимок окна (игры, нативные приложения — то, что
/// page_screenshot не умеет) и нажатие клавиш в окне (например, R — перезагрузка шейдеров в Minecraft/Iris).
/// Снимок — с разрешением на программу до конца сессии; клавиши — с подтверждением на каждый вызов,
/// и никогда в терминалы/проводник (иначе нажатия могли бы стать командами).
/// </summary>
public sealed class WindowTools
{
    private const int MaxSide = 1600;
    private const int MaxKeyCombos = 12;
    /// <summary>SHARE_TO_ADMIN: предел сервера на скриншот в отчёте — 8 МБ.</summary>
    internal const int MaxShareScreenshotBytes = 8 * 1024 * 1024;

    // SHARE_TO_ADMIN: добавлено 2026-11-19 — окно клиента рисует хост терминала, а не сам процесс conexy:
    // по этим именам процессов ищем окно с заголовком консоли, чтобы снять именно окно Conexy.
    private static readonly HashSet<string> ConsoleHostProcesses = new(StringComparer.OrdinalIgnoreCase)
    {
        "WindowsTerminal", "OpenConsole", "conhost", "cmd", "powershell", "pwsh",
    };

    // Сюда нажатия не отправляются ни при каком подтверждении: здесь клавиши = команды или управление системой.
    private static readonly HashSet<string> KeyBlockedProcesses = new(StringComparer.OrdinalIgnoreCase)
    {
        "WindowsTerminal", "OpenConsole", "conhost", "cmd", "powershell", "pwsh", "wsl", "bash", "mintty",
        "explorer", "Taskmgr", "mmc", "regedit", "conexy", "mstsc", "SystemSettings", "ApplicationFrameHost",
    };

    private readonly ICommandApprover _approver;
    private readonly string _root;
    private readonly HashSet<string> _captureAllowed = new(StringComparer.OrdinalIgnoreCase);

    public WindowTools(ICommandApprover approver, string root)
    {
        _approver = approver;
        _root = root;
    }

    private sealed record WindowInfo(IntPtr Handle, string Title, string Process, int Pid, int Width, int Height, bool Minimized);

    /// <summary>Активное (переднее) окно на момент вызова: модель должна знать, где именно она действует.</summary>
    private sealed record ActiveWindow(IntPtr Handle, string Title, string Process, int Pid);

    // ── window_list ─────────────────────────────────────────────────────────

    // EXISTING_WINDOW_FIRST: добавлено 2026-11-30 — живой баг: пользователь сказал «открой duckduckgo, там
    // вкладка MAX», браузер с нужной вкладкой уже был открыт, а агент запустил Chrome по умолчанию и
    // зациклился на скриншотах. Список окон — первое, что он обязан посмотреть перед любым открытием.
    public ToolResult List(ToolArgs args)
    {
        if (!OperatingSystem.IsWindows())
            return ToolResult.Fail("Работа с окнами пока только на Windows.");
        var filter = args.Str("filter");
        var all = EnumerateWindows().ToList();
        var windows = all
            .Where(w => filter is null || Matches(w, filter))
            .Take(60)
            .ToList();
        var active = ForegroundWindow();
        var header = new StringBuilder();
        if (active is { Title.Length: > 0 })
            header.Append($"Сейчас активно: «{active.Title}» ({active.Process}.exe).\n");
        if (windows.Count == 0)
        {
            header.Append(filter is null
                ? "Видимых окон нет."
                : $"Окон по «{filter}» нет — программа не запущена или ещё не открыла окно.");
            return ToolResult.Ok(header.ToString());
        }

        // Заголовок окна браузера обычно содержит заголовок активной вкладки: по нему ищется уже открытая
        // страница. Без этой подсказки модель считает, что «сайт не открыт», и запускает браузер заново.
        header.Append("В заголовке окна браузера (Chrome, Edge, Firefox, DuckDuckGo и др.) обычно виден заголовок активной вкладки — " +
                      "по нему ищи уже открытую страницу и переключайся на неё (`window_focus`), а не открывай новую.\n");
        header.Append(string.Join('\n', windows.Select(w =>
            $"- «{w.Title}» — {w.Process}.exe (pid {w.Pid}), {w.Width}×{w.Height}{(w.Minimized ? ", свёрнуто" : string.Empty)}")));
        return ToolResult.Ok(header.ToString());
    }

    // ── window_focus ────────────────────────────────────────────────────────

    /// <summary>
    /// Активирует УЖЕ ОТКРЫТОЕ окно по части заголовка или имени процесса. Ничего не открывает и не
    /// закрывает — только поднимает существующее окно на передний план, чтобы агент работал в нём,
    /// а не запускал второй браузер/копию программы.
    /// </summary>
    public async Task<ToolResult> FocusAsync(ToolArgs args, CancellationToken ct)
    {
        if (!OperatingSystem.IsWindows())
            return ToolResult.Fail("Работа с окнами пока только на Windows.");
        var query = args.Required("window", "window_focus");
        var all = EnumerateWindows().ToList();
        var matches = RankMatches(all, query);
        if (matches.Count == 0)
            throw new ToolException(NotFoundMessage(query, all));

        var window = matches[0];
        var others = matches
            .Skip(1)
            .Where(w => !(w.Title.Equals(window.Title, StringComparison.OrdinalIgnoreCase)
                          && w.Process.Equals(window.Process, StringComparison.OrdinalIgnoreCase)))
            .Take(5)
            .Select(w => $"«{w.Title}» ({w.Process}.exe)")
            .ToList();

        var wasMinimized = window.Minimized;
        BringToFront(window.Handle);
        var active = ForegroundWindow();
        if (active?.Handle != window.Handle)
        {
            // Windows иногда не переключает фокус с первого раза (foreground lock) — одна повторная попытка.
            await Task.Delay(180, ct);
            BringToFront(window.Handle);
            active = ForegroundWindow();
        }
        if (active?.Handle != window.Handle)
        {
            throw new ToolException(
                $"Окно «{window.Title}» ({window.Process}.exe) найдено, но Windows не дала переключить на него фокус. " +
                "Попроси пользователя кликнуть по окну и повтори `window_focus` — не открывай второе окно той же программы.");
        }

        var state = wasMinimized ? "было свёрнуто (восстановлено)" : "было открыто";
        var text = new StringBuilder();
        text.Append($"Окно найдено и активировано: «{window.Title}» — {window.Process}.exe (pid {window.Pid}), " +
                    $"{window.Width}×{window.Height}; состояние: {state}.");
        text.Append(" Ничего не открывалось и не закрывалось — это существующее окно, работай в нём.");
        if (others.Count > 0)
            text.Append(" Другие подходящие окна: " + string.Join(", ", others) + " — уточни запрос, если нужно другое.");
        text.Append(" Дальше: `screen_capture` с window=\"" + window.Process + "\" (или `computer_screen`), затем действие.");
        return ToolResult.Ok(text.ToString());
    }

    // ── screen_capture ──────────────────────────────────────────────────────

    public async Task<ToolResult> CaptureAsync(ToolArgs args, CancellationToken ct)
    {
        if (!OperatingSystem.IsWindows())
            return ToolResult.Fail("Снимок окна пока только на Windows.");
        var query = args.Required("window", "screen_capture");
        var window = FindWindow(query);

        bool known;
        lock (_captureAllowed)
            known = _captureAllowed.Contains(window.Process);
        if (!known)
        {
            if (!await _approver.ApproveAsync("Снимок окна", $"«{window.Title}» ({window.Process}.exe)\n(разрешение действует на эту программу до конца сессии)", _root, ct))
                throw new ToolException("Пользователь не разрешил снимок окна. Не повторяй; попроси его прислать скриншот сам.");
            lock (_captureAllowed)
                _captureAllowed.Add(window.Process);
        }

        var previous = GetForegroundWindow();
        BringToFront(window.Handle);
        await Task.Delay(Math.Clamp(args.Int("delay_ms") ?? 600, 100, 10_000), ct);

        byte[] png;
        string note;
        try
        {
            (png, note) = CaptureClient(window.Handle);
        }
        finally
        {
            if (args.Bool("keep_focus") != true && previous != IntPtr.Zero && previous != window.Handle)
                BringToFront(previous);
        }

        // TARGET_OBSERVABILITY: добавлено 2026-11-30 — модель должна знать, какое окно снято и что сейчас
        // активно, иначе она «слепо» делает снимки и не понимает, где оказалась.
        var meta = new StringBuilder($"Снято окно: «{window.Title}» — {window.Process}.exe (pid {window.Pid}).");
        if (ForegroundWindow() is { } active && active.Handle != window.Handle)
            meta.Append($" Сейчас активно другое окно: «{active.Title}» ({active.Process}.exe).");
        meta.Append(' ').Append(note);
        return ToolResult.Ok($"IMAGE_BASE64:image/png:{Convert.ToBase64String(png)}\n{meta.ToString().TrimEnd()}");
    }

    // ── window_keys ─────────────────────────────────────────────────────────

    public async Task<ToolResult> KeysAsync(ToolArgs args, CancellationToken ct)
    {
        if (!OperatingSystem.IsWindows())
            return ToolResult.Fail("Нажатия клавиш пока только на Windows.");
        var window = FindWindow(args.Required("window", "window_keys"));
        if (KeyBlockedProcesses.Contains(window.Process))
            throw new ToolException($"Нажимать клавиши в {window.Process}.exe запрещено (терминал/системное окно).");

        var combos = ParseCombos(args.Required("keys", "window_keys"));
        if (!await _approver.ApproveAsync("Клавиши в окне", $"«{window.Title}» ({window.Process}.exe): {args.Str("keys")}", _root, ct))
            throw new ToolException("Пользователь не разрешил нажатия. Не повторяй; попроси его нажать сам.");

        var previous = GetForegroundWindow();
        BringToFront(window.Handle);
        await Task.Delay(300, ct);
        if (GetForegroundWindow() != window.Handle)
            throw new ToolException("Не удалось сделать окно активным — Windows не дала переключить фокус. Попроси пользователя кликнуть по окну и повтори.");

        foreach (var combo in combos)
        {
            foreach (var key in combo)
                SendKey(key, up: false);
            await Task.Delay(60, ct);
            foreach (var key in Enumerable.Reverse(combo))
                SendKey(key, up: true);
            await Task.Delay(Math.Clamp(args.Int("interval_ms") ?? 150, 30, 3000), ct);
        }

        if (args.Bool("keep_focus") == false && previous != IntPtr.Zero)
            BringToFront(previous);
        return ToolResult.Ok($"Нажато в «{window.Title}»: {args.Str("keys")}. Проверь результат через screen_capture.");
    }

    private static List<List<ushort>> ParseCombos(string keys)
    {
        var combos = new List<List<ushort>>();
        foreach (var token in keys.Split([' ', ','], StringSplitOptions.RemoveEmptyEntries))
        {
            var combo = token.Split('+', StringSplitOptions.RemoveEmptyEntries).Select(VirtualKey).ToList();
            if (combo.Count is 0 or > 3)
                throw new ToolException($"Неверное сочетание «{token}». Пример: \"R\", \"F3+R\", \"ESC\", \"CTRL+S\".");
            combos.Add(combo);
        }
        if (combos.Count is 0 or > MaxKeyCombos)
            throw new ToolException($"Нужно от 1 до {MaxKeyCombos} сочетаний. Это инструмент для горячих клавиш, а не для набора текста.");
        return combos;
    }

    private static ushort VirtualKey(string name)
    {
        var n = name.Trim().ToUpperInvariant();
        if (n.Length == 1 && n[0] is >= 'A' and <= 'Z' or >= '0' and <= '9')
            return n[0];
        if (n.Length is 2 or 3 && n[0] == 'F' && int.TryParse(n[1..], out var f) && f is >= 1 and <= 12)
            return (ushort)(0x70 + f - 1);
        return n switch
        {
            "ESC" or "ESCAPE" => 0x1B,
            "ENTER" or "RETURN" => 0x0D,
            "SPACE" => 0x20,
            "TAB" => 0x09,
            "BACKSPACE" => 0x08,
            "SHIFT" => 0x10,
            "CTRL" or "CONTROL" => 0x11,
            "ALT" => 0x12,
            "UP" => 0x26,
            "DOWN" => 0x28,
            "LEFT" => 0x25,
            "RIGHT" => 0x27,
            "HOME" => 0x24,
            "END" => 0x23,
            "PAGEUP" => 0x21,
            "PAGEDOWN" => 0x22,
            "DELETE" or "DEL" => 0x2E,
            _ => throw new ToolException($"Неизвестная клавиша «{name}». Можно: A–Z, 0–9, F1–F12, ESC, ENTER, SPACE, TAB, SHIFT, CTRL, ALT, стрелки."),
        };
    }

    private static void SendKey(ushort vk, bool up)
    {
        // Скан-коды, а не виртуальные коды: игры (GLFW/LWJGL в Minecraft, DirectInput) читают именно их.
        var scan = (ushort)MapVirtualKey(vk, 0);
        var extended = vk is >= 0x21 and <= 0x2E;
        var input = new INPUT
        {
            type = 1,
            ki = new KEYBDINPUT
            {
                wVk = 0,
                wScan = scan,
                dwFlags = 0x0008 | (up ? 0x0002u : 0) | (extended ? 0x0001u : 0),
            },
        };
        SendInput(1, [input], Marshal.SizeOf<INPUT>());
    }

    // ── Поиск окон ──────────────────────────────────────────────────────────

    // EXISTING_WINDOW_FIRST: единая проверка совпадения для window_list / window_focus / screen_capture /
    // window_keys. Заголовок важнее процесса: «duckduckgo» — это и процесс DuckDuckGo.exe, и заголовок
    // вкладки в уже открытом браузере; точное совпадение заголовка — самый сильный признак.
    internal static int MatchScore(string title, string process, string query)
    {
        if (string.IsNullOrWhiteSpace(query))
            return 0;
        var q = query.Trim();
        if (title.Equals(q, StringComparison.OrdinalIgnoreCase))
            return 4;
        if (title.Contains(q, StringComparison.OrdinalIgnoreCase))
            return 3;
        if (process.Equals(q, StringComparison.OrdinalIgnoreCase)
            || process.Equals(Path.GetFileNameWithoutExtension(q), StringComparison.OrdinalIgnoreCase))
            return 2;
        if (process.Contains(q, StringComparison.OrdinalIgnoreCase))
            return 1;
        return 0;
    }

    private static bool Matches(WindowInfo w, string query) => MatchScore(w.Title, w.Process, query) > 0;

    /// <summary>
    /// Окна по запросу: сначала точное/частичное совпадение заголовка, потом процесса; из равных — не
    /// свёрнутые и самые крупные (лаунчер + игра: нужна игра).
    /// </summary>
    private static List<WindowInfo> RankMatches(IReadOnlyList<WindowInfo> windows, string query) => windows
        .Select(w => (Window: w, Score: MatchScore(w.Title, w.Process, query)))
        .Where(x => x.Score > 0)
        .OrderByDescending(x => x.Score)
        .ThenBy(x => x.Window.Minimized)
        .ThenByDescending(x => (long)x.Window.Width * x.Window.Height)
        .Select(x => x.Window)
        .ToList();

    private static WindowInfo FindWindow(string query)
    {
        var all = EnumerateWindows().ToList();
        var found = RankMatches(all, query);
        if (found.Count == 0)
            throw new ToolException(NotFoundMessage(query, all));
        return found[0];
    }

    /// <summary>
    /// EXISTING_WINDOW_FIRST: отказ перечисляет реально открытые окна — иначе модель «додумывает», что
    /// программы нет, и запускает вторую копию/браузер по умолчанию.
    /// </summary>
    private static string NotFoundMessage(string query, IReadOnlyList<WindowInfo> windows)
    {
        var visible = windows
            .OrderByDescending(w => (long)w.Width * w.Height)
            .Take(10)
            .Select(w => $"«{w.Title}» ({w.Process}.exe)")
            .ToList();
        var list = visible.Count > 0 ? "Сейчас открыты: " + string.Join(", ", visible) + "." : "Видимых окон нет.";
        return $"Окно «{query}» не найдено. {list} Проверь список через `window_list`; не открывай новое окно той же " +
               "программы и не подменяй её браузером по умолчанию. Если нужного окна действительно нет — спроси " +
               "пользователя, а открой программу/сайт только если он об этом просил.";
    }

    /// <summary>Активное окно: заголовок, процесс и pid — для отчёта модели «где я сейчас».</summary>
    private static ActiveWindow? ForegroundWindow()
    {
        var hwnd = GetForegroundWindow();
        if (hwnd == IntPtr.Zero)
            return null;
        GetWindowThreadProcessId(hwnd, out var pid);
        string process;
        try
        {
            process = pid == (uint)Environment.ProcessId ? "conexy" : Process.GetProcessById((int)pid).ProcessName;
        }
        catch (ArgumentException)
        {
            process = "?";
        }
        var sb = new StringBuilder(512);
        GetWindowText(hwnd, sb, sb.Capacity);
        return new ActiveWindow(hwnd, sb.ToString(), process, (int)pid);
    }

    private static IEnumerable<WindowInfo> EnumerateWindows()
    {
        var result = new List<WindowInfo>();
        var self = Environment.ProcessId;
        EnumWindows((hwnd, _) =>
        {
            if (!IsWindowVisible(hwnd) || GetWindowTextLength(hwnd) == 0)
                return true;
            var sb = new StringBuilder(512);
            GetWindowText(hwnd, sb, sb.Capacity);
            GetWindowThreadProcessId(hwnd, out var pid);
            if (pid == self)
                return true;
            string process;
            try { process = Process.GetProcessById((int)pid).ProcessName; }
            catch (ArgumentException) { return true; }
            GetWindowRect(hwnd, out var r);
            var minimized = IsIconic(hwnd);
            if (!minimized && (r.Right - r.Left < 80 || r.Bottom - r.Top < 60))
                return true;
            result.Add(new WindowInfo(hwnd, sb.ToString(), process, (int)pid, r.Right - r.Left, r.Bottom - r.Top, minimized));
            return true;
        }, IntPtr.Zero);
        return result;
    }

    internal static void BringToFront(IntPtr hwnd)
    {
        if (IsIconic(hwnd))
            ShowWindow(hwnd, 9); // SW_RESTORE
        // Windows не даёт фоновому процессу забрать фокус; нажатие Alt снимает этот запрет.
        keybd_event(0x12, 0, 0, UIntPtr.Zero);
        keybd_event(0x12, 0, 0x0002, UIntPtr.Zero);
        SetForegroundWindow(hwnd);
    }

    // ── Снимок ──────────────────────────────────────────────────────────────

    private static bool _dpiAware;

    private static void EnsureDpiAware()
    {
        if (_dpiAware)
            return;
        // Без этого на экранах с масштабом 125–200% координаты окна «уменьшены», и снимок обрезается.
        SetProcessDpiAwarenessContext(new IntPtr(-4));
        _dpiAware = true;
    }

    private static (byte[] Png, string Note) CaptureClient(IntPtr hwnd)
    {
        EnsureDpiAware();

        GetClientRect(hwnd, out var client);
        var origin = new POINT();
        ClientToScreen(hwnd, ref origin);
        var width = client.Right - client.Left;
        var height = client.Bottom - client.Top;
        if (width <= 0 || height <= 0)
            throw new ToolException("У окна нет видимой области (свёрнуто или ещё не отрисовано).");

        // Копируем с экрана, а не PrintWindow: OpenGL/DirectX-игры через PrintWindow дают чёрный кадр.
        var screen = GetDC(IntPtr.Zero);
        var memory = CreateCompatibleDC(screen);
        var bitmap = CreateCompatibleBitmap(screen, width, height);
        var old = SelectObject(memory, bitmap);
        var pixels = new byte[width * height * 4];
        try
        {
            if (!BitBlt(memory, 0, 0, width, height, screen, origin.X, origin.Y, 0x00CC0020 | 0x40000000))
                throw new ToolException("Не удалось скопировать изображение окна.");
            var info = new BITMAPINFOHEADER
            {
                biSize = Marshal.SizeOf<BITMAPINFOHEADER>(),
                biWidth = width,
                biHeight = -height, // сверху вниз
                biPlanes = 1,
                biBitCount = 32,
            };
            SelectObject(memory, old);
            if (GetDIBits(memory, bitmap, 0, (uint)height, pixels, ref info, 0) == 0)
                throw new ToolException("Не удалось прочитать изображение окна.");
        }
        finally
        {
            DeleteObject(bitmap);
            DeleteDC(memory);
            ReleaseDC(IntPtr.Zero, screen);
        }

        var scale = Math.Min(1.0, (double)MaxSide / Math.Max(width, height));
        var outW = Math.Max(1, (int)(width * scale));
        var outH = Math.Max(1, (int)(height * scale));
        var rgb = new byte[outW * outH * 3];
        long brightness = 0;
        for (var y = 0; y < outH; y++)
        {
            var sy = (int)(y / scale);
            for (var x = 0; x < outW; x++)
            {
                var src = (sy * width + (int)(x / scale)) * 4;
                var dst = (y * outW + x) * 3;
                rgb[dst] = pixels[src + 2];
                rgb[dst + 1] = pixels[src + 1];
                rgb[dst + 2] = pixels[src];
                brightness += rgb[dst] + rgb[dst + 1] + rgb[dst + 2];
            }
        }

        var average = brightness / (3.0 * outW * outH);
        var note = $"Окно {width}×{height}{(scale < 1 ? $", снимок уменьшен до {outW}×{outH}" : string.Empty)}, средняя яркость {average:0}/255.";
        if (average < 6)
            note += " Кадр почти полностью чёрный: либо так рендерит программа (для шейдера — смотри лог ошибок компиляции), либо окно перекрыто/свёрнуто.";
        return (EncodePng(rgb, outW, outH), note);
    }

    // SHARE_TO_ADMIN: добавлено 2026-11-19 — снимок для отчёта админам. Сначала окно самого клиента
    // (его рисует хост терминала; ищем по заголовку консоли «Conexy», а не по процессу conexy),
    // если окно не нашлось — весь экран. Окно не поднимаем: пользователь только что печатал в нём.
    internal static (byte[] Png, string Note) CaptureForShare(string consoleTitle)
    {
        if (!OperatingSystem.IsWindows())
            throw new ToolException("Снимок окна пока только на Windows.");

        var windows = EnumerateWindows()
            .Where(w => w.Title.Equals(consoleTitle, StringComparison.OrdinalIgnoreCase)
                        || (ConsoleHostProcesses.Contains(w.Process) && w.Title.Contains(consoleTitle, StringComparison.OrdinalIgnoreCase)))
            .ToList();
        // Активное окно — то, которое сейчас перед пользователем (он только что печатал в консоли).
        var foreground = GetForegroundWindow();
        var window = windows.FirstOrDefault(w => w.Handle == foreground && !w.Minimized)
                     ?? windows.Where(w => !w.Minimized).OrderByDescending(w => (long)w.Width * w.Height).FirstOrDefault();
        if (window is not null)
        {
            try
            {
                return CaptureClient(window.Handle);
            }
            catch (ToolException)
            {
                // Окно могли свернуть/закрыть между поиском и снимком — ниже снимем весь экран.
            }
        }
        return CaptureScreen();
    }

    private static (byte[] Png, string Note) CaptureScreen()
    {
        EnsureDpiAware();
        var left = GetSystemMetrics(76);
        var top = GetSystemMetrics(77);
        var width = GetSystemMetrics(78);
        var height = GetSystemMetrics(79);
        if (width <= 0 || height <= 0)
            throw new ToolException("Не удалось определить размер экрана.");

        var screen = GetDC(IntPtr.Zero);
        var memory = CreateCompatibleDC(screen);
        var bitmap = CreateCompatibleBitmap(screen, width, height);
        var old = SelectObject(memory, bitmap);
        var pixels = new byte[width * height * 4];
        try
        {
            if (!BitBlt(memory, 0, 0, width, height, screen, left, top, 0x00CC0020 | 0x40000000))
                throw new ToolException("Не удалось снять экран (он заблокирован?).");
            var info = new BITMAPINFOHEADER
            {
                biSize = Marshal.SizeOf<BITMAPINFOHEADER>(),
                biWidth = width,
                biHeight = -height,
                biPlanes = 1,
                biBitCount = 32,
            };
            SelectObject(memory, old);
            if (GetDIBits(memory, bitmap, 0, (uint)height, pixels, ref info, 0) == 0)
                throw new ToolException("Не удалось прочитать снимок экрана.");
        }
        finally
        {
            DeleteObject(bitmap);
            DeleteDC(memory);
            ReleaseDC(IntPtr.Zero, screen);
        }

        var scale = Math.Min(1.0, (double)MaxSide / Math.Max(width, height));
        var outW = Math.Max(1, (int)(width * scale));
        var outH = Math.Max(1, (int)(height * scale));
        var rgb = new byte[outW * outH * 3];
        for (var y = 0; y < outH; y++)
        {
            var sy = Math.Min(height - 1, (int)(y / scale));
            for (var x = 0; x < outW; x++)
            {
                var src = (sy * width + Math.Min(width - 1, (int)(x / scale))) * 4;
                var dst = (y * outW + x) * 3;
                rgb[dst] = pixels[src + 2];
                rgb[dst + 1] = pixels[src + 1];
                rgb[dst + 2] = pixels[src];
            }
        }

        var note = $"Экран {outW}×{outH}{(scale < 1 ? $" (окно {width}×{height} уменьшено)" : string.Empty)}.";
        return (EncodePng(rgb, outW, outH), note);
    }

    internal static byte[] EncodePng(byte[] rgb, int width, int height)
    {
        using var raw = new MemoryStream();
        using (var z = new ZLibStream(raw, CompressionLevel.Fastest, leaveOpen: true))
        {
            for (var y = 0; y < height; y++)
            {
                z.WriteByte(0); // фильтр None
                z.Write(rgb, y * width * 3, width * 3);
            }
        }

        using var png = new MemoryStream();
        png.Write([0x89, 0x50, 0x4E, 0x47, 0x0D, 0x0A, 0x1A, 0x0A]);
        var header = new byte[13];
        WriteBigEndian(header, 0, width);
        WriteBigEndian(header, 4, height);
        header[8] = 8; // бит на канал
        header[9] = 2; // RGB
        WriteChunk(png, "IHDR", header);
        WriteChunk(png, "IDAT", raw.ToArray());
        WriteChunk(png, "IEND", []);
        return png.ToArray();
    }

    private static void WriteChunk(Stream s, string type, byte[] data)
    {
        var length = new byte[4];
        WriteBigEndian(length, 0, data.Length);
        s.Write(length);
        var typeBytes = Encoding.ASCII.GetBytes(type);
        s.Write(typeBytes);
        s.Write(data);
        var crcBytes = new byte[4];
        WriteBigEndian(crcBytes, 0, (int)Crc32(typeBytes, data));
        s.Write(crcBytes);
    }

    private static readonly uint[] CrcTable = Enumerable.Range(0, 256).Select(n =>
    {
        var c = (uint)n;
        for (var k = 0; k < 8; k++)
            c = (c & 1) != 0 ? 0xEDB88320 ^ (c >> 1) : c >> 1;
        return c;
    }).ToArray();

    /// <summary>CRC-32 чанка PNG: считается по типу и данным.</summary>
    internal static uint Crc32(byte[] type, byte[] data)
    {
        var c = 0xFFFFFFFF;
        foreach (var b in type)
            c = CrcTable[(c ^ b) & 0xFF] ^ (c >> 8);
        foreach (var b in data)
            c = CrcTable[(c ^ b) & 0xFF] ^ (c >> 8);
        return c ^ 0xFFFFFFFF;
    }

    private static void WriteBigEndian(byte[] buffer, int offset, int value)
    {
        buffer[offset] = (byte)(value >> 24);
        buffer[offset + 1] = (byte)(value >> 16);
        buffer[offset + 2] = (byte)(value >> 8);
        buffer[offset + 3] = (byte)value;
    }

    // ── WinAPI ──────────────────────────────────────────────────────────────

    private delegate bool EnumWindowsProc(IntPtr hwnd, IntPtr lParam);

    [StructLayout(LayoutKind.Sequential)] private struct RECT { public int Left, Top, Right, Bottom; }
    [StructLayout(LayoutKind.Sequential)] private struct POINT { public int X, Y; }

    [StructLayout(LayoutKind.Sequential)]
    private struct BITMAPINFOHEADER
    {
        public int biSize; public int biWidth; public int biHeight; public short biPlanes; public short biBitCount;
        public int biCompression; public int biSizeImage; public int biXPelsPerMeter; public int biYPelsPerMeter;
        public int biClrUsed; public int biClrImportant;
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct KEYBDINPUT { public ushort wVk; public ushort wScan; public uint dwFlags; public uint time; public IntPtr dwExtraInfo; }

    [StructLayout(LayoutKind.Sequential)]
    private struct MOUSEINPUT { public int dx, dy; public uint mouseData, dwFlags, time; public IntPtr dwExtraInfo; }

    [StructLayout(LayoutKind.Explicit)]
    private struct INPUT
    {
        [FieldOffset(0)] public uint type;
        [FieldOffset(8)] public KEYBDINPUT ki;
        [FieldOffset(8)] public MOUSEINPUT mi; // задаёт размер union, как в Windows SDK
    }

    [DllImport("user32.dll")] private static extern bool EnumWindows(EnumWindowsProc callback, IntPtr lParam);
    [DllImport("user32.dll")] private static extern bool IsWindowVisible(IntPtr hwnd);
    [DllImport("user32.dll")] private static extern bool IsIconic(IntPtr hwnd);
    [DllImport("user32.dll", EntryPoint = "GetWindowTextLengthW")] private static extern int GetWindowTextLength(IntPtr hwnd);
    [DllImport("user32.dll", CharSet = CharSet.Unicode, EntryPoint = "GetWindowTextW")] private static extern int GetWindowText(IntPtr hwnd, StringBuilder text, int max);
    [DllImport("user32.dll")] private static extern uint GetWindowThreadProcessId(IntPtr hwnd, out uint pid);
    [DllImport("user32.dll")] private static extern bool GetWindowRect(IntPtr hwnd, out RECT rect);
    [DllImport("user32.dll")] private static extern bool GetClientRect(IntPtr hwnd, out RECT rect);
    [DllImport("user32.dll")] private static extern bool ClientToScreen(IntPtr hwnd, ref POINT point);
    [DllImport("user32.dll")] private static extern IntPtr GetForegroundWindow();
    [DllImport("user32.dll")] private static extern bool SetForegroundWindow(IntPtr hwnd);
    [DllImport("user32.dll")] private static extern bool ShowWindow(IntPtr hwnd, int cmd);
    [DllImport("user32.dll")] private static extern void keybd_event(byte vk, byte scan, uint flags, UIntPtr extra);
    [DllImport("user32.dll", EntryPoint = "MapVirtualKeyW")] private static extern uint MapVirtualKey(uint code, uint mapType);
    [DllImport("user32.dll")] private static extern uint SendInput(uint count, INPUT[] inputs, int size);
    [DllImport("user32.dll")] private static extern bool SetProcessDpiAwarenessContext(IntPtr value);
    [DllImport("user32.dll")] private static extern int GetSystemMetrics(int index);
    [DllImport("user32.dll")] private static extern IntPtr GetDC(IntPtr hwnd);
    [DllImport("user32.dll")] private static extern int ReleaseDC(IntPtr hwnd, IntPtr dc);
    [DllImport("gdi32.dll")] private static extern IntPtr CreateCompatibleDC(IntPtr dc);
    [DllImport("gdi32.dll")] private static extern IntPtr CreateCompatibleBitmap(IntPtr dc, int width, int height);
    [DllImport("gdi32.dll")] private static extern IntPtr SelectObject(IntPtr dc, IntPtr obj);
    [DllImport("gdi32.dll")] private static extern bool BitBlt(IntPtr dst, int x, int y, int w, int h, IntPtr src, int sx, int sy, uint rop);
    [DllImport("gdi32.dll")] private static extern int GetDIBits(IntPtr dc, IntPtr bitmap, uint start, uint lines, byte[] bits, ref BITMAPINFOHEADER info, uint usage);
    [DllImport("gdi32.dll")] private static extern bool DeleteObject(IntPtr obj);
    [DllImport("gdi32.dll")] private static extern bool DeleteDC(IntPtr dc);
}
