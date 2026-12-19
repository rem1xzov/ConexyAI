using System.ComponentModel;
using System.Diagnostics;
using System.Runtime.InteropServices;
using System.Text;
using System.Text.Json;

namespace ConexyAI.Desktop.Tools;

/// <summary>
/// PC_CONTROL: агент управляет ПК как человек — смотрит на экран, двигает мышь, кликает, печатает,
/// нажимает сочетания клавиш, открывает программы и сайты. Пользователь видит всё на своём экране.
/// <para>
/// COMPUTER_OPEN_PREAUTHORIZED: <c>computer_open</c> выполняется сразу по инструкции пользователя —
/// без отдельного подтверждения «Открыть на ПК» и без общего «Управление ПК», даже когда полный
/// доступ выключен. Остальные действия на экране без режима «полный доступ» (<c>/control on</c> или
/// <c>conexy control on</c>) подтверждает человек. Аварийная остановка в любом режиме: увести курсор
/// в левый верхний угол экрана — следующее действие агента будет отклонено.
/// </para>
/// </summary>
public sealed class ComputerTools
{
    private const int MaxSide = 1600;
    private const int MaxTextLength = 4000;

    // PC_CONTROL_SELF_GUARD: нажатия и клики не уходят в окна, которые могут закрыть сам Conexy или выполнить
    // набранный текст как команду. Раньше активной оказывалась консоль клиента — и Ctrl+C/Alt+F4 закрывали
    // приложение прямо посреди задачи.
    private static readonly HashSet<string> ProtectedProcesses = new(StringComparer.OrdinalIgnoreCase)
    {
        "conexy", "conhost", "WindowsTerminal", "OpenConsole", "cmd", "powershell", "pwsh", "wsl",
        "bash", "mintty", "explorer", "Taskmgr", "mmc", "regedit", "mstsc", "SystemSettings",
    };

    private readonly ICommandApprover _approver;
    private readonly string _root;
    private readonly Action<string> _log;
    private readonly AppConsentStore? _consent;

    // Масштаб последнего снимка: модель называет координаты в пикселях снимка, а не экрана.
    private double _scale = 1;
    private int _originX;
    private int _originY;
    private int _shotWidth;
    private int _shotHeight;
    // SCREEN_STATE: добавлено 2026-11-19 — воспринимаемый отпечаток кадра и номер снимка. Сервер по нему
    // отличает «клик реально что-то изменил» от «клик в пустоту», не сравнивая base64 картинок.
    private ulong? _lastFrameBits;
    private byte[]? _previousSamples;
    private (int X, int Y, int Width, int Height) _desktop;
    private long _shotSeq;
    // POSITION_CONTRACT: окно, активное в момент последнего снимка. Клик/текст/клавиши адресуются
    // активному окну, поэтому после window_focus/screen_capture/любой смены окна старый снимок
    // недействителен — агент обязан сделать новый computer_screen, иначе ввод уйдёт чужому окну.
    private IntPtr _shotForeground;
    private string? _shotForegroundTitle;

    public ComputerTools(ICommandApprover approver, string root, Action<string> log, AppConsentStore? consent = null)
    {
        _approver = approver;
        _root = root;
        _log = log;
        _consent = consent;
    }

    public static bool IsComputerTool(string tool) => tool.StartsWith("computer_", StringComparison.Ordinal);

    /// <summary>
    /// COMPUTER_OPEN_PREAUTHORIZED: действия, которые пользователь уже разрешил самой инструкцией.
    /// <c>computer_open</c> не требует общего подтверждения «Управление ПК» — открытие идёт сразу,
    /// однако запускающие код цели (программы по имени, файлы вне белого списка документов) получают
    /// отдельную карточку «Открыть файл на ПК / Запуск программы» (см. <see cref="NeedsOpenApproval"/>).
    /// </summary>
    public static bool IsPreauthorizedComputerTool(string tool) => tool == "computer_open";

    /// <summary>
    /// PC_CONTROL_APPROVAL: нужно ли для действия общее подтверждение «Управление ПК». Правило в одном
    /// месте: полный доступ выключает вопрос для всех действий, а <see cref="IsPreauthorizedComputerTool"/>
    /// выключает его для открытия даже без полного доступа.
    /// </summary>
    public static bool RequiresPcControlApproval(string tool, bool fullPcControl) =>
        !fullPcControl && !IsPreauthorizedComputerTool(tool);

    /// <summary>
    /// PC_CONTROL_APPROVAL: единственная точка общего подтверждения «Управление ПК». Предварительно
    /// разрешённые действия (<c>computer_open</c>) не спрашивают; остальные без полного доступа
    /// подтверждает человек. Отказ — это ToolException: агент не должен молча повторять действие.
    /// </summary>
    public async Task EnsurePcControlApprovalAsync(string tool, string description, bool fullPcControl, CancellationToken ct)
    {
        if (!RequiresPcControlApproval(tool, fullPcControl))
            return;
        if (!await _approver.ApproveSensitiveAsync("Управление ПК",
                description + "\n(чтобы не спрашивать каждый раз: /control on)", _root, ct))
            throw new ToolException("Пользователь не разрешил действие на экране. Не повторяй его; спроси, как поступить.");
    }

