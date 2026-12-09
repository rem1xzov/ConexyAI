using System.Diagnostics;
using System.Globalization;
using System.Net.Http;
using System.Net.WebSockets;
using System.Runtime.InteropServices;
using System.Text;
using System.Text.Json;

namespace ConexyAI.Desktop;

// ISLAND_WINDOW: компаньон демона. КАК СТАРЫЙ BUBBLE: видимой «оконной» сущности не существует —
// есть только сам островок поверх всех приложений по центру сверху.
//
// Браузер запускается HEADLESS (окна нет вообще): страница /island рисует островок, а демон
// покадрово снимает её (CDP Page.captureScreenshot) и выводит в НАТИВное layered-окно без рамки,
// без задачи в панели задач и без Alt+Tab — ровно как WinForms-круг пузырька, только с веб-дизайном.
// Прозрачность попиксельная (UpdateLayeredWindow + альфа): вокруг островка виден рабочий стол,
// клики по прозрачным пикселям уходят в приложения под ним. Мышь/клавиатура/колесо пересылаются
// в headless-страницу через CDP, поэтому чат, полка и Мастерская работают как в превью.
internal static class IslandWindow
{
    public const string WindowTitle = "ConexyAI Island";
    public const string Route = "/island";

    private const string MutexName = @"Local\ConexyAI-Island";
    private const string ProfileFolderName = "island-window";
    private const string NativeClass = "ConexyIslandLayer";

    private const int GwlStyle = -16;
    private const int WmClose = 0x0010;
    private const int WmDestroy = 0x0002;
    private const int WmNcLButtonDown = 0x00A1;
    private const int HtCaption = 2;
    private const int WmLButtonDown = 0x0201;
    private const int WmLButtonUp = 0x0202;
    private const int WmRButtonDown = 0x0204;
    private const int WmRButtonUp = 0x0205;
    private const int WmMouseWheel = 0x020A;
    private const int WmKeyDown = 0x0100;
    private const int WmKeyUp = 0x0101;
    private const int WmChar = 0x0102;
    private const int WmSetCursor = 0x0020;
    private const int WmMouseActivate = 0x0021;
    private static readonly IntPtr ArrowCursor = LoadCursor(IntPtr.Zero, new IntPtr(32512));
    private const uint SwpNoActivate = 0x0010;
    private const uint SwpNoMove = 0x0002;
    private const uint SwpNoSize = 0x0001;
    private const uint SwpNoZOrder = 0x0004;
    private const uint SwpShowWindow = 0x0040;
    private const int SwShowNoActivate = 4;
    private const uint UlwAlpha = 0x00000002;
    private const uint WsExLayered = 0x00080000;
    private const uint WsExToolWindow = 0x00000080;
    private const uint WsExTopmost = 0x00000008;
    private const uint WsExAppWindow = 0x00040000;
    private const int GwlExStyle = -20;
    private const uint WsPopup = 0x80000000;
    private const int VkLeftButton = 0x01;
    private const int VkRightButton = 0x02;
    private static readonly IntPtr HwndTopmost = new(-1);

    private static readonly object Sync = new();
    private static readonly object LogSync = new();
    private static Mutex? _mutex;
    private static CancellationTokenSource? _cts;
    private static Task? _task;
    private static Process? _browser;
    private static IntPtr _native;
    private static Thread? _nativeThread;
    private static Action? _quit;
    private static volatile bool _dragging;
    private static volatile bool _shown;
    private static volatile bool _geomLogged;
    private static volatile bool _paintErrorLogged;
    private static int _frames;
    private static int _browserPid;
    // SCREENCAST: кадры страницы приходят событиями Page.screencastFrame (compositor сам решает,
    // когда рисовать) — это в разы дешевле, чем Page.captureScreenshot на каждый кадр.
    private static readonly object FrameSync = new();
    private static byte[]? _frameJpeg;
    private static int _frameSession;
    private static int _frameSerial;
    private static WindowMapping? _mapping;
    private static readonly object MapSync = new();
    private static readonly System.Collections.Concurrent.ConcurrentQueue<string> _input = new();
    private static Geometry? _geom;
    private static readonly object GeomSync = new();

    private readonly record struct WindowMapping(int Left, int Top, double Dpr);
    private readonly record struct Geometry(
        double Dpr, int Iw, int Ih, double X, double Y, double W, double H,
        double[]? Outline, double[]? Drop, double Sx, double Sy, double Sw, double Sh, double Rad);

    public static string LogPath => Path.Combine(ProjectStore.ConfigDir, "island-window.log");
    public static string ProfileDir => Path.Combine(ProjectStore.ConfigDir, ProfileFolderName);
    public static bool IsSupported => OperatingSystem.IsWindows() && VisualDesktop.FindBrowser() is not null;

    public static bool IsRunning
    {
        get { lock (Sync) return _task is { IsCompleted: false }; }
    }

    public static string Describe()
    {
        var enabled = ClientConfig.LoadIslandEnabled();
        var browser = OperatingSystem.IsWindows() ? VisualDesktop.FindBrowser() : null;
        return string.Join("\n  ", new List<string>
        {
            enabled
                ? "Островок: включён (висит поверх всех приложений по центру сверху, без окна)."
                : "Островок: выключен. Включить: /island on.",
            IsRunning ? "Островок работает." : "Островок остановлен — /island on поднимет его.",
            browser is null ? "Edge/Chrome не найден." : "Браузер (за экраном): " + browser,
            "Профиль: " + ProfileDir,
            "Журнал: " + LogPath,
        });
    }

    public static void Start(ServerClient? server, CancellationToken ct, Action? quit = null)
    {
        if (!OperatingSystem.IsWindows())
            return;
        if (!ClientConfig.LoadIslandEnabled())
        {
            Log("островок выключен (/island on включает)");
            return;
        }
        lock (Sync)
        {
            if (_task is { IsCompleted: false })
                return;
            try
            {
                EnsureDpiAware();
                _mutex = new Mutex(initiallyOwned: false, MutexName);
                var owned = false;
                try { owned = _mutex.WaitOne(0); }
                catch (AbandonedMutexException) { owned = true; }
                if (!owned)
                {
                    _mutex.Dispose();
                    _mutex = null;
                    Log("островок уже обслуживает другой процесс клиента");
                    return;
                }
            }
            catch (Exception ex) when (ex is UnauthorizedAccessException or IOException or NotSupportedException)
            {
                Log("мьютекс недоступен: " + ex.GetType().Name);
            }
            _quit = quit;
            _cts = CancellationTokenSource.CreateLinkedTokenSource(ct);
            var token = _cts.Token;
            _task = Task.Run(() => RunAsync(server, token), CancellationToken.None);
            Log("островок: цикл запущен (браузер за экраном + нативное layered-окно)");
        }
    }

    public static void Stop()
    {
        CancellationTokenSource? cts;
        Task? task;
        lock (Sync)
        {
            cts = _cts;
            task = _task;
            _cts = null;
            _task = null;
        }
        try { cts?.Cancel(); } catch (ObjectDisposedException) { }
        KillBrowser();
        DestroyNative();
        ClearState();
        try { cts?.Dispose(); } catch (ObjectDisposedException) { }
        ReleaseMutex();
        if (task is { IsCompleted: false })
            Log("островок остановлен");
    }

    private static async Task RunAsync(ServerClient? server, CancellationToken ct)
    {
        var retryDelay = TimeSpan.FromSeconds(3);
        try
        {
            while (!ct.IsCancellationRequested)
            {
                var connected = false;
                try { connected = await RunOnceAsync(server, ct); }
                catch (OperationCanceledException) when (ct.IsCancellationRequested) { break; }
                catch (Exception ex) { Log("островок: " + ex.GetType().Name + ": " + ex.Message); }
                if (ct.IsCancellationRequested)
                    break;
                if (!ClientConfig.LoadIslandEnabled())
                    break;
                retryDelay = connected ? TimeSpan.FromSeconds(3) : TimeSpan.FromSeconds(Math.Min(60, retryDelay.TotalSeconds * 2));
                try { await Task.Delay(retryDelay, ct); }
                catch (OperationCanceledException) { break; }
            }
        }
        finally
        {
            KillBrowser();
            DestroyNative();
            ClearState();
            ReleaseMutex();
        }
    }