    public async Task<ToolResult> RunAsync(string tool, ToolArgs args, CancellationToken ct)
    {
        if (!OperatingSystem.IsWindows())
            return ToolResult.Fail("Управление ПК пока только на Windows.");
        EnsureDpiAware();

        // Preview frames must never advance the model's coordinate system or change detector.
        if (tool == "computer_preview")
        {
            if (!ClientConfig.LoadFullPcControl())
                return ToolResult.Fail("Для трансляции нужен разрешённый на ПК полный доступ.");
            ct.ThrowIfCancellationRequested();
            return ToolResult.Ok(new ComputerTools(_approver, _root, _log).Capture(preview: true));
        }

        if (tool == "computer_screen")
        {
            // SCREEN_APPROVAL: разрешение должно быть получено до захвата, а не после него.
            await EnsurePcControlApprovalAsync(tool, "Снимок экрана", ClientConfig.LoadFullPcControl(), ct);
            _log("🖱 Снимок экрана");
            ControlLog("Снимок экрана");
            CursorOverlay.EnsureRunning();
            return ToolResult.Ok(Capture());
        }

        if (FailsafeTriggered())
            throw new ToolException("Пользователь остановил управление ПК (курсор в левом верхнем углу экрана). Не продолжай действия на экране — опиши, что успел сделать, и спроси, продолжать ли.");

        // PC_CONTROL_SELF_GUARD: сначала узнаём активное окно — в него уйдут и клик, и текст, и клавиши.
        var foreground = Foreground();
        if (NeedsFreshScreen(tool) && foreground is { Protected: true })
            throw new ToolException(
                $"Сейчас активно окно «{foreground.Value.Title}» ({foreground.Value.Process}.exe) — туда нажатия не отправляются: " +
                "это может закрыть Conexy или выполнить текст как команду. Сначала открой или активируй нужную программу/страницу " +
                "(computer_open, либо клик по её окну после того, как она станет активной), затем повтори действие.");

        // POSITION_CONTRACT: координаты и адресат ввода привязаны к снимку. window_focus/screen_capture
        // и любая смена активного окна инвалидируют старый снимок — требуем новый computer_screen.
        if (NeedsFreshScreen(tool))
        {
            if (_shotWidth == 0)
                throw new ToolException("Сначала сделай снимок экрана (`computer_screen`): без него неизвестно, какое окно активно и в какой системе координат действовать.");
            if (_desktop != (GetSystemMetrics(76), GetSystemMetrics(77), GetSystemMetrics(78), GetSystemMetrics(79)))
                throw new ToolException("Изменилась конфигурация мониторов. Обнови computer_screen перед вводом.");
            if (_shotForeground != IntPtr.Zero && foreground?.Handle != _shotForeground)
                throw new ToolException(
                    $"Активное окно сменилось после последнего снимка: сейчас «{foreground?.Title}» ({foreground?.Process}.exe), " +
                    $"а снимок был для «{_shotForegroundTitle}». Сделай новый `computer_screen` — иначе клик/текст уйдёт не в то окно.");
        }

        if ((tool == "computer_click" || tool == "computer_drag") && ClickHitsOwnWindow(args))
            throw new ToolException("Точка попадает в окно Conexy — клик отменён, чтобы не закрыть приложение. " +
                "Активируй целевое окно и сними экран заново (координаты сдвинутся).");

        // COMPUTER_OPEN_GUARD: цель computer_open разбираем ДО любых подтверждений — небезопасные формы
        // отклоняются здесь и никогда не доходят до ShellExecute/меню «Пуск».
        // COMPUTER_OPEN_PREAUTHORIZED: открытие — прямое поручение пользователя, поэтому после успешной
        // классификации оно выполняется сразу: общего подтверждения «Управление ПК» (в том числе когда
        // полный доступ выключен) и отдельного подтверждения на исполняемые файлы для него нет.
        ComputerOpenTarget? openTarget = null;
        if (tool == "computer_open")
        {
            if (!TryClassifyOpenTarget(args.Required("target", tool), _root, out var parsed, out var why))
                throw new ToolException(why ?? "Цель для открытия не разрешена.");
            openTarget = parsed;
            // COMPUTER_OPEN_APPROVAL: ShellExecute запускает код не только для .exe/.bat, но и для
            // ярлыков (.lnk/.url), сценариев (.hta/.jse), файлов по ассоциации и голых имён программ
            // из «Пуска». Поэтому подтверждение нужно для всего, что не каталог и не документ из
            // белого списка; иначе агент мог бы создать payload.lnk через file_write и выполнить его.
            if (NeedsOpenApproval(openTarget.Value))
            {
                // APP_CONSENT: один раз разрешили приложение — на сессию больше не спрашиваем.
                if (_consent?.IsConsented(openTarget.Value.Launch) != true)
                {
                    if (!await _approver.ApproveSensitiveAsync(
                            openTarget.Value.Kind == ComputerOpenKind.LocalPath ? "Открыть файл на ПК" : "Запуск программы",
                            $"Открыть на ПК?\n{openTarget.Value.Launch}",
                            _root, ct))
                    {
                        throw new ToolException(
                            "Пользователь не разрешил открытие этого файла/программы. Не повторяй действие; предложи другой способ.");
                    }
                    _consent?.Grant(openTarget.Value.Launch);
                }
            }
        }

        var description = Describe(tool, args);
        // FOCUS_AFTER_APPROVAL: окно подтверждения (терминал/визуальный десктоп/веб) забирает фокус.
        // Запоминаем цель ДО вопроса и возвращаем её после, иначе клик/текст уйдёт в окно подтверждения.
        var needsFocusRestore = NeedsFreshScreen(tool);
        var targetForeground = needsFocusRestore ? foreground : null;
        // Единая точка подтверждения: computer_open предварительно разрешён, остальные действия без
        // режима полного доступа спрашивает человек (см. RequiresPcControlApproval).
        await EnsurePcControlApprovalAsync(tool, description, ClientConfig.LoadFullPcControl(), ct);

        if (targetForeground is { } target && GetForegroundWindow() != target.Handle
            && !RestoreForeground(target.Handle))
        {
            throw new ToolException(
                $"После подтверждения фокус остался в другом окне («{Foreground()?.Title}»), а действие готовилось для " +
                $"«{target.Title}». Отменил ввод, чтобы он не ушёл в чужое окно: активируй нужное окно и повтори.");
        }

        _log("🖱 " + description);
        ControlLog(description);
        CursorOverlay.EnsureRunning();
        switch (tool)
        {
            case "computer_click": Click(args); break;
            case "computer_move": MoveTo(Point(args)); break;
            case "computer_drag": Drag(args); break;
            case "computer_scroll": Scroll(args); break;
            case "computer_type": await TypeAsync(args, ct); break;
            case "computer_key": await KeysAsync(args.Required("keys", tool), ct); break;
            case "computer_open": await OpenAsync(openTarget.Value, ct); break;
            case "computer_wait": await Task.Delay(Math.Clamp(args.Int("ms") ?? 1000, 100, 15_000), ct); break;
            default: throw new ToolException($"Неизвестное действие {tool}.");
        }

        if (args.Bool("screenshot") == false)
            return ToolResult.Ok("Готово: " + description + "\n" + StateLine(changed: null));
        await Task.Delay(Math.Clamp(args.Int("delay_ms") ?? 700, 100, 10_000), ct);
        var shot = Capture("После: " + description + ".");
        if (unchanged && tool is "computer_click" or "computer_key" or "computer_type" or "computer_scroll" or "computer_drag")
        {
            // Wait for delayed UI changes; never retry the side effect itself.
            await Task.Delay(550, ct);
            shot = Capture("Повторная проверка после действия.");
            if (unchanged) shot += "\nЭффект не подтверждён двумя снимками. Проверь фокус и состояние элемента, не повторяй ввод вслепую.";
        }
        return ToolResult.Ok(shot);
    }

    private static bool IsInputTool(string tool) =>
        tool is "computer_click" or "computer_drag" or "computer_type" or "computer_key";

    /// <summary>
    /// POSITION_CONTRACT: действия, которые адресуются активному окну/координатам снимка. Для них обязателен
    /// свежий computer_screen и тот же активный процесс/окно, что при снимке.
    /// </summary>
    private static bool NeedsFreshScreen(string tool) =>
        IsInputTool(tool) || tool is "computer_move" or "computer_scroll";

    private readonly record struct ForegroundWindow(IntPtr Handle, string Process, string Title, bool Protected);

    private static ForegroundWindow? Foreground()
    {
        var hwnd = GetForegroundWindow();
        if (hwnd == IntPtr.Zero)
            return null;
        GetWindowThreadProcessId(hwnd, out var pid);
        string process;
        if (pid == (uint)Environment.ProcessId)
            process = "conexy";
        else
        {
            try { process = Process.GetProcessById((int)pid).ProcessName; }
            catch (ArgumentException) { return null; }
        }
        var sb = new StringBuilder(256);
        GetWindowText(hwnd, sb, sb.Capacity);
        var title = sb.ToString();
        // FOCUS_AFTER_APPROVAL: визуальный десктоп Conexy — это окно браузера (msedge/chrome), поэтому по
        // процессу его не отличить от обычного браузера. Защищаем по заголовку: ввод в UI самого Conexy
        // (подтверждения, чат) может нажать «разрешить»/отправить сообщение от имени пользователя.
        var protectedWindow = ProtectedProcesses.Contains(process)
                              || pid == (uint)Environment.ProcessId
                              || title.StartsWith(VisualDesktop.WindowTitle, StringComparison.OrdinalIgnoreCase);
        return new ForegroundWindow(hwnd, process, title, protectedWindow);
    }

    /// <summary>
    /// FOCUS_AFTER_APPROVAL: вернуть фокус целевому окну после окна подтверждения. Тот же приём с Alt,
    /// что в WindowTools: Windows не даёт фоновому процессу забрать фокус без него.
    /// </summary>
    private static bool RestoreForeground(IntPtr hwnd)
    {
        if (hwnd == IntPtr.Zero || !IsWindow(hwnd))
            return false;
        if (GetForegroundWindow() == hwnd)
            return true;
        keybd_event(0x12, 0, 0, UIntPtr.Zero);       // Alt down — снимает foreground lock
        keybd_event(0x12, 0, 0x0002, UIntPtr.Zero);  // Alt up
        SetForegroundWindow(hwnd);
        Thread.Sleep(80);
        return GetForegroundWindow() == hwnd;
    }

    /// <summary>Клик по окну самого Conexy (например, по его крестику) не выполняем.</summary>
    private bool ClickHitsOwnWindow(ToolArgs args)
    {
        if (args.Int("x") is null || args.Int("y") is null)
            return false;
        var own = new List<IntPtr>();
        var self = (uint)Environment.ProcessId;
        EnumWindows((hwnd, _) =>
        {
            GetWindowThreadProcessId(hwnd, out var pid);
            if (pid == self && IsWindowVisible(hwnd))
                own.Add(hwnd);
            return true;
        }, IntPtr.Zero);
        // Координаты приходят в пикселях снимка — переводим в экранные той же формулой, что и Point().
        var (sx, sy) = ToScreen(args.Int("x")!.Value, args.Int("y")!.Value);
        foreach (var hwnd in own)
        {
            if (!GetWindowRect(hwnd, out var r))
                continue;
            if (sx >= r.Left && sx <= r.Right && sy >= r.Top && sy <= r.Bottom)
                return true;
        }
        return false;
    }

    /// <summary>Журнал действий на экране: после закрытия окна остаётся след, что именно делал агент.</summary>
    private void ControlLog(string description)
    {
        try
        {
            var dir = ProjectStore.ConfigDir;
            Directory.CreateDirectory(dir);
            var path = Path.Combine(dir, "control.log");
            if (File.Exists(path) && new FileInfo(path).Length > 2 * 1024 * 1024)
                File.WriteAllText(path, string.Empty);
            File.AppendAllText(path, $"{DateTime.Now:yyyy-MM-dd HH:mm:ss} {description}{Environment.NewLine}");
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            // Журнал — не повод ломать действие.
        }
    }

    private static string Describe(string tool, ToolArgs args) => tool switch
    {
        "computer_click" => $"{(args.Str("button") ?? "left") switch { "right" => "Правый клик", "middle" => "Клик колесом", _ => args.Int("clicks") == 2 ? "Двойной клик" : "Клик" }} в ({args.Int("x")}, {args.Int("y")})",
        "computer_move" => $"Курсор в ({args.Int("x")}, {args.Int("y")})",
        "computer_drag" => $"Перетаскивание ({args.Int("x")}, {args.Int("y")}) → ({args.Int("to_x")}, {args.Int("to_y")})",
        "computer_scroll" => $"Прокрутка {(args.Int("amount") ?? -5) switch { < 0 => "вниз", _ => "вверх" }} на {Math.Abs(args.Int("amount") ?? -5)}",
        "computer_type" => $"Набор текста длиной {(args.Str("text") ?? string.Empty).Length} символов",
        "computer_key" => $"Клавиши: {args.Str("keys")}",
        "computer_open" => $"Открыть: {args.Str("target")}",
        "computer_wait" => $"Пауза {args.Int("ms") ?? 1000} мс",
        _ => tool,
    };

    private static string Short(string? text)
    {
        text ??= string.Empty;
        return text.Length <= 80 ? text : text[..80] + "…";
    }

    // ── Снимок экрана ───────────────────────────────────────────────────────

    private bool unchanged;
    private string Capture(string? prefix = null, bool preview = false)
    {
        _originX = GetSystemMetrics(76);
        _originY = GetSystemMetrics(77);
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
            // AGENT_CURSOR: без CAPTUREBLT (0x40000000) в BitBlt не попадает наш оверлей курсоров агентов —
            // иначе движущаяся цветная метка «меняла» кадр, и защита от циклов перестала бы видеть клик в пустоту.
            if (!BitBlt(memory, 0, 0, width, height, screen, _originX, _originY, 0x00CC0020))
                throw new ToolException("Не удалось снять экран (экран заблокирован?).");
            var info = new BITMAPINFOHEADER { biSize = Marshal.SizeOf<BITMAPINFOHEADER>(), biWidth = width, biHeight = -height, biPlanes = 1, biBitCount = 32 };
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

        _scale = Math.Min(1.0, (double)(preview ? 960 : MaxSide) / Math.Max(width, height));
        _shotWidth = Math.Max(1, (int)(width * _scale));
        _shotHeight = Math.Max(1, (int)(height * _scale));
        var rgb = new byte[_shotWidth * _shotHeight * 3];
        for (var y = 0; y < _shotHeight; y++)
        {
            var sy = Math.Min(height - 1, (int)(y / _scale));
            for (var x = 0; x < _shotWidth; x++)
            {
                var src = (sy * width + Math.Min(width - 1, (int)(x / _scale))) * 4;
                var dst = (y * _shotWidth + x) * 3;
                rgb[dst] = pixels[src + 2];
                rgb[dst + 1] = pixels[src + 1];
                rgb[dst + 2] = pixels[src];
            }
        }
        // SCREEN_STATE: отпечаток считается ДО отрисовки курсора — иначе движущийся красный крестик
        // делал бы каждый кадр «изменённым» и защита от циклов не видела бы застывший экран.
        var geometry = (_originX, _originY, width, height);
        if (_desktop != geometry)
        {
            _previousSamples = null;
            _lastFrameBits = null;
            _desktop = geometry;
        }
        var region = DescribeChanges(rgb, _shotWidth, _shotHeight, ref _previousSamples, out var detailChanged);
        var bits = FrameBits(rgb);
        var changed = _lastFrameBits is { } previous ? HammingDistance(bits, previous) > 6 : (bool?)null;
        unchanged = changed == false && !detailChanged;
        _lastFrameBits = bits;
        _shotSeq++;
        // POSITION_CONTRACT: запоминаем окно, к которому относятся координаты и куда уйдёт ввод.
        var shotForeground = Foreground();
        _shotForeground = shotForeground?.Handle ?? IntPtr.Zero;
        _shotForegroundTitle = shotForeground?.Title;
        var cursor = GetCursorPos(out var point)
            ? ToShot(point.X, point.Y, _originX, _originY, _scale, _shotWidth, _shotHeight)
            : null;
        if (cursor is { } tip)
        {
            if (preview)
            {
                MarkElement(rgb, point, tip.X, tip.Y);
                DrawCursor(rgb, tip.X, tip.Y);
                return $"IMAGE_BASE64:image/png:{Convert.ToBase64String(WindowTools.EncodePng(rgb, _shotWidth, _shotHeight))}";
            }
            DrawCursor(rgb, tip.X, tip.Y);
            var caller = ToolCallContext.Current;
            var id = caller?.Agent?.Id ?? "lead";
            var role = caller?.Agent?.Role ?? "Conexy";
            var color = CursorFeed.Snapshot().FirstOrDefault(c => c.AgentId == id)?.Color ?? "#FF8787";
            CursorFeed.Update(new AgentCursorEntry(id, role, color, caller?.Tool ?? "computer_screen",
                tip.X, tip.Y, null, null, changed, DateTime.UtcNow));
        }

        var png = WindowTools.EncodePng(rgb, _shotWidth, _shotHeight);
        var position = cursor is { } c ? $"красный крестик {c.X},{c.Y}" : "позиция курсора неизвестна";
        var note = $"{prefix} Экран {_shotWidth}×{_shotHeight} (координаты для computer_click — в пикселях ЭТОГО снимка; {position}). {region}".Trim();
        // AGENT_CURSOR: остальные агенты на экране видны пользователю цветными метками оверлея, а модели —
        // текстовой легендой: иначе она не знает, что по экрану работает ещё кто-то.
        if (CursorFeed.Legend() is { Length: > 0 } legend)
            note += $" Агенты на экране: {legend}.";
        return $"IMAGE_BASE64:image/png:{Convert.ToBase64String(png)}\n{note}\n{StateLine(changed, cursor?.X, cursor?.Y, bits, detailChanged)}";
    }

    // ── Состояние кадра для защиты от циклов ────────────────────────────────

    /// <summary>
    /// dHash 9×8 по средней яркости ячеек: устойчив к шуму и мелким сдвигам, но различает «экран
    /// действительно изменился» и «экран застыл». Считается до отрисовки курсора.
    /// </summary>
    private ulong FrameBits(byte[] rgb)
    {
        const int cellsX = 9;
        const int cellsY = 8;
        var luma = new double[cellsX, cellsY];
        var counts = new int[cellsX, cellsY];
        for (var y = 0; y < _shotHeight; y++)
        {
            var cy = Math.Min(cellsY - 1, y * cellsY / _shotHeight);
            for (var x = 0; x < _shotWidth; x++)
            {
                var cx = Math.Min(cellsX - 1, x * cellsX / _shotWidth);
                var i = (y * _shotWidth + x) * 3;
                luma[cx, cy] += 0.299 * rgb[i] + 0.587 * rgb[i + 1] + 0.114 * rgb[i + 2];
                counts[cx, cy]++;
            }
        }

        ulong bits = 0;
        var bit = 0;
        for (var y = 0; y < cellsY; y++)
        for (var x = 0; x < cellsX - 1; x++)
        {
            var left = counts[x, y] == 0 ? 0 : luma[x, y] / counts[x, y];
            var right = counts[x + 1, y] == 0 ? 0 : luma[x + 1, y] / counts[x + 1, y];
            if (left < right)
                bits |= 1UL << bit;
            bit++;
        }

        return bits;
    }

    private static int HammingDistance(ulong a, ulong b) => System.Numerics.BitOperations.PopCount(a ^ b);