    private static async Task<bool> RunOnceAsync(ServerClient? server, CancellationToken ct)
    {
        KillStaleBrowserFromPidFile();
        if (await TryAdoptAsync(ct))
            return true;

        var browser = FindHeadlessBrowser();
        if (browser is null)
        {
            Log("Edge/Chrome не найден — островок не открыть");
            return false;
        }
        DropStaleDevToolsPort();
        var profile = ProfileDir;
        Directory.CreateDirectory(profile);
        var handoff = server is null ? null : await server.CreateVisualHandoffAsync(ct);
        var url = BuildUrl(server?.BaseUrl, handoff);
        var screenWidth = GetSystemMetrics(0);
        var screenHeight = GetSystemMetrics(1);

        var start = new ProcessStartInfo
        {
            FileName = browser,
            UseShellExecute = false,
            CreateNoWindow = true,
            RedirectStandardOutput = true,
            RedirectStandardError = true,
            RedirectStandardInput = true,
        };
        // BROWSER_HIDDEN: окно браузера не должно быть видно НИКОГДА — ни на экране, ни в панели задач,
        // ни в Alt+Tab. Оно создаётся за экраном (-32000,-32000), помечается WS_EX_TOOLWINDOW и не
        // показывается; страница при этом живёт и рисуется, а в нативное layered-окно уходят только
        // пиксели островка (если кадр непрозрачный — силуэт вырезается маской).
        start.ArgumentList.Add("--app=" + url);
        start.ArgumentList.Add("--window-position=-32000,-32000");
        start.ArgumentList.Add("--disable-dev-shm-usage");
        start.ArgumentList.Add("--no-sandbox");
        // Инвариант раскладки: 1 CSS px страницы = 1 физический px экрана. Иначе окно островка
        // уезжает на позицию box*dpr при вьюпорте в DIP-пикселях.
        // FPS_LIMIT_OFF: снимаем ограничение компоситора (60 Гц) — screencast и rAF страницы идут
        // со скоростью отрисовки, а не по vsync скрытого окна.
        start.ArgumentList.Add("--disable-frame-rate-limit");
        start.ArgumentList.Add("--disable-gpu-vsync");
        start.ArgumentList.Add("--force-device-scale-factor=1");
        start.ArgumentList.Add("--user-data-dir=" + profile);
        // MP: вьюпорт меньше экрана — screencast-кадры меньше, декодируются быстрее (fps выше).
        var viewportWidth = Math.Min(screenWidth, 1440);
        var viewportHeight = Math.Min(screenHeight, 900);
        start.ArgumentList.Add("--window-size=" + viewportWidth.ToString(CultureInfo.InvariantCulture) + "," + viewportHeight.ToString(CultureInfo.InvariantCulture));
        start.ArgumentList.Add("--no-first-run");
        start.ArgumentList.Add("--no-default-browser-check");
        start.ArgumentList.Add("--disable-sync");
        start.ArgumentList.Add("--disable-session-crashed-bubble");
        start.ArgumentList.Add("--remote-debugging-port=0");
        start.ArgumentList.Add("--hide-scrollbars");
        // BROWSER_ALIVE: без этих флагов окно за экраном считается «occluded», rAF замирает и островок
        // не присылает геометрию (страница «подключена», но ничего не происходит).
        start.ArgumentList.Add("--disable-backgrounding-occluded-windows");
        start.ArgumentList.Add("--disable-renderer-backgrounding");
        start.ArgumentList.Add("--disable-background-timer-throttling");
        start.ArgumentList.Add("--disable-features=CalculateNativeWinOcclusion,msEdgeFirstRunExperience,msEdgeSyncPromo,msEdgeSidebarV2");

        Process process;
        try
        {
            process = Process.Start(start)!;
            lock (Sync) _browser = process;
            _browserPid = process.Id;
            try { File.WriteAllText(Path.Combine(ProfileDir, "browser.pid"), process.Id.ToString(CultureInfo.InvariantCulture)); }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException) { }
            DrainAsync(process.StandardOutput);
            DrainAsync(process.StandardError);
            Log("браузер островка запущен (окно за экраном) pid=" + process.Id);
        }
        catch (Exception ex) when (ex is IOException or System.ComponentModel.Win32Exception or InvalidOperationException)
        {
            Log("не удалось запустить браузер: " + ex.GetType().Name);
            return false;
        }