    /// <summary>Модели и серверу: отпечаток кадра, изменился ли он после действия, и активное окно.</summary>
    private string StateLine(bool? changed, int? cursorX = null, int? cursorY = null, ulong? bits = null, bool detailChanged = false)
    {
        var foreground = Foreground();
        var state = new
        {
            frame = (bits ?? _lastFrameBits)?.ToString("X16"),
            changed,
            detailChanged,
            shot = _shotSeq,
            size = $"{_shotWidth}x{_shotHeight}",
            cursor = cursorX is null ? null : new[] { cursorX.Value, cursorY ?? 0 },
            foreground = foreground?.Process,
            window = Short(foreground?.Title),
        };
        var line = "screen_state:" + JsonSerializer.Serialize(state);
        // TARGET_OBSERVABILITY: добавлено 2026-11-30 — модель видит, где именно она действует; без этого
        // агент «слепо» снимал экран и не понимал, что нужное окно уже открыто и активно.
        if (foreground is { } active && active.Title.Length > 0)
            line += $"\nАктивное окно: «{Short(active.Title)}» ({active.Process}.exe).";
        return line;
    }

    /// <summary>Курсор на снимке — модель видит, куда наведена мышь.</summary>
    internal static (int X, int Y)? ToShot(int x, int y, int left, int top, double scale, int width, int height)
    {
        if (x < left || y < top || width <= 0 || height <= 0) return null;
        return (Math.Min(width - 1, (int)((x - left) * scale)), Math.Min(height - 1, (int)((y - top) * scale)));
    }

    // Мелкие изменения (ввод текста, флажок) не всегда видны грубому хешу всего экрана.
    // Это подсказка модели, а не подтверждение успеха или повод сбрасывать защиту от циклов.
    internal static string DescribeChanges(byte[] rgb, int width, int height, ref byte[]? previous, out bool detailChanged)
    {
        const int stride = 4;
        var length = ((width + stride - 1) / stride) * ((height + stride - 1) / stride);
        var compare = previous?.Length == length;
        if (!compare) previous = new byte[length];
        var samples = previous!;
        int left = width, top = height, right = 0, bottom = 0, count = 0, index = 0;
        for (var y = 0; y < height; y += stride)
        for (var x = 0; x < width; x += stride)
        {
            var i = (y * width + x) * 3;
            var value = (byte)((rgb[i] + 2 * rgb[i + 1] + rgb[i + 2]) / 4);
            if (compare && Math.Abs(value - samples[index]) > 32)
            {
                left = Math.Min(left, x);
                right = Math.Max(right, x);
                top = Math.Min(top, y);
                bottom = y;
                count++;
            }
            samples[index++] = value;
        }
        detailChanged = compare && count >= 4;
        if (!compare) return "";
        if (count < 4) return "Заметных изменений нет. Проверь цель перед повтором.";
        return $"Область изменений ≈ ({left},{top})–({right},{bottom}). Сверь с ожидаемым результатом.";
    }

    [DllImport("user32.dll")] private static extern IntPtr WindowFromPoint(POINT point);
    private void MarkElement(byte[] rgb, POINT point, int x, int y)
    {
        int left = x - 18, right = x + 18, top = y - 14, bottom = y + 14;
        if (GetWindowRect(WindowFromPoint(point), out var r) && r.Right > r.Left && r.Bottom > r.Top &&
            (r.Right - r.Left) * _scale < _shotWidth * .65 && (r.Bottom - r.Top) * _scale < _shotHeight * .5)
        {
            left = (int)((r.Left - _originX) * _scale);
            right = (int)((r.Right - _originX) * _scale);
            top = (int)((r.Top - _originY) * _scale);
            bottom = (int)((r.Bottom - _originY) * _scale);
        }
        for (int i = left; i <= right; i++) { Plot(rgb, i, top); Plot(rgb, i, bottom); }
        for (int i = top; i <= bottom; i++) { Plot(rgb, left, i); Plot(rgb, right, i); }
    }

    private void DrawCursor(byte[] rgb, int cx, int cy)
    {
        for (var d = -7; d <= 7; d++)
        {
            Plot(rgb, cx + d, cy);
            Plot(rgb, cx, cy + d);
        }
    }

    private void Plot(byte[] rgb, int x, int y)
    {
        if (x < 0 || y < 0 || x >= _shotWidth || y >= _shotHeight)
            return;
        var i = (y * _shotWidth + x) * 3;
        rgb[i] = 255;
        rgb[i + 1] = 0;
        rgb[i + 2] = 0;
    }

    // ── Мышь ────────────────────────────────────────────────────────────────

    private (int X, int Y) Point(ToolArgs args, string xName = "x", string yName = "y")
    {
        var x = args.Int(xName) ?? throw new ToolException($"Нужна координата {xName}.");
        var y = args.Int(yName) ?? throw new ToolException($"Нужна координата {yName}.");
        if (_shotWidth == 0)
            throw new ToolException("Сначала сделай снимок экрана (computer_screen) — координаты считаются по нему.");
        if (x < 0 || y < 0 || x >= _shotWidth || y >= _shotHeight)
            throw new ToolException($"Точка ({x}, {y}) вне снимка {_shotWidth}×{_shotHeight}.");
        return ToScreen(x, y);
    }

    /// <summary>Пиксели снимка → пиксели экрана.</summary>
    private (int X, int Y) ToScreen(int x, int y) =>
        (_originX + (int)Math.Round(x / (_scale == 0 ? 1 : _scale)),
         _originY + (int)Math.Round(y / (_scale == 0 ? 1 : _scale)));

    private static void MoveTo((int X, int Y) p)
    {
        var vx = GetSystemMetrics(76);
        var vy = GetSystemMetrics(77);
        var vw = Math.Max(1, GetSystemMetrics(78) - 1);
        var vh = Math.Max(1, GetSystemMetrics(79) - 1);
        SendMouse(0x0001 | 0x8000 | 0x4000, (p.X - vx) * 65535 / vw, (p.Y - vy) * 65535 / vh);
    }

    private void Click(ToolArgs args)
    {
        if (args.Int("x") is not null)
            MoveTo(Point(args));
        Thread.Sleep(60);
        var (down, up) = (args.Str("button") ?? "left").ToLowerInvariant() switch
        {
            "right" => (0x0008u, 0x0010u),
            "middle" => (0x0020u, 0x0040u),
            _ => (0x0002u, 0x0004u),
        };
        var clicks = Math.Clamp(args.Int("clicks") ?? 1, 1, 3);
        for (var i = 0; i < clicks; i++)
        {
            SendMouse(down);
            SendMouse(up);
            Thread.Sleep(40);
        }
    }

    private void Drag(ToolArgs args)
    {
        var from = Point(args);
        var to = Point(args, "to_x", "to_y");
        MoveTo(from);
        Thread.Sleep(80);
        SendMouse(0x0002);
        for (var step = 1; step <= 12; step++)
        {
            MoveTo((from.X + (to.X - from.X) * step / 12, from.Y + (to.Y - from.Y) * step / 12));
            Thread.Sleep(20);
        }
        SendMouse(0x0004);
    }

    private void Scroll(ToolArgs args)
    {
        if (args.Int("x") is not null)
            MoveTo(Point(args));
        var amount = Math.Clamp(args.Int("amount") ?? -5, -50, 50);
        SendMouse(0x0800, 0, 0, (uint)(amount * 120));
    }

    // ── Клавиатура ──────────────────────────────────────────────────────────

    private static async Task TypeAsync(ToolArgs args, CancellationToken ct)
    {
        var text = args.Required("text", "computer_type");
        if (text.Length > MaxTextLength)
            throw new ToolException($"Слишком длинный текст (больше {MaxTextLength} символов) — раздели на части.");
        foreach (var ch in text.Replace("\r\n", "\n"))
        {
            ct.ThrowIfCancellationRequested();
            if (ch == '\n')
            {
                SendVk(0x0D, false);
                SendVk(0x0D, true);
            }
            else
            {
                SendUnicode(ch, false);
                SendUnicode(ch, true);
            }
            await Task.Delay(8, ct);
        }
        if (args.Bool("enter") == true)
        {
            SendVk(0x0D, false);
            SendVk(0x0D, true);
        }
    }

    private static async Task KeysAsync(string keys, CancellationToken ct)
    {
        var combos = keys.Split([' ', ','], StringSplitOptions.RemoveEmptyEntries)
            .Select(token => token.Split('+', StringSplitOptions.RemoveEmptyEntries).Select(VirtualKey).ToList())
            .ToList();
        if (combos.Count is 0 or > 20 || combos.Any(c => c.Count is 0 or > 4))
            throw new ToolException("Нужно 1–20 сочетаний, например \"CTRL+L\", \"WIN\", \"ALT+TAB\", \"ENTER\". Текст набирай через computer_type.");
        foreach (var combo in combos)
        {
            foreach (var key in combo)
                SendVk(key, false);
            await Task.Delay(50, ct);
            foreach (var key in Enumerable.Reverse(combo))
                SendVk(key, true);
            await Task.Delay(120, ct);
        }
    }

    private static ushort VirtualKey(string name)
    {
        var n = name.Trim().ToUpperInvariant();
        if (n.Length == 1 && n[0] is >= 'A' and <= 'Z' or >= '0' and <= '9')
            return n[0];
        if (n.Length is 2 or 3 && n[0] == 'F' && int.TryParse(n[1..], out var f) && f is >= 1 and <= 24)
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
            "WIN" or "WINDOWS" or "META" or "CMD" => 0x5B,
            "UP" => 0x26,
            "DOWN" => 0x28,
            "LEFT" => 0x25,
            "RIGHT" => 0x27,
            "HOME" => 0x24,
            "END" => 0x23,
            "PAGEUP" => 0x21,
            "PAGEDOWN" => 0x22,
            "INSERT" or "INS" => 0x2D,
            "DELETE" or "DEL" => 0x2E,
            "PRINTSCREEN" => 0x2C,
            "CAPSLOCK" => 0x14,
            "VOLUMEUP" => 0xAF,
            "VOLUMEDOWN" => 0xAE,
            "MUTE" => 0xAD,
            "PLAYPAUSE" => 0xB3,
            "-" or "MINUS" => 0xBD,
            "=" or "PLUS" => 0xBB,
            "." or "PERIOD" => 0xBE,
            "," or "COMMA" => 0xBC,
            _ => throw new ToolException($"Неизвестная клавиша «{name}». Можно: A–Z, 0–9, F1–F24, ESC, ENTER, SPACE, TAB, BACKSPACE, DELETE, SHIFT, CTRL, ALT, WIN, стрелки, HOME/END, PAGEUP/PAGEDOWN, VOLUMEUP/DOWN, MUTE."),
        };
    }

    // ── Открыть программу / сайт / файл ─────────────────────────────────────

    // COMPUTER_OPEN_GUARD: добавлено 2026-11-29 — раньше цель уходила прямо в ShellExecute: агент мог
    // открыть `\\чужой-хост\шара`, `file:`, произвольный обработчик протокола — то есть выполнить код или
    // дотянуться до сети без вопроса, а в режиме полного доступа вообще молча. Теперь цель сначала
    // классифицируется, и разрешены только безопасные формы.
    // COMPUTER_OPEN_APPROVAL: добавлено 2026-12-05 (аудит D1) — классификация сама по себе не защищает
    // от ярлыков и ассоциаций, поэтому всё, что может запустить код, дополнительно подтверждается.
    /// <summary>Как открывается проверенная цель computer_open.</summary>
    public enum ComputerOpenKind
    {
        /// <summary>Обычный адрес сайта (http/https).</summary>
        WebUrl,
        /// <summary>Почтовая ссылка mailto:.</summary>
        Mailto,
        /// <summary>Существующий локальный файл или папка.</summary>
        LocalPath,
        /// <summary>Имя программы/обработчик без схемы — открывается через меню «Пуск».</summary>
        Arbitrary,
    }

    /// <summary>
    /// COMPUTER_OPEN_GUARD: разобранная и допущенная классификатором цель. Отдельного подтверждения у цели
    /// больше нет: после классификации она открывается сразу (COMPUTER_OPEN_PREAUTHORIZED).
    /// </summary>
    public readonly record struct ComputerOpenTarget(
        ComputerOpenKind Kind,
        string Launch);

    /// <summary>
    /// COMPUTER_OPEN_GUARD: разбирает цель computer_open и решает, можно ли её открывать.
    /// Разрешены только http(s), mailto и существующий локальный файл/папка. UNC-пути, схема
    /// <c>file:</c> и незнакомые схемы (<c>ms-settings:</c>, <c>steam:</c>, …) отклоняются: через
    /// ShellExecute они уходят произвольному обработчику и могут выполнить код или открыть сетевой
    /// ресурс. Голое имя программы («telegram») и исполняемый файл допустимы: открытие предварительно
    /// разрешено инструкцией пользователя (COMPUTER_OPEN_PREAUTHORIZED), поэтому подтверждения у цели
    /// нет — небезопасные формы по-прежнему отклоняются здесь.
    /// </summary>
    public static bool TryClassifyOpenTarget(string? rawTarget, string root, out ComputerOpenTarget target, out string? error)
    {
        target = default;
        error = null;

        var value = (rawTarget ?? string.Empty).Trim();
        if (value.Length == 0)
        {
            error = "Нужна цель: адрес сайта (http/https), mailto: или путь к существующему файлу или папке.";
            return false;
        }
        if (value.Length > 2048)
        {
            error = "Слишком длинная цель для открытия.";
            return false;
        }
        if (value.Any(char.IsControl))
        {
            error = "В цели есть управляющие символы — открытие отменено.";
            return false;
        }

        // UNC (\\хост\шара, //хост/шара): ShellExecute открывает ресурс чужим обработчиком, в том числе
        // исполняемые файлы с сетевого хоста. Такие цели не открываем никогда.
        if (value.StartsWith(@"\\", StringComparison.Ordinal) || value.StartsWith("//", StringComparison.Ordinal))
        {
            error = "Сетевые пути (\\\\хост\\ресурс) запрещены: открывай только локальные файлы и адреса http(s).";
            return false;
        }

        // file: — это не «локальный путь», а схема, которая уходит обработчику по ассоциации.
        if (value.StartsWith("file:", StringComparison.OrdinalIgnoreCase))
        {
            error = "Схема file: запрещена — передай путь к локальному файлу (например, C:\\путь\\файл.pdf).";
            return false;
        }

        if (TryOpenScheme(value, out var scheme))
        {
            if (scheme is "http" or "https")
            {
                if (!Uri.TryCreate(value, UriKind.Absolute, out var http) || string.IsNullOrWhiteSpace(http.Host))
                {
                    error = "Некорректный адрес сайта.";
                    return false;
                }
                target = new ComputerOpenTarget(ComputerOpenKind.WebUrl, value);
                return true;
            }

            // mailto: разрешён осознанно: он лишь открывает почтовый клиент с заполненными полями,
            // письмо отправляет человек.
            if (scheme == "mailto")
            {
                if (!Uri.TryCreate(value, UriKind.Absolute, out var mail) || !mail.Scheme.Equals("mailto", StringComparison.OrdinalIgnoreCase))
                {
                    error = "Некорректный mailto-адрес.";
                    return false;
                }
                target = new ComputerOpenTarget(ComputerOpenKind.Mailto, value);
                return true;
            }

            error = $"Схема «{scheme}:» не разрешена. Можно http(s)://, mailto:, существующий локальный файл/папку или имя программы.";
            return false;
        }

        var localPath = ResolveLocalPath(value, root);
        if (localPath is not null)
        {
            // SECRET_PATHS: настройки клиента (ключ, токены) и профили браузеров нельзя открывать даже
            // визуально — агент снимет экран и прочитает секрет из окна.
            if (CommandPolicy.SecretPathReason(localPath) is { } secret)
            {
                error = secret;
                return false;
            }

            var isFile = File.Exists(localPath);
            var isDirectory = Directory.Exists(localPath);
            if (isFile || isDirectory)
            {
                target = new ComputerOpenTarget(ComputerOpenKind.LocalPath, localPath);
                return true;
            }
        }

        // Похоже на путь, но файла нет: в меню «Пуск» такое набирать нельзя (набранный текст мог бы
        // оказаться командой), поэтому честно сообщаем, что цели нет.
        if (LooksLikePath(value))
        {
            error = $"Файл или папка не найдены: {value}";
            return false;
        }

        // Имя программы или обработчик без схемы («telegram», «calc»): открываем как человек через
        // «Пуск». COMPUTER_OPEN_PREAUTHORIZED: подтверждения нет — пользователь попросил открыть сам,
        // а небезопасные формы (UNC, file:, незнакомые схемы, несуществующие пути) отклонены выше.
        target = new ComputerOpenTarget(ComputerOpenKind.Arbitrary, value);
        return true;
    }

    /// <summary>Схема в начале цели; <c>C:\…</c> схемой не считается (это диск).</summary>
    private static bool TryOpenScheme(string value, out string scheme)
    {
        scheme = string.Empty;
        var colon = value.IndexOf(':');
        if (colon <= 1)
            return false;
        var candidate = value[..colon];
        if (candidate.Length > 32 || !char.IsAsciiLetter(candidate[0]))
            return false;
        if (!candidate.All(c => char.IsAsciiLetterOrDigit(c) || c is '+' or '.' or '-'))
            return false;
        scheme = candidate.ToLowerInvariant();
        return true;
    }

    private static readonly string[] SafeDocumentExtensions =
    [
        // Documents and media: ShellExecute shows them in a viewer, it does not run code.
        ".pdf", ".txt", ".md", ".rtf", ".csv", ".doc", ".docx", ".xls", ".xlsx", ".ppt", ".pptx",
        ".odt", ".ods", ".odp", ".png", ".jpg", ".jpeg", ".gif", ".webp", ".bmp", ".ico",
        ".mp3", ".wav", ".ogg", ".mp4", ".webm", ".mkv", ".mov", ".avi", ".zip", ".7z", ".rar",
    ];

    /// <summary>
    /// COMPUTER_OPEN_APPROVAL: цели computer_open, которые запускают код и потому требуют отдельного
    /// подтверждения. Каталоги, сайты и обычные документы открываются сразу (это просмотр); файлы,
    /// которые Windows запускает по ассоциации (ярлыки .lnk/.url, .hta, .jse, .msi …), и голые имена
    /// программ из «Пуска» — только после согласия. Список запрещённых расширений не используется:
    /// ассоциацию может получить любой файл, поэтому разрешаем явный белый список документов.
    /// </summary>
    public static bool NeedsOpenApproval(ComputerOpenTarget target) => target.Kind switch
    {
        ComputerOpenKind.WebUrl or ComputerOpenKind.Mailto => false,
        ComputerOpenKind.Arbitrary => true,
        ComputerOpenKind.LocalPath => !Directory.Exists(target.Launch) && !IsSafeDocumentTarget(target.Launch),
        _ => true,
    };

    private static bool IsSafeDocumentTarget(string path) =>
        SafeDocumentExtensions.Contains(Path.GetExtension(path), StringComparer.OrdinalIgnoreCase);

    private static string? ResolveLocalPath(string value, string root)
    {
        try
        {
            if (Path.IsPathFullyQualified(value))
                return Path.GetFullPath(value);
            if (!LooksLikePath(value))
                return null;
            var baseDir = string.IsNullOrWhiteSpace(root) ? Directory.GetCurrentDirectory() : root;
            return Path.GetFullPath(Path.Combine(baseDir, value));
        }
        catch (Exception ex) when (ex is ArgumentException or NotSupportedException or PathTooLongException or IOException)
        {
            return null;
        }
    }

    private static bool LooksLikePath(string value) =>
        value.Contains('\\') || value.Contains('/') || value.StartsWith('.') || Path.IsPathFullyQualified(value);

    private static async Task OpenAsync(ComputerOpenTarget target, CancellationToken ct)
    {
        // COMPUTER_OPEN_APPROVAL: подтверждение запрашивается ДО вызова этого метода (RunAsync),
        // поэтому здесь его нет. Безопасность держится на классификаторе TryClassifyOpenTarget и на
        // NeedsOpenApproval: UNC-пути, file:, незнакомые схемы и секретные пути отклоняются, а всё,
        // что ShellExecute может выполнить как код, доходит сюда только с согласия пользователя.
        if (target.Kind == ComputerOpenKind.Arbitrary)
        {
            await OpenViaStartMenuAsync(target.Launch, ct);
            return;
        }

        try
        {
            Process.Start(new ProcessStartInfo(target.Launch) { UseShellExecute = true })?.Dispose();
        }
        catch (Exception ex) when (ex is Win32Exception or InvalidOperationException or FileNotFoundException)
        {
            throw new ToolException(
                $"Не удалось открыть «{target.Launch}»: {ex.Message}. Опиши, что нужно открыть, и предложи другой способ.");
        }
    }

    /// <summary>Открывает голое имя программы через меню «Пуск» (как это делает человек).</summary>
    private static async Task OpenViaStartMenuAsync(string target, CancellationToken ct)
    {
        // OPEN_TYPING_GUARD: текст в «Пуска» набираем только если меню действительно открылось. Иначе символы
        // ушли бы в активное окно (например, в консоль Conexy), и Enter превратил бы их в команду.
        var before = Foreground();
        SendVk(0x5B, false);
        SendVk(0x5B, true);
        await Task.Delay(800, ct);
        var after = Foreground();
        if (after is { Protected: true } || after?.Handle == before?.Handle)
            throw new ToolException(
                $"Не удалось открыть «{target}»: меню «Пуск» не появилось, и набирать текст в активное окно " +
                $"({after?.Process ?? "?"}) опасно для самого Conexy. Открой программу сам, затем повтори действие на экране.");

        foreach (var ch in target)
        {
            SendUnicode(ch, false);
            SendUnicode(ch, true);
            await Task.Delay(10, ct);
        }
        await Task.Delay(900, ct);
        SendVk(0x0D, false);
        SendVk(0x0D, true);
    }

    // ── WinAPI ──────────────────────────────────────────────────────────────

    private static bool _dpiAware;

    private static void EnsureDpiAware()
    {
        if (_dpiAware)
            return;
        // Без этого на экранах с масштабом 125–200% координаты мыши и снимка расходятся.
        SetProcessDpiAwarenessContext(new IntPtr(-4));
        _dpiAware = true;
    }

    private static bool FailsafeTriggered() => GetCursorPos(out var p)
        && p.X <= GetSystemMetrics(76) + 1 && p.Y <= GetSystemMetrics(77) + 1;

    private static void SendMouse(uint flags, int dx = 0, int dy = 0, uint data = 0)
    {
        var input = new INPUT { type = 0, mi = new MOUSEINPUT { dx = dx, dy = dy, mouseData = data, dwFlags = flags } };
        SendInput(1, [input], Marshal.SizeOf<INPUT>());
    }

    private static void SendVk(ushort vk, bool up)
    {
        var extended = vk is >= 0x21 and <= 0x2E or 0x5B;
        var input = new INPUT
        {
            type = 1,
            ki = new KEYBDINPUT { wVk = vk, wScan = (ushort)MapVirtualKey(vk, 0), dwFlags = (up ? 0x0002u : 0) | (extended ? 0x0001u : 0) },
        };
        SendInput(1, [input], Marshal.SizeOf<INPUT>());
    }

    private static void SendUnicode(char ch, bool up)
    {
        var input = new INPUT { type = 1, ki = new KEYBDINPUT { wVk = 0, wScan = ch, dwFlags = 0x0004u | (up ? 0x0002u : 0) } };
        SendInput(1, [input], Marshal.SizeOf<INPUT>());
    }

    [StructLayout(LayoutKind.Sequential)] private struct POINT { public int X, Y; }
    [StructLayout(LayoutKind.Sequential)] private struct RECT { public int Left, Top, Right, Bottom; }

    private delegate bool EnumWindowsProc(IntPtr hwnd, IntPtr lParam);

    [DllImport("user32.dll")] private static extern IntPtr GetForegroundWindow();
    [DllImport("user32.dll")] private static extern uint GetWindowThreadProcessId(IntPtr hwnd, out uint pid);
    [DllImport("user32.dll", CharSet = CharSet.Unicode, EntryPoint = "GetWindowTextW")] private static extern int GetWindowText(IntPtr hwnd, StringBuilder text, int max);
    [DllImport("user32.dll")] private static extern bool EnumWindows(EnumWindowsProc callback, IntPtr lParam);
    [DllImport("user32.dll")] private static extern bool IsWindowVisible(IntPtr hwnd);
    [DllImport("user32.dll")] private static extern bool GetWindowRect(IntPtr hwnd, out RECT rect);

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
        [FieldOffset(8)] public MOUSEINPUT mi;
    }

    [DllImport("user32.dll")] private static extern int GetSystemMetrics(int index);
    [DllImport("user32.dll")] private static extern bool GetCursorPos(out POINT point);
    // FOCUS_AFTER_APPROVAL: возврат фокуса целевому окну после окна подтверждения.
    [DllImport("user32.dll")] private static extern bool SetForegroundWindow(IntPtr hwnd);
    [DllImport("user32.dll")] private static extern void keybd_event(byte vk, byte scan, uint flags, UIntPtr extra);
    [DllImport("user32.dll")] private static extern bool IsWindow(IntPtr hwnd);
    [DllImport("user32.dll")] private static extern uint SendInput(uint count, INPUT[] inputs, int size);
    [DllImport("user32.dll", EntryPoint = "MapVirtualKeyW")] private static extern uint MapVirtualKey(uint code, uint mapType);
    [DllImport("user32.dll")] private static extern bool SetProcessDpiAwarenessContext(IntPtr value);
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