        try
        {
            var port = await WaitForDevToolsPortAsync(process, ct);
            if (port <= 0)
            {
                Log("браузер не поднял devtools-порт");
                return false;
            }
            var wsUrl = await FindPageAsync(port, process, ct);
            if (wsUrl is null)
            {
                Log("страница островка не найдена");
                return false;
            }
            return await ControlAsync(wsUrl, screenWidth, ct);
        }
        catch (OperationCanceledException) when (ct.IsCancellationRequested)
        {
            return false;
        }
        finally
        {
            KillBrowser();
            DestroyNative();
            ClearState();
        }
    }

    private static async Task<bool> TryAdoptAsync(CancellationToken ct)
    {
        var portFile = Path.Combine(ProfileDir, "DevToolsActivePort");
        if (!File.Exists(portFile))
            return false;
        var port = await ReadDevToolsPortAsync(portFile, ct);
        if (port <= 0 || !IsPortAlive(port))
        {
            DropStaleDevToolsPort();
            return false;
        }
        var wsUrl = await FindPageAsync(port, process: null, ct, attempts: 5);
        if (wsUrl is null)
        {
            DropStaleDevToolsPort();
            return false;
        }
        Log("подключаюсь к уже работающему браузеру островка");
        return await ControlAsync(wsUrl, GetSystemMetrics(0), ct);
    }

    private static async Task<bool> ControlAsync(string wsUrl, int screenWidth, CancellationToken ct)
    {
        using var runCts = CancellationTokenSource.CreateLinkedTokenSource(ct);
        var runToken = runCts.Token;
        await using var cdp = await CdpClient.ConnectAsync(wsUrl, runToken);
        if (cdp is null)
        {
            Log("не удалось подключиться к странице островка");
            return false;
        }
        await cdp.SendAsync("{\"id\":1,\"method\":\"Runtime.enable\"}", runToken);
        await cdp.SendAsync("{\"id\":2,\"method\":\"Page.enable\"}", runToken);
        // Прозрачная подложка кадра: иначе скриншот приходит с непрозрачным фоном, и layered-окно
        // закрашивает прямоугольник вокруг островка.
        await cdp.SendAsync("{\"id\":3,\"method\":\"Emulation.setDefaultBackgroundColorOverride\",\"params\":{\"color\":{\"r\":0,\"g\":0,\"b\":0,\"a\":0}}}", runToken);
        Log("страница островка подключена");
        HideBrowserWindow();

        var pumpClosed = cdp.StartPump(message => HandleMessage(message, runCts));
        Log("pump запущен");

        using var watchCts = CancellationTokenSource.CreateLinkedTokenSource(runToken);
        StartNativeWindow();
        var mirror = MirrorAsync(cdp, screenWidth, watchCts.Token);
        var input = InputAsync(cdp, watchCts.Token);
        var closed = pumpClosed;
        try
        {
            await closed.WaitAsync(runToken);
            Log("страница островка закрылась");
        }
        catch (OperationCanceledException) when (runToken.IsCancellationRequested) { }
        finally
        {
            watchCts.Cancel();
            try { await mirror; } catch (OperationCanceledException) { }
            try { await input; } catch (OperationCanceledException) { }
        }
        return true;
    }

    // ── Нативное layered-окно: единственная видимая сущность. Без рамки, без задачи, без Alt+Tab. ──

    /// <summary>
    /// BROWSER_HIDDEN: окно браузера не должно быть видно НИКОГДА — ни на экране, ни в панели задач,
    /// ни в Alt+Tab. Держим его за экраном (-32000,-32000) и помечаем WS_EX_TOOLWINDOW. Страница при
    /// этом живёт и рисуется (флаги occlusion/backgrounding выше), а в нативное окно уходят только
    /// пиксели островка.
    /// </summary>
    private static void HideBrowserWindow()
    {
        var pid = _browserPid;
        if (pid <= 0)
            return;
        IntPtr found = IntPtr.Zero;
        EnumWindows((hwnd, _) =>
        {
            GetWindowThreadProcessId(hwnd, out var windowPid);
            if (windowPid != pid || !IsWindowVisible(hwnd))
                return true;
            var cls = new System.Text.StringBuilder(256);
            GetClassName(hwnd, cls, cls.Capacity);
            if (!cls.ToString().StartsWith("Chrome_WidgetWin_1", StringComparison.Ordinal))
                return true;
            found = hwnd;
            return false;
        }, IntPtr.Zero);
        if (found == IntPtr.Zero)
        {
            Log("окно браузера не найдено, чтобы спрятать (pid=" + pid + ")");
            return;
        }
        var ex = GetWindowLongPtr(found, GwlExStyle).ToInt64();
        ex |= WsExToolWindow;
        ex &= ~WsExAppWindow;
        SetWindowLongPtr(found, GwlExStyle, new IntPtr(ex));
        SetWindowPos(found, IntPtr.Zero, -32000, -32000, 0, 0, SwpNoSize | SwpNoZOrder | SwpNoActivate);
        Log("окно браузера убрано с экрана/панели задач hwnd=" + found);
    }

    private static void StartNativeWindow()
    {
        if (_nativeThread is { IsAlive: true })
            return;
        _nativeThread = new Thread(() =>
        {
            try
            {
                var wc = new WndClass
                {
                    lpfnWndProc = Marshal.GetFunctionPointerForDelegate(_wndProc = WndProc),
                    hInstance = GetModuleHandle(null),
                    lpszClassName = NativeClass,
                    hCursor = ArrowCursor,
                };
                RegisterClass(ref wc);
                _native = CreateWindowEx(
                    WsExLayered | WsExToolWindow | WsExTopmost,
                    NativeClass, "", WsPopup,
                    0, 0, 1, 1, IntPtr.Zero, IntPtr.Zero, wc.hInstance, IntPtr.Zero);
                if (_native == IntPtr.Zero)
                {
                    Log("не удалось создать нативное окно островка, lastError=" + Marshal.GetLastWin32Error());
                    return;
                }
                Log("нативное окно островка создано hwnd=" + _native);
                // Сообщение-цикл: живёт, пока окно не уничтожат.
                while (GetMessage(out var msg, IntPtr.Zero, 0, 0) > 0)
                {
                    TranslateMessage(ref msg);
                    DispatchMessage(ref msg);
                }
            }
            catch (Exception ex)
            {
                Log("поток нативного окна упал: " + ex.GetType().Name + ": " + ex.Message);
            }
        })
        { IsBackground = true, Name = "conexy-island-native" };
        _nativeThread.SetApartmentState(ApartmentState.STA);
        _nativeThread.Start();
    }

    private static WndProcDelegate? _wndProc;

    private static IntPtr WndProc(IntPtr hwnd, uint msg, IntPtr wParam, IntPtr lParam)
    {
        switch (msg)
        {
            case WmLButtonDown:
                SetFocus(hwnd);
                _input.Enqueue($"{{\"type\":\"mousePressed\",\"x\":{{X}},\"y\":{{Y}},\"button\":\"left\",\"clickCount\":1}}");
                return IntPtr.Zero;
            case WmLButtonUp:
                _input.Enqueue($"{{\"type\":\"mouseReleased\",\"x\":{{X}},\"y\":{{Y}},\"button\":\"left\",\"clickCount\":1}}");
                return IntPtr.Zero;
            case WmRButtonDown:
                _input.Enqueue($"{{\"type\":\"mousePressed\",\"x\":{{X}},\"y\":{{Y}},\"button\":\"right\",\"clickCount\":1}}");
                return IntPtr.Zero;
            case WmRButtonUp:
                _input.Enqueue($"{{\"type\":\"mouseReleased\",\"x\":{{X}},\"y\":{{Y}},\"button\":\"right\",\"clickCount\":1}}");
                return IntPtr.Zero;
            case WmMouseWheel:
                var delta = (short)((long)wParam >> 16);
                _input.Enqueue($"{{\"type\":\"mouseWheel\",\"x\":{{X}},\"y\":{{Y}},\"deltaX\":0,\"deltaY\":{-delta}}}");
                return IntPtr.Zero;
            case WmKeyDown:
                _input.Enqueue($"{{\"type\":\"keyDown\",\"windowsVirtualKeyCode\":{(int)wParam},\"key\":\"\",\"code\":\"\"}}");
                return IntPtr.Zero;
            case WmKeyUp:
                _input.Enqueue($"{{\"type\":\"keyUp\",\"windowsVirtualKeyCode\":{(int)wParam},\"key\":\"\",\"code\":\"\"}}");
                return IntPtr.Zero;
            case WmChar:
                _input.Enqueue($"{{\"type\":\"char\",\"text\":\"{JsonEscape(((char)(int)wParam).ToString())}\"}}");
                return IntPtr.Zero;
            case WmSetCursor:
                // CURSOR_ARROW: без этого над layered-окном Windows показывал «загружающееся»
                // синее колесико (наследованный курсор ожидания).
                SetCursor(ArrowCursor);
                return new IntPtr(1);
            case WmMouseActivate:
                return new IntPtr(1); // MA_ACTIVATE
            case WmDestroy:
                PostQuitMessage(0);
                return IntPtr.Zero;
        }
        return DefWindowProc(hwnd, msg, wParam, lParam);
    }

    private static string JsonEscape(string s) => s.Replace("\\", "\\\\").Replace("\"", "\\\"");

    private static void DestroyNative()
    {
        var hwnd = _native;
        _native = IntPtr.Zero;
        if (hwnd != IntPtr.Zero)
            PostMessage(hwnd, WmClose, IntPtr.Zero, IntPtr.Zero);
        _nativeThread = null;
    }

    private static void ClearState()
    {
        _shown = false;
        _dragging = false;
        _geomLogged = false;
        _paintErrorLogged = false;
        _frames = 0;
        lock (GeomSync) _geom = null;
        while (_input.TryDequeue(out _)) { }
    }

    /// <summary>
    /// ISLAND_CLEAN: осиротевший браузер прошлого запуска держит профиль, и новый Chromium
    /// просто завершается («браузер не поднял devtools-порт»), оставляя островок невидимым. Храним pid
    /// в профиле и при старте гасим такое дерево процессов.
    /// </summary>
    private static void KillStaleBrowserFromPidFile()
    {
        var pidFile = Path.Combine(ProfileDir, "browser.pid");
        if (!File.Exists(pidFile))
            return;
        try
        {
            if (int.TryParse(File.ReadAllText(pidFile).Trim(), NumberStyles.Integer, CultureInfo.InvariantCulture, out var pid) && pid > 0)
            {
                using var process = Process.GetProcessById(pid);
                try { process.Kill(entireProcessTree: true); } catch (Exception ex) when (ex is InvalidOperationException or System.ComponentModel.Win32Exception) { }
                Log("убираю осиротевший браузер островка pid=" + pid);
            }
        }
        catch (Exception ex) when (ex is ArgumentException or IOException or InvalidOperationException or System.ComponentModel.Win32Exception) { }
        try { File.Delete(pidFile); } catch (IOException) { }
    }

    // ── Покадровое зеркало страницы в нативное окно ──

    /// <summary>
    /// ALPHA_MASK: если браузер отдал непрозрачный кадр (обычное окно не умеет прозрачность),
    /// вырезаем силуэт островка сами по многоугольнику/прямоугольнику от страницы, с антиалиасингом.
    /// </summary>
    private static byte[] BuildAlphaMask(Geometry g, int pw, int ph)
    {
        var mask = new byte[pw * ph];
        try
        {
            using var bmp = new System.Drawing.Bitmap(pw, ph, System.Drawing.Imaging.PixelFormat.Format32bppArgb);
            using (var gfx = System.Drawing.Graphics.FromImage(bmp))
            {
                gfx.SmoothingMode = System.Drawing.Drawing2D.SmoothingMode.AntiAlias;
                gfx.Clear(System.Drawing.Color.Transparent);
                var sx = pw / Math.Max(1.0, g.W);
                var sy = ph / Math.Max(1.0, g.H);
                using var path = new System.Drawing.Drawing2D.GraphicsPath(System.Drawing.Drawing2D.FillMode.Winding);
                if (g.Outline is { Length: >= 24 } outline)
                {
                    var points = new System.Drawing.PointF[outline.Length / 2];
                    for (var i = 0; i + 1 < outline.Length; i += 2)
                        points[i / 2] = new System.Drawing.PointF(
                            (float)((outline[i] - g.X) * sx),
                            (float)((outline[i + 1] - g.Y) * sy));
                    path.AddPolygon(points);
                }
                else
                {
                    // Раскрытая панель: скруглённый прямоугольник с радиусом со страницы, а не
                    // прямоугольник box — иначе над светлым приложением видны острые углы.
                    var rx = (float)((g.Sx - g.X) * sx);
                    var ry = (float)((g.Sy - g.Y) * sy);
                    var rw = (float)(g.Sw * sx);
                    var rh = (float)(g.Sh * sy);
                    if (rw <= 0 || rh <= 0)
                        return mask;
                    var rr = (float)Math.Max(0, Math.Min(g.Rad * Math.Min(sx, sy), Math.Min(rw, rh) / 2));
                    if (rr <= 0.5f)
                    {
                        path.AddRectangle(new System.Drawing.RectangleF(rx, ry, rw, rh));
                    }
                    else
                    {
                        var d = rr * 2;
                        path.AddArc(rx, ry, d, d, 180, 90);
                        path.AddArc(rx + rw - d, ry, d, d, 270, 90);
                        path.AddArc(rx + rw - d, ry + rh - d, d, d, 0, 90);
                        path.AddArc(rx, ry + rh - d, d, d, 90, 90);
                        path.CloseFigure();
                    }
                }
                if (g.Drop is { Length: 4 } drop)
                    path.AddEllipse(
                        (float)((drop[0] - g.X) * sx), (float)((drop[1] - g.Y) * sy),
                        (float)(drop[2] * sx), (float)(drop[3] * sy));
                using var brush = new System.Drawing.SolidBrush(System.Drawing.Color.White);
                gfx.FillPath(brush, path);
            }
            var bits = bmp.LockBits(new System.Drawing.Rectangle(0, 0, pw, ph),
                System.Drawing.Imaging.ImageLockMode.ReadOnly, System.Drawing.Imaging.PixelFormat.Format32bppArgb);
            try
            {
                var data = new byte[pw * ph * 4];
                Marshal.Copy(bits.Scan0, data, 0, data.Length);
                for (var i = 0; i < mask.Length; i++)
                    mask[i] = data[i * 4 + 3];
            }
            finally
            {
                bmp.UnlockBits(bits);
            }
        }
        catch (Exception ex) when (ex is ArgumentException or InvalidOperationException or OutOfMemoryException)
        {
            for (var i = 0; i < mask.Length; i++)
                mask[i] = 255;
        }
        return mask;
    }

    private static async Task MirrorAsync(CdpClient cdp, int screenWidth, CancellationToken ct)
    {
        // FPS: вместо Page.captureScreenshot на каждый кадр (это ~10 fps) подписываемся на screencast
        // браузера — compositor сам присылает кадры, когда страница перерисовалась, и мы просто
        // декодируем JPEG, вырезаем силуэт и рисуем в layered-окно.
        await cdp.SendAsync(
            string.Create(CultureInfo.InvariantCulture,
                $"{{\"id\":690000,\"method\":\"Page.startScreencast\",\"params\":{{\"format\":\"jpeg\",\"quality\":82,\"maxWidth\":{screenWidth},\"maxHeight\":2160,\"everyNthFrame\":1}}}}"),
            ct);

        var ackId = 700000;
        var screenDc = GetDC(IntPtr.Zero);
        var memDc = CreateCompatibleDC(screenDc);
        IntPtr dib = IntPtr.Zero;
        var dibW = 0;
        var dibH = 0;
        IntPtr pixels = IntPtr.Zero;
        var consumed = 0;
        var fpsWatch = System.Diagnostics.Stopwatch.StartNew();
        var framesInWindow = 0;
        try
        {
            while (!ct.IsCancellationRequested)
            {
                // MIRROR_ASYNC: обязательно отдаём управление вызывающему коду — иначе MirrorAsync
                // (все await'ы в горячем пути завершаются синхронно) не вернёт Task и ControlAsync
                // не успеет запустить InputAsync: страница не получает мышь, островок не реагирует.
                await Task.Yield();
                byte[]? jpeg;
                int session;
                lock (FrameSync)
                {
                    if (_frameJpeg is null || _frameSerial == consumed)
                    {
                        Monitor.Wait(FrameSync, 15);
                        continue;
                    }
                    jpeg = _frameJpeg;
                    session = _frameSession;
                    consumed = _frameSerial;
                    _frameJpeg = null;
                }

                // Ack сразу: без него screencast останавливается.
                try
                {
                    await cdp.SendAsync(
                        string.Create(CultureInfo.InvariantCulture,
                            $"{{\"id\":{ackId++},\"method\":\"Page.screencastFrameAck\",\"params\":{{\"sessionId\":{session}}}}}"),
                        ct);
                }
                catch (OperationCanceledException) { throw; }

                Geometry g;
                lock (GeomSync)
                {
                    if (_geom is not { } cur)
                        continue;
                    g = cur;
                }
                var hwnd = _native;
                if (hwnd == IntPtr.Zero)
                    continue;
                if (_dragging && (GetAsyncKeyState(VkLeftButton) & 0x8000) == 0)
                    _dragging = false;

                var w = (int)Math.Round(g.W * g.Dpr);
                var h = (int)Math.Round(g.H * g.Dpr);
                // Вьюпорт уже экрана и центрирован: начало страницы сдвинуто вправо на половину разницы.
                var offsetX = (int)Math.Round((screenWidth - g.Iw * g.Dpr) / 2.0);
                var x = offsetX + (int)Math.Round(g.X * g.Dpr);
                var y = (int)Math.Round(g.Y * g.Dpr);
                if (!_dragging)
                {
                    GetWindowRect(hwnd, out var cur);
                    if (cur.L != x || cur.T != y || cur.R - cur.L != w || cur.B - cur.T != h)
                        SetWindowPos(hwnd, HwndTopmost, x, y, w, h, SwpNoActivate);
                    lock (MapSync)
                        _mapping = new WindowMapping(x - (int)Math.Round(g.X * g.Dpr), y - (int)Math.Round(g.Y * g.Dpr), g.Dpr);
                }
                if (w <= 0 || h <= 0 || w > 4096 || h > 4096)
                    continue;

                System.Drawing.Bitmap full;
                try { full = new System.Drawing.Bitmap(new MemoryStream(jpeg)); }
                catch (Exception ex) when (ex is ArgumentException or OutOfMemoryException) { continue; }
                using (full)
                {
                    var fw = full.Width;
                    var fh = full.Height;
                    var bx = Math.Max(0, Math.Min(fw - 1, (int)Math.Round(g.X * g.Dpr)));
                    var by = Math.Max(0, Math.Min(fh - 1, (int)Math.Round(g.Y * g.Dpr)));
                    var bw = Math.Min(w, fw - bx);
                    var bh = Math.Min(h, fh - by);
                    if (bw <= 0 || bh <= 0)
                        continue;
                    using var crop = new System.Drawing.Bitmap(bw, bh, System.Drawing.Imaging.PixelFormat.Format32bppArgb);
                    using (var gr = System.Drawing.Graphics.FromImage(crop))
                    {
                        gr.CompositingMode = System.Drawing.Drawing2D.CompositingMode.SourceCopy;
                        gr.DrawImage(full, new System.Drawing.Rectangle(0, 0, bw, bh),
                            new System.Drawing.Rectangle(bx, by, bw, bh), System.Drawing.GraphicsUnit.Pixel);
                    }
                    var bits = crop.LockBits(new System.Drawing.Rectangle(0, 0, bw, bh),
                        System.Drawing.Imaging.ImageLockMode.ReadOnly, System.Drawing.Imaging.PixelFormat.Format32bppArgb);
                    try
                    {
                        if (dib == IntPtr.Zero || dibW != bw || dibH != bh)
                        {
                            if (dib != IntPtr.Zero)
                            {
                                SelectObject(memDc, IntPtr.Zero);
                                DeleteObject(dib);
                            }
                            var info = new BitmapInfoHeader
                            {
                                biSize = (uint)Marshal.SizeOf<BitmapInfoHeader>(),
                                biWidth = bw,
                                biHeight = -bh,
                                biPlanes = 1,
                                biBitCount = 32,
                            };
                            dib = CreateDIBSection(screenDc, ref info, 0, out pixels, IntPtr.Zero, 0);
                            if (dib == IntPtr.Zero)
                                return;
                            SelectObject(memDc, dib);
                            dibW = bw;
                            dibH = bh;
                        }
                        var stride = bw * 4;
                        var src = new byte[stride * bh];
                        Marshal.Copy(bits.Scan0, src, 0, src.Length);
                        var mask = BuildAlphaMask(g, bw, bh);
                        for (var i = 0; i < src.Length; i += 4)
                        {
                            var a = (src[i + 3] * mask[i / 4]) / 255;
                            src[i + 3] = (byte)a;
                            // premultiplied alpha для UpdateLayeredWindow (AC_SRC_ALPHA)
                            src[i] = (byte)(src[i] * a / 255);
                            src[i + 1] = (byte)(src[i + 1] * a / 255);
                            src[i + 2] = (byte)(src[i + 2] * a / 255);
                        }
                        Marshal.Copy(src, 0, pixels, src.Length);
                    }
                    finally
                    {
                        crop.UnlockBits(bits);
                    }

                    GetWindowRect(hwnd, out var dst);
                    var dstPoint = new Point { X = dst.L, Y = dst.T };
                    var size = new Size { cx = bw, cy = bh };
                    var srcPoint = new Point { X = 0, Y = 0 };
                    var blend = new BlendFunction { SourceConstantAlpha = 255, AlphaFormat = 1 };
                    if (!UpdateLayeredWindow(hwnd, screenDc, ref dstPoint, ref size, memDc, ref srcPoint, 0, ref blend, UlwAlpha))
                    {
                        if (!_paintErrorLogged)
                        {
                            _paintErrorLogged = true;
                            Log("UpdateLayeredWindow не удался, lastError=" + Marshal.GetLastWin32Error() + " size=" + bw + "x" + bh);
                        }
                        continue;
                    }
                    if (!_shown)
                    {
                        _shown = true;
                        ShowWindow(hwnd, SwShowNoActivate);
                        Log("островок показан: нативное layered-окно " + bw + "x" + bh + " в " + dst.L + "," + dst.T + ", окна браузера нет");
                    }
                    if (_frames++ == 0)
                        Log("первый кадр: " + bw + "x" + bh + " px (screencast)");
                    framesInWindow++;
                    if (fpsWatch.ElapsedMilliseconds >= 15000)
                    {
                        Log("fps островка: " + (framesInWindow * 1000 / Math.Max(1, fpsWatch.ElapsedMilliseconds)));
                        framesInWindow = 0;
                        fpsWatch.Restart();
                    }
                }
            }
        }
        catch (OperationCanceledException) { }
        catch (Exception ex) when (ex is WebSocketException or InvalidOperationException or ObjectDisposedException or System.ComponentModel.Win32Exception or ArgumentException)
        {
            Log("зеркало островка: " + ex.GetType().Name + ": " + ex.Message);
        }
        finally
        {
            if (dib != IntPtr.Zero)
            {
                SelectObject(memDc, IntPtr.Zero);
                DeleteObject(dib);
            }
            DeleteDC(memDc);
            ReleaseDC(IntPtr.Zero, screenDc);
        }
    }

    // ── Ввод: реальная мышь/клавиатура/колесо → страница островка через CDP ──

    private static async Task InputAsync(CdpClient cdp, CancellationToken ct)
    {
        var id = 400000;
        var lastX = int.MinValue;
        var lastY = int.MinValue;
        try
        {
            while (!ct.IsCancellationRequested)
            {
                await Task.Delay(10, ct);
                WindowMapping map;
                lock (MapSync)
                {
                    if (_mapping is not { } m)
                        continue;
                    map = m;
                }
                if (!GetCursorPos(out var cursor))
                    continue;
                var x = (cursor.X - map.Left) / map.Dpr;
                var y = (cursor.Y - map.Top) / map.Dpr;
                if (Math.Abs(cursor.X - lastX) >= 1 || Math.Abs(cursor.Y - lastY) >= 1)
                {
                    lastX = cursor.X;
                    lastY = cursor.Y;
                    if (x > -400 && y > -400 && x < 4000 && y < 4000)
                    {
                        var move = string.Create(CultureInfo.InvariantCulture,
                            $"{{\"id\":{id++},\"method\":\"Input.dispatchMouseEvent\",\"params\":{{\"type\":\"mouseMoved\",\"x\":{x:0.##},\"y\":{y:0.##},\"button\":\"none\",\"buttons\":0}}}}");
                        await cdp.SendAsync(move, ct);
                    }
                }
                while (_input.TryDequeue(out var tpl))
                {
                    var filled = tpl.Replace("{X}", x.ToString("0.##", CultureInfo.InvariantCulture))
                                    .Replace("{Y}", y.ToString("0.##", CultureInfo.InvariantCulture));
                    var json = string.Create(CultureInfo.InvariantCulture,
                        $"{{\"id\":{id++},\"method\":\"Input.dispatchMouseEvent\",\"params\":{filled}}}");
                    if (tpl.Contains("keyDown") || tpl.Contains("keyUp") || tpl.Contains("\"char\""))
                        json = string.Create(CultureInfo.InvariantCulture,
                            $"{{\"id\":{id++},\"method\":\"Input.dispatchKeyEvent\",\"params\":{filled}}}");
                    await cdp.SendAsync(json, ct);
                }
            }
        }
        catch (OperationCanceledException) { }
        catch (Exception ex)
        {
            Log("ввод: " + ex.GetType().Name + ": " + ex.Message);
        }
    }

    private static void HandleMessage(string message, CancellationTokenSource runCts)
    {
        // SCREENCAST: кадр страницы → в очередь зеркала (ack делается уже после отрисовки).
        if (message.Contains("\"Page.screencastFrame\"", StringComparison.Ordinal))
        {
            try
            {
                using var doc = JsonDocument.Parse(message);
                if (doc.RootElement.TryGetProperty("params", out var parameters)
                    && parameters.TryGetProperty("data", out var dataElement)
                    && dataElement.GetString() is { Length: > 0 } data
                    && parameters.TryGetProperty("sessionId", out var sessionElement)
                    && sessionElement.TryGetInt32(out var sessionId))
                {
                    var bytes = Convert.FromBase64String(data);
                    lock (FrameSync)
                    {
                        _frameJpeg = bytes;
                        _frameSession = sessionId;
                        _frameSerial++;
                        Monitor.PulseAll(FrameSync);
                    }
                }
            }
            catch (Exception ex) when (ex is JsonException or FormatException) { }
            return;
        }
        if (!message.Contains("@@island", StringComparison.Ordinal))
        {
            return;
        }
        try
        {
            using var doc = JsonDocument.Parse(message);
            if (!doc.RootElement.TryGetProperty("method", out var method)
                || method.GetString() != "Runtime.consoleAPICalled")
                return;
            if (!doc.RootElement.TryGetProperty("params", out var parameters)
                || !parameters.TryGetProperty("args", out var args)
                || args.ValueKind != JsonValueKind.Array
                || args.GetArrayLength() == 0)
                return;
            var first = args[0];
            if (!first.TryGetProperty("value", out var value) || value.GetString() is not { } text)
                return;
            const string prefix = "@@island ";
            var index = text.IndexOf(prefix, StringComparison.Ordinal);
            if (index < 0)
                return;
            using var payloadDoc = JsonDocument.Parse(text[(index + prefix.Length)..]);
            var payload = payloadDoc.RootElement;
            var kind = payload.TryGetProperty("t", out var t) ? t.GetString() : null;
            switch (kind)
            {
                case "geometry":
                    ApplyGeometry(payload);
                    break;
                case "drag":
                    _dragging = true;
                    var hwnd = _native;
                    if (hwnd != IntPtr.Zero)
                    {
                        ReleaseCapture();
                        SendMessage(hwnd, WmNcLButtonDown, (IntPtr)HtCaption, IntPtr.Zero);
                    }
                    break;
                case "off":
                    Log("островок выключен из настроек");
                    ClientConfig.SaveIslandEnabled(false);
                    runCts.Cancel();
                    break;
                case "quit":
                    Log("«Закрыть Conexy» из настроек островка");
                    ClientConfig.SaveIslandEnabled(false);
                    try { _quit?.Invoke(); } catch (ObjectDisposedException) { }
                    runCts.Cancel();
                    break;
            }
        }
        catch (JsonException) { }
    }

    private static void ApplyGeometry(JsonElement payload)
    {
        try
        {
            var dpr = payload.TryGetProperty("dpr", out var d) ? d.GetDouble() : 1;
            if (dpr <= 0)
                dpr = 1;
            var iw = (int)Math.Round(GetDouble(payload, "iw"));
            var ih = (int)Math.Round(GetDouble(payload, "ih"));
            double bx = 0, by = 0, bw = 0, bh = 0;
            if (payload.TryGetProperty("box", out var box) && box.ValueKind == JsonValueKind.Object)
            {
                bx = GetDouble(box, "x");
                by = GetDouble(box, "y");
                bw = GetDouble(box, "w");
                bh = GetDouble(box, "h");
            }
            if (bw <= 0 || bh <= 0)
            {
                bx = GetDouble(payload, "x");
                by = GetDouble(payload, "y");
                bw = GetDouble(payload, "w");
                bh = GetDouble(payload, "h");
            }
            if (bw <= 0 || bh <= 0 || iw <= 0 || ih <= 0)
                return;
            double[]? outline = null;
            if (payload.TryGetProperty("outline", out var outlineElement)
                && outlineElement.ValueKind == JsonValueKind.Array
                && outlineElement.GetArrayLength() >= 24)
            {
                var values = new List<double>(outlineElement.GetArrayLength());
                foreach (var item in outlineElement.EnumerateArray())
                {
                    if (!item.TryGetDouble(out var number))
                    {
                        values.Clear();
                        break;
                    }
                    values.Add(number);
                }
                if (values.Count >= 24)
                    outline = values.ToArray();
            }
            double[]? dropRect = null;
            if (payload.TryGetProperty("drop", out var dropElement) && dropElement.ValueKind == JsonValueKind.Object)
            {
                var dx = GetDouble(dropElement, "x");
                var dy = GetDouble(dropElement, "y");
                var dw = GetDouble(dropElement, "w");
                var dh = GetDouble(dropElement, "h");
                if (dw > 0 && dh > 0)
                    dropRect = new[] { dx, dy, dw, dh };
            }
            double sx = GetDouble(payload, "x");
            double sy = GetDouble(payload, "y");
            double sw = GetDouble(payload, "w");
            double sh = GetDouble(payload, "h");
            var rad = GetDouble(payload, "r");
            if (sw <= 0 || sh <= 0)
            {
                sx = bx;
                sy = by;
                sw = bw;
                sh = bh;
            }
            lock (GeomSync)
                _geom = new Geometry(dpr, iw, ih, bx, by, bw, bh, outline, dropRect, sx, sy, sw, sh, rad);
            if (!_geomLogged)
            {
                _geomLogged = true;
                Log("геометрия островка: dpr=" + dpr + " box=" + bx + "," + by + " " + bw + "x" + bh);
            }
        }
        catch (Exception ex) when (ex is InvalidOperationException or KeyNotFoundException) { }
    }

    private static double GetDouble(JsonElement element, string name) =>
        element.TryGetProperty(name, out var value) && value.TryGetDouble(out var number) ? number : 0;

    // ── Служебное: порт, страница, лог, мьютекс ──

    private static async Task<int> WaitForDevToolsPortAsync(Process process, CancellationToken ct)
    {
        var path = Path.Combine(ProfileDir, "DevToolsActivePort");
        for (var attempt = 0; attempt < 150; attempt++)
        {
            ct.ThrowIfCancellationRequested();
            if (process.HasExited)
                return 0;
            try
            {
                if (File.Exists(path))
                {
                    var lines = await File.ReadAllLinesAsync(path, ct);
                    if (lines.Length > 0 && int.TryParse(lines[0].Trim(), NumberStyles.Integer, CultureInfo.InvariantCulture, out var port) && port > 0)
                        return port;
                }
            }
            catch (Exception ex) when (ex is IOException or FormatException) { }
            await Task.Delay(200, ct);
        }
        return 0;
    }

    private static async Task<int> ReadDevToolsPortAsync(string portFile, CancellationToken ct)
    {
        try
        {
            var lines = await File.ReadAllLinesAsync(portFile, ct);
            return lines.Length > 0 && int.TryParse(lines[0].Trim(), NumberStyles.Integer, CultureInfo.InvariantCulture, out var port) && port > 0 ? port : 0;
        }
        catch (Exception ex) when (ex is IOException or FormatException) { return 0; }
    }

    private static void DropStaleDevToolsPort()
    {
        var portFile = Path.Combine(ProfileDir, "DevToolsActivePort");
        if (!File.Exists(portFile))
            return;
        try
        {
            var lines = File.ReadAllLines(portFile);
            if (lines.Length > 0 && int.TryParse(lines[0].Trim(), NumberStyles.Integer, CultureInfo.InvariantCulture, out var port) && port > 0 && IsPortAlive(port))
                return;
        }
        catch (Exception ex) when (ex is IOException or FormatException) { }
        try { File.Delete(portFile); } catch (Exception ex) when (ex is IOException or UnauthorizedAccessException) { }
    }

    private static bool IsPortAlive(int port)
    {
        try
        {
            using var client = new System.Net.Sockets.TcpClient();
            var task = client.ConnectAsync("127.0.0.1", port);
            return task.Wait(TimeSpan.FromMilliseconds(400)) && client.Connected;
        }
        catch (Exception ex) when (ex is System.Net.Sockets.SocketException or AggregateException or ObjectDisposedException) { return false; }
    }

    private static HttpClient CreateLocalHttpClient() =>
        new(new System.Net.Http.SocketsHttpHandler { UseProxy = false }) { Timeout = TimeSpan.FromSeconds(3) };

    private static async Task<string?> FindPageAsync(int port, Process? process, CancellationToken ct, int attempts = 100)
    {
        using var http = CreateLocalHttpClient();
        for (var attempt = 0; attempt < attempts; attempt++)
        {
            ct.ThrowIfCancellationRequested();
            if (process is { HasExited: true })
                return null;
            try
            {
                using var response = await http.GetAsync("http://127.0.0.1:" + port + "/json/list", ct);
                if (response.IsSuccessStatusCode)
                {
                    using var doc = JsonDocument.Parse(await response.Content.ReadAsStringAsync(ct));
                    if (doc.RootElement.ValueKind == JsonValueKind.Array)
                    {
                        string? fallback = null;
                        string? fallbackUrl = null;
                        foreach (var target in doc.RootElement.EnumerateArray())
                        {
                            if (!target.TryGetProperty("type", out var type) || type.GetString() != "page")
                                continue;
                            if (!target.TryGetProperty("webSocketDebuggerUrl", out var socket) || socket.GetString() is not { Length: > 0 } socketUrl)
                                continue;
                            var targetUrl = target.TryGetProperty("url", out var url) ? url.GetString() ?? "" : "";
                            if (targetUrl.Contains(Route, StringComparison.OrdinalIgnoreCase))
                            {
                                Log("страница островка: " + targetUrl);
                                return socketUrl;
                            }
                            if (targetUrl.StartsWith("http", StringComparison.OrdinalIgnoreCase))
                            {
                                fallback ??= socketUrl;
                                fallbackUrl = targetUrl;
                            }
                        }
                        // about:blank/служебные страницы не берём: ждём, пока откроется /island.
                        if (fallback is not null && attempt > 20)
                        {
                            Log("страница /island не найдена, беру " + fallbackUrl);
                            return fallback;
                        }
                    }
                }
            }
            catch (Exception ex) when (ex is HttpRequestException or TaskCanceledException) { }
            await Task.Delay(200, ct);
        }
        return null;
    }

    /// <summary>
    /// ISLAND_BROWSER: для островка предпочитаем Chrome: Edge с профилем островка зависает на загрузке
    /// страницы (не доходит до DOMContentLoaded), Chrome работает сразу.
    /// </summary>
    private static string? FindHeadlessBrowser()
    {
        foreach (var path in new[]
                 {
                     Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.ProgramFiles), "Google", "Chrome", "Application", "chrome.exe"),
                     Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.ProgramFilesX86), "Google", "Chrome", "Application", "chrome.exe"),
                     Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), "Google", "Chrome", "Application", "chrome.exe"),
                 })
        {
            if (File.Exists(path))
                return path;
        }
        return VisualDesktop.FindBrowser();
    }

    internal static string BuildUrl(string? serverUrl, string? handoff)
    {
        var baseUrl = string.IsNullOrWhiteSpace(serverUrl) ? "https://conexyai.ru" : serverUrl.TrimEnd('/');
        var url = baseUrl + Route;
        if (!string.IsNullOrWhiteSpace(handoff))
            url += "?handoff=" + Uri.EscapeDataString(handoff);
        return url;
    }

    private static void KillBrowser()
    {
        Process? browser;
        lock (Sync)
        {
            browser = _browser;
            _browser = null;
        }
        if (browser is null)
            return;
        try
        {
            if (!browser.HasExited)
                browser.Kill(entireProcessTree: true);
        }
        catch (Exception ex) when (ex is InvalidOperationException or System.ComponentModel.Win32Exception) { }
        finally
        {
            browser.Dispose();
            try { File.Delete(Path.Combine(ProfileDir, "browser.pid")); } catch (IOException) { }
        }
    }

    private static void ReleaseMutex()
    {
        Mutex? mutex;
        lock (Sync)
        {
            mutex = _mutex;
            _mutex = null;
        }
        if (mutex is null)
            return;
        try { mutex.ReleaseMutex(); } catch (ApplicationException) { }
        mutex.Dispose();
    }

    private static void EnsureDpiAware()
    {
        try
        {
            if (!SetProcessDpiAwarenessContext(new IntPtr(-4)))
                SetProcessDPIAware();
        }
        catch (Exception ex) when (ex is EntryPointNotFoundException or DllNotFoundException) { }
    }

    private static async void DrainAsync(StreamReader reader)
    {
        try
        {
            while (await reader.ReadLineAsync() is { } line)
            {
                if (line.Contains("ERROR", StringComparison.OrdinalIgnoreCase) || line.Contains("FATAL", StringComparison.OrdinalIgnoreCase))
                    Log("браузер: " + line);
            }
        }
        catch (Exception ex) when (ex is IOException or ObjectDisposedException) { }
    }

    public static void Log(string message)
    {
        var line = $"{DateTime.Now:yyyy-MM-dd HH:mm:ss} {message}";
        lock (LogSync)
        {
            try
            {
                Directory.CreateDirectory(ProjectStore.ConfigDir);
                if (File.Exists(LogPath) && new FileInfo(LogPath).Length > 5_000_000)
                    File.WriteAllText(LogPath, string.Empty);
                File.AppendAllText(LogPath, line + Environment.NewLine);
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException) { }
        }
    }

    // ── CDP-клиент: один приёмник, ответы на запросы уходят в CallAsync ──

    private sealed class CdpClient : IAsyncDisposable
    {
        private readonly ClientWebSocket _socket = new();
        private readonly SemaphoreSlim _sendLock = new(1, 1);
        private readonly System.Collections.Concurrent.ConcurrentDictionary<int, TaskCompletionSource<string?>> _pending = new();

        public static async Task<CdpClient?> ConnectAsync(string url, CancellationToken ct)
        {
            var client = new CdpClient();
            using var timeout = CancellationTokenSource.CreateLinkedTokenSource(ct);
            timeout.CancelAfter(TimeSpan.FromSeconds(20));
            try
            {
                await client._socket.ConnectAsync(new Uri(url), timeout.Token);
                return client;
            }
            catch (OperationCanceledException) when (!ct.IsCancellationRequested)
            {
                await client.DisposeAsync();
                return null;
            }
            catch (Exception ex) when (ex is WebSocketException or InvalidOperationException or ArgumentException)
            {
                await client.DisposeAsync();
                return null;
            }
        }

        public async Task SendAsync(string json, CancellationToken ct)
        {
            var bytes = Encoding.UTF8.GetBytes(json);
            await _sendLock.WaitAsync(ct);
            try
            {
                await _socket.SendAsync(new ArraySegment<byte>(bytes), WebSocketMessageType.Text, true, ct);
            }
            finally
            {
                _sendLock.Release();
            }
        }

        public Task StartPump(Action<string> onEvent)
        {
            return Task.Run(async () =>
            {
                while (true)
                {
                    var message = await ReceiveAsync(CancellationToken.None);
                    if (message is null)
                        break;
                    var id = TryReadId(message);
                    if (id is { } key && _pending.TryRemove(key, out var tcs))
                    {
                        tcs.TrySetResult(message);
                        continue;
                    }
                    onEvent(message);
                }
                foreach (var pair in _pending)
                    pair.Value.TrySetResult(null);
                _pending.Clear();
            });
        }

        private static int? TryReadId(string message)
        {
            try
            {
                using var doc = JsonDocument.Parse(message);
                return doc.RootElement.TryGetProperty("id", out var id) && id.TryGetInt32(out var value) ? value : null;
            }
            catch (JsonException) { return null; }
        }

        public async Task<string?> CallAsync(string json, int id, CancellationToken ct)
        {
            var tcs = new TaskCompletionSource<string?>(TaskCreationOptions.RunContinuationsAsynchronously);
            _pending[id] = tcs;
            try
            {
                await SendAsync(json, ct);
                return await tcs.Task.WaitAsync(ct);
            }
            catch (OperationCanceledException)
            {
                _pending.TryRemove(id, out _);
                throw;
            }
        }

        private async Task<string?> ReceiveAsync(CancellationToken ct)
        {
            var buffer = new byte[16 * 1024];
            using var message = new MemoryStream();
            try
            {
                while (true)
                {
                    var result = await _socket.ReceiveAsync(new ArraySegment<byte>(buffer), ct);
                    if (result.MessageType == WebSocketMessageType.Close)
                        return null;
                    message.Write(buffer, 0, result.Count);
                    if (message.Length > 8 * 1024 * 1024)
                        return null;
                    if (result.EndOfMessage)
                        return Encoding.UTF8.GetString(message.ToArray());
                }
            }
            catch (OperationCanceledException) { return null; }
            catch (WebSocketException) { return null; }
        }

        public ValueTask DisposeAsync()
        {
            try { _socket.Dispose(); } catch (Exception ex) when (ex is ObjectDisposedException or WebSocketException) { }
            return ValueTask.CompletedTask;
        }
    }

    // ── Win32 ──

    private delegate IntPtr WndProcDelegate(IntPtr hwnd, uint msg, IntPtr wParam, IntPtr lParam);
    private delegate bool EnumWindowsProc(IntPtr hwnd, IntPtr lParam);

    [StructLayout(LayoutKind.Sequential)]
    private struct Point { public int X; public int Y; }

    [StructLayout(LayoutKind.Sequential)]
    private struct Rect { public int L; public int T; public int R; public int B; }

    [StructLayout(LayoutKind.Sequential)]
    private struct Size { public int cx; public int cy; }

    [StructLayout(LayoutKind.Sequential)]
    private struct Msg { public IntPtr hwnd; public uint message; public IntPtr wParam; public IntPtr lParam; public uint time; public Point pt; }

    [StructLayout(LayoutKind.Sequential, CharSet = CharSet.Unicode)]
    private struct WndClass
    {
        public uint style;
        public IntPtr lpfnWndProc;
        public int cbClsExtra;
        public int cbWndExtra;
        public IntPtr hInstance;
        public IntPtr hIcon;
        public IntPtr hCursor;
        public IntPtr hbrBackground;
        public string? lpszMenuName;
        public string lpszClassName;
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct BitmapInfoHeader
    {
        public uint biSize;
        public int biWidth;
        public int biHeight;
        public ushort biPlanes;
        public ushort biBitCount;
        public uint biCompression;
        public uint biSizeImage;
        public int biXPelsPerMeter;
        public int biYPelsPerMeter;
        public uint biClrUsed;
        public uint biClrImportant;
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct BlendFunction
    {
        public byte BlendOp;
        public byte BlendFlags;
        public byte SourceConstantAlpha;
        public byte AlphaFormat;
    }

    [DllImport("user32.dll", CharSet = CharSet.Unicode)] private static extern ushort RegisterClass(ref WndClass wc);
    [DllImport("user32.dll", CharSet = CharSet.Unicode)] private static extern IntPtr CreateWindowEx(uint exStyle, string className, string windowName, uint style, int x, int y, int w, int h, IntPtr parent, IntPtr menu, IntPtr instance, IntPtr param);
    [DllImport("user32.dll")] private static extern IntPtr DefWindowProc(IntPtr hwnd, uint msg, IntPtr wParam, IntPtr lParam);
    [DllImport("user32.dll")] private static extern int GetMessage(out Msg msg, IntPtr hwnd, uint min, uint max);
    [DllImport("user32.dll")] private static extern bool TranslateMessage(ref Msg msg);
    [DllImport("user32.dll")] private static extern IntPtr DispatchMessage(ref Msg msg);
    [DllImport("user32.dll")] private static extern void PostQuitMessage(int code);
    [DllImport("user32.dll")] private static extern bool PostMessage(IntPtr hwnd, uint msg, IntPtr wParam, IntPtr lParam);
    [DllImport("user32.dll")] private static extern IntPtr SendMessage(IntPtr hwnd, uint msg, IntPtr wParam, IntPtr lParam);
    [DllImport("user32.dll")] private static extern bool ReleaseCapture();
    [DllImport("user32.dll")] private static extern IntPtr SetFocus(IntPtr hwnd);
    [DllImport("user32.dll")] private static extern bool SetWindowPos(IntPtr hwnd, IntPtr after, int x, int y, int w, int h, uint flags);
    [DllImport("user32.dll")] private static extern bool GetWindowRect(IntPtr hwnd, out Rect rect);
    [DllImport("user32.dll")] private static extern bool ShowWindow(IntPtr hwnd, int cmd);
    [DllImport("user32.dll")] private static extern bool IsWindow(IntPtr hwnd);
    [DllImport("user32.dll")] private static extern bool GetCursorPos(out Point point);
    [DllImport("user32.dll")] private static extern IntPtr SetCursor(IntPtr cursor);
    [DllImport("user32.dll")] private static extern IntPtr LoadCursor(IntPtr instance, IntPtr name);
    [DllImport("user32.dll")] private static extern short GetAsyncKeyState(int vk);
    [DllImport("user32.dll")] private static extern int GetSystemMetrics(int index);
    [DllImport("user32.dll")] private static extern IntPtr GetDC(IntPtr hwnd);
    [DllImport("user32.dll")] private static extern int ReleaseDC(IntPtr hwnd, IntPtr hdc);
    [DllImport("user32.dll")] private static extern bool UpdateLayeredWindow(IntPtr hwnd, IntPtr hdcDst, ref Point pptDst, ref Size psize, IntPtr hdcSrc, ref Point pptSrc, uint crKey, ref BlendFunction blend, uint flags);
    [DllImport("user32.dll")] private static extern bool SetProcessDpiAwarenessContext(IntPtr context);
    [DllImport("user32.dll")] private static extern bool SetProcessDPIAware();
    [DllImport("user32.dll")] private static extern bool EnumWindows(EnumWindowsProc proc, IntPtr param);
    [DllImport("user32.dll")] private static extern uint GetWindowThreadProcessId(IntPtr hwnd, out int pid);
    [DllImport("user32.dll")] private static extern bool IsWindowVisible(IntPtr hwnd);
    [DllImport("user32.dll", CharSet = CharSet.Unicode, EntryPoint = "GetClassNameW")] private static extern int GetClassName(IntPtr hwnd, System.Text.StringBuilder name, int max);
    [DllImport("user32.dll")] private static extern IntPtr GetWindowLongPtr(IntPtr hwnd, int index);
    [DllImport("user32.dll")] private static extern IntPtr SetWindowLongPtr(IntPtr hwnd, int index, IntPtr value);
    [DllImport("kernel32.dll", CharSet = CharSet.Unicode)] private static extern IntPtr GetModuleHandle(string? name);
    [DllImport("gdi32.dll")] private static extern IntPtr CreateCompatibleDC(IntPtr hdc);
    [DllImport("gdi32.dll")] private static extern bool DeleteDC(IntPtr hdc);
    [DllImport("gdi32.dll")] private static extern IntPtr SelectObject(IntPtr hdc, IntPtr handle);
    [DllImport("gdi32.dll")] private static extern bool DeleteObject(IntPtr handle);
    [DllImport("gdi32.dll")] private static extern IntPtr CreateDIBSection(IntPtr hdc, ref BitmapInfoHeader info, uint usage, out IntPtr pixels, IntPtr section, uint offset);
}