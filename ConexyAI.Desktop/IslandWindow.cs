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
    private const int WmEraseBkgnd = 0x0014;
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
    private const int WmNcHitTest = 0x0084;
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
    // ISLAND_MEDIA: виртуальные коды мультимедийных клавиш Windows (постим через keybd_event).
    private const byte VkMediaPrevTrack = 0xB1;
    private const byte VkMediaNextTrack = 0xB0;
    private const byte VkMediaPlayPause = 0xB3;
    private const byte VkVolumeUp = 0xAF;
    private const byte VkVolumeDown = 0xAE;
    private const byte VkVolumeMute = 0xAD;
    private const uint KeyEventfKeyUp = 0x0002;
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
    private static Action? _openDesktop;
    private static Action<string, string>? _openArtifact;
    // ISLAND_GEN: номер поколения запуска — защищает очистку от гонки «старый finally против нового Start».
    private static long _generation;
    // OLE_DROP / CDP: активный CDP-клиент (для сигналов странице) и drop-target нативного окна.
    private static CdpClient? _cdp;
    private static DropTarget? _dropTarget;
    private static long _evalId = 900000;
    private static volatile bool _dragging;
    private static volatile bool _shown;
    private static volatile bool _geomLogged;
    private static volatile bool _paintErrorLogged;
    private static int _winReady;
    private static int _winW, _winH, _winBaseX, _winBaseY;
    private static int _hitX, _hitY, _hitW, _hitH, _hitRad;
    private static int _consoleDiagX;

    private static int _frames;
    private static int _browserPid;
    private static WindowMapping? _mapping;
    private static readonly object MapSync = new();
    // WINPOS_SYNC: сериализует изменение позиции окна (drag) и UpdateLayeredWindow — иначе зеркало,
    // перерисовав кадр с «прошлым» winRect, само откатывало окно на место во время перетаскивания.
    private static readonly object WinPosSync = new();
    private static readonly System.Collections.Concurrent.ConcurrentQueue<string> _input = new();
    private static Geometry? _geom;
    private static readonly object GeomSync = new();
    // MASK_CACHE: альфа-маска силуэта пересчитывается только при изменении геометрии (раскрытие/
    // сворачивание/масштаб), а не на каждый кадр — построение GDI+ GraphicsPath на каждом кадре и было
    // одной из причин падения FPS.
    private static byte[]? _maskCache;
    private static int _maskW, _maskH;
    private static Geometry _maskGeom;

    private readonly record struct WindowMapping(int Left, int Top, double Dpr);
    private readonly record struct Geometry(
        double Dpr, int Iw, int Ih, double X, double Y, double W, double H,
        double[]? Outline, double[]? Drop, double Sx, double Sy, double Sw, double Sh, double Rad, double Scale);

    public static string LogPath => Path.Combine(ProjectStore.ConfigDir, "island-window.log");
    public static string ProfileDir => Path.Combine(ProjectStore.ConfigDir, ProfileFolderName);
    /// <summary>MOVE_POS: сохранённая позиция окна островка (x,y) — восстанавливается при старте.</summary>
    private static string PosFile => Path.Combine(ProfileDir, "island-window.pos");
    public static bool IsSupported => OperatingSystem.IsWindows() && VisualDesktop.FindBrowser() is not null;

    public static bool IsRunning
    {
        get { lock (Sync) return _task is { IsCompleted: false }; }
    }

    /// <summary>
    /// ISLAND_OWNER: островок уже обслуживает другой процесс (демон). В этом случае клиент не трогает
    /// островок и трей вовсе: они переживут закрытие его окна крестиком.
    /// </summary>
    public static bool IsOwnedByOtherProcess
    {
        get
        {
            if (!OperatingSystem.IsWindows())
                return false;
            try
            {
                using var existing = Mutex.OpenExisting(MutexName);
                return true;
            }
            catch (WaitHandleCannotBeOpenedException) { return false; }
            catch (UnauthorizedAccessException) { return true; }
            catch (IOException) { return true; }
        }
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

    public static void Start(ServerClient? server, CancellationToken ct, Action? quit = null, Action? openDesktop = null, Action<string, string>? openArtifact = null)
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
            var myGen = Interlocked.Increment(ref _generation);
            Mutex? mutex = null;
            try
            {
                EnsureDpiAware();
                mutex = new Mutex(initiallyOwned: false, MutexName);
                var owned = false;
                try { owned = mutex.WaitOne(0); }
                catch (AbandonedMutexException) { owned = true; }
                if (!owned)
                {
                    mutex.Dispose();
                    mutex = null;
                    Log("островок уже обслуживает другой процесс клиента");
                    return;
                }
            }
            catch (Exception ex) when (ex is UnauthorizedAccessException or IOException or NotSupportedException)
            {
                Log("мьютекс недоступен: " + ex.GetType().Name);
                mutex?.Dispose();
                mutex = null;
            }
            _mutex = mutex;
            _quit = quit;
            // ISLAND_DESKTOP: «Открыть десктоп» в меню команд островка — показать главное окно.
            _openDesktop = openDesktop;
            // ISLAND_ARTIFACT: «Открыть» у артефакта — визуальный десктоп на нужном чате/артефакте.
            _openArtifact = openArtifact;
            _cts = CancellationTokenSource.CreateLinkedTokenSource(ct);
            var token = _cts.Token;
            // ISLAND_GEN: пробрасываем номер поколения и мьютекс в RunAsync, чтобы его finally чистил
            // ресурсы только своего запуска.
            _task = Task.Run(() => RunAsync(server, token, myGen, mutex), CancellationToken.None);
            Log("островок: цикл запущен (браузер за экраном + нативное layered-окно)");
        }
    }

    public static void Stop()
    {
        CancellationTokenSource? cts;
        Task? task;
        Mutex? mutex;
        lock (Sync)
        {
            cts = _cts;
            task = _task;
            mutex = _mutex;
            _cts = null;
            _task = null;
        }
        // ISLAND_GEN: помечаем поколение устаревшим ДО очистки — in-flight RunAsync в finally увидит
        // несовпадение и не тронет ресурсы, которые мы чистим здесь (иначе после Stop()+Start() старый
        // finally убил бы новый островок).
        Interlocked.Increment(ref _generation);
        try { cts?.Cancel(); } catch (ObjectDisposedException) { }
        _openDesktop = null;
        _openArtifact = null;
        // ISLAND_WAIT: ждём завершения старого RunAsync с ограниченным таймаутом, чтобы его finally
        // гарантированно отработал (и, благодаря поколению, пропустил очистку) ДО возможного нового Start.
        if (task is { IsCompleted: false })
        {
            try { task.Wait(TimeSpan.FromSeconds(5)); }
            catch (AggregateException) { }
        }
        KillBrowser();
        DestroyNative();
        ClearState();
        try { cts?.Dispose(); } catch (ObjectDisposedException) { }
        ReleaseMutex(mutex);
        if (task is { IsCompleted: false })
            Log("островок остановлен");
    }

    private static async Task RunAsync(ServerClient? server, CancellationToken ct, long myGen, Mutex? myMutex)
    {
        var retryDelay = TimeSpan.FromSeconds(3);
        try
        {
            while (!ct.IsCancellationRequested)
            {
                var connected = false;
                try { connected = await RunOnceAsync(server, ct, myGen); }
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
            // ISLAND_GEN: чистим только если мы — актуальное поколение. Иначе это «старый» RunAsync,
            // завершившийся уже после нового Start(), и его очистка убила бы новый островок.
            if (Volatile.Read(ref _generation) == myGen)
            {
                KillBrowser();
                DestroyNative();
                ClearState();
                ReleaseMutex(myMutex);
            }
        }
    }

    private static async Task<bool> RunOnceAsync(ServerClient? server, CancellationToken ct, long myGen)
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
        await DropStaleDevToolsPortAsync(ct);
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
            // ISLAND_GEN: та же защита поколения, что и в RunAsync.finally — при Stop()+Start() не
            // трогаем ресурсы нового запуска.
            if (Volatile.Read(ref _generation) == myGen)
            {
                KillBrowser();
                DestroyNative();
                ClearState();
            }
        }
    }

    private static async Task<bool> TryAdoptAsync(CancellationToken ct)
    {
        var portFile = Path.Combine(ProfileDir, "DevToolsActivePort");
        if (!File.Exists(portFile))
            return false;
        var port = await ReadDevToolsPortAsync(portFile, ct);
        if (port <= 0 || !await IsPortAliveAsync(port, ct))
        {
            await DropStaleDevToolsPortAsync(ct);
            return false;
        }
        var wsUrl = await FindPageAsync(port, process: null, ct, attempts: 5);
        if (wsUrl is null)
        {
            await DropStaleDevToolsPortAsync(ct);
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
        // OLE_DROP: сохраняем активный CDP-клиент для сигналов странице из COM-коллбэков drag-and-drop.
        _cdp = cdp;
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
            _cdp = null;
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
            // OLE_DROP: RegisterDragDrop требует инициализированного OLE на этом потоке (STA сам по себе
            // этого не делает). Без OleInitialize RegisterDragDrop возвращает E_OUTOFMEMORY и drop не работает.
            var oleInitialized = OleInitialize(IntPtr.Zero) >= 0;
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
                // OLE_DROP: принимаем перетаскивание файлов из Проводника. STA-поток окна корректен для
                // COM; отзываем drop-target в WM_DESTROY.
                _dropTarget = new DropTarget();
                var hr = RegisterDragDrop(_native, _dropTarget);
                if (hr != 0)
                    Log("RegisterDragDrop не удался, hr=0x" + hr.ToString("X8", CultureInfo.InvariantCulture));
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
            finally
            {
                if (oleInitialized)
                    OleUninitialize();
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
            case WmNcHitTest:
            {
                // CLICK_THROUGH: фиксированное окно больше островка — вне силуэта отдаём
                // HTTRANSPARENT(-1), и клик уходит в приложение под островком.
                if (_winReady == 0 || _hitW <= 0 || _hitH <= 0)
                    return new IntPtr(-1);
                if (!GetWindowRect((IntPtr)hwnd, out var winRect))
                    return new IntPtr(1);
                var screenX = (short)((long)lParam & 0xFFFF);
                var screenY = (short)(((long)lParam >> 16) & 0xFFFF);
                var cx = screenX - winRect.L;
                var cy = screenY - winRect.T;
                if (cx < _hitX || cy < _hitY || cx >= _hitX + _hitW || cy >= _hitY + _hitH)
                    return new IntPtr(-1);
                var r = Math.Max(0, Math.Min(_hitRad, Math.Min(_hitW, _hitH) / 2));
                var dx = Math.Min(cx - _hitX, _hitX + _hitW - cx);
                var dy = Math.Min(cy - _hitY, _hitY + _hitH - cy);
                if (r > 0 && dx < r && dy < r)
                {
                    var ddx = r - dx;
                    var ddy = r - dy;
                    if (ddx * ddx + ddy * ddy > r * r)
                        return new IntPtr(-1);
                }
                return new IntPtr(1);
            }
            case WmMouseActivate:
                return new IntPtr(1); // MA_ACTIVATE
            case WmEraseBkgnd:
                // ISLAND_ALPHA: layered-окно рисуется целиком через UpdateLayeredWindow — фон не
                // затираем (возврат 1 = «фон стёрт»), чтобы никакая белая кисть не светилась в углах.
                return new IntPtr(1);
            case WmDestroy:
                // OLE_DROP: отзываем drop-target до выхода из STA-потока (иначе COM-объект протечёт).
                if (_dropTarget is not null && hwnd != IntPtr.Zero)
                {
                    RevokeDragDrop(hwnd);
                    _dropTarget = null;
                }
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
        _winReady = 0;
        _winW = 0;
        _winH = 0;
        _winBaseX = 0;
        _winBaseY = 0;
        _hitX = 0;
        _hitY = 0;
        _hitW = 0;
        _hitH = 0;
        _hitRad = 0;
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
                {
                    // MASK_ROUNDED: только аккуратный скруглённый прямоугольник (x/y/w/h/r со
                    // страницы) — без волн/капель, поэтому нет рваного низа и чёрных углов.
                    var rx = (float)((g.Sx - g.X) * sx);
                    var ry = (float)((g.Sy - g.Y) * sy);
                    var rw = (float)(g.Sw * sx);
                    var rh = (float)(g.Sh * sy);
                    if (rw <= 0 || rh <= 0)
                        return mask;
                    var scaleHint = g.Scale > 0 ? g.Scale : 1;
                    scaleHint = Math.Max(0.5, Math.Min(3, scaleHint));
                    var rr = (float)Math.Max(0, Math.Min(g.Rad * scaleHint * Math.Max(sx, sy), Math.Min(rw, rh) / 2));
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

    /// <summary>MOVE_POS: запоминаем, куда пользователь перетащил островок.</summary>
    private static void SaveWindowPos()
    {
        var hwnd = _native;
        if (hwnd == IntPtr.Zero || !GetWindowRect(hwnd, out var rect))
            return;
        try
        {
            Directory.CreateDirectory(ProfileDir);
            File.WriteAllText(PosFile, rect.L.ToString(CultureInfo.InvariantCulture) + "," + rect.T.ToString(CultureInfo.InvariantCulture));
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException) { }
    }

    /// <summary>
    /// MOVE_ISLAND: ручной перенос layered-окна по смещению курсора от точки нажатия. Двигаем ТОЛЬКО
    /// окно (меняется winRect), а _winBaseX/_winBaseY оставляем якорем — иначе dstX = offsetX + g.X -
    /// _winBaseX скомпенсирует смещение и остров визуально останется на месте. По отпусканию сохраняем.
    /// </summary>
    private static void DragMove(IntPtr hwnd, CancellationToken ct)
    {
        try
        {
            if (hwnd == IntPtr.Zero || !GetCursorPos(out var start) || !GetWindowRect(hwnd, out var startRect))
                return;
            while (!ct.IsCancellationRequested && (GetAsyncKeyState(VkLeftButton) & 0x8000) != 0)
            {
                GetCursorPos(out var cur);
                var nx = startRect.L + (cur.X - start.X);
                var ny = startRect.T + (cur.Y - start.Y);
                lock (WinPosSync)
                    SetWindowPos(hwnd, HwndTopmost, nx, ny, _winW, _winH, SwpNoActivate | SwpNoZOrder);
                Thread.Sleep(6);
            }
        }
        catch (Exception ex) when (ex is System.ComponentModel.Win32Exception or InvalidOperationException) { }
        finally
        {
            _dragging = false;
            SaveWindowPos();
        }
    }

    /// <summary>MOVE_POS: позиция из прошлого запуска; невалидную/за пределами экрана игнорируем.</summary>
    private static bool TryLoadWindowPos(int winW, int winH, out int x, out int y)
    {
        x = 0;
        y = 0;
        try
        {
            if (!File.Exists(PosFile))
                return false;
            var parts = File.ReadAllText(PosFile).Split(',');
            if (parts.Length != 2
                || !int.TryParse(parts[0].Trim(), NumberStyles.Integer, CultureInfo.InvariantCulture, out var sx)
                || !int.TryParse(parts[1].Trim(), NumberStyles.Integer, CultureInfo.InvariantCulture, out var sy))
                return false;
            var screenW = GetSystemMetrics(0);
            var screenH = GetSystemMetrics(1);
            if (sx < -winW + 60 || sx > screenW - 60 || sy < -40 || sy > screenH - 60)
                return false;
            x = sx;
            y = sy;
            return true;
        }
        catch (Exception ex) when (ex is IOException or FormatException or UnauthorizedAccessException) { return false; }
    }

    private static void CenterWindow()
    {
        var hwnd = _native;
        if (hwnd == IntPtr.Zero || _winW <= 0)
            return;
        var x = (GetSystemMetrics(0) - _winW) / 2;
        _winBaseX = x;
        _winBaseY = 0;
        SetWindowPos(hwnd, HwndTopmost, _winBaseX, _winBaseY, _winW, _winH, SwpNoActivate);
        try { File.Delete(PosFile); } catch (IOException) { }
    }

    private static async Task MirrorAsync(CdpClient cdp, int screenWidth, CancellationToken ct)
    {
        // FIXED_WINDOW: окно островка создаётся один раз в максимальном размере для текущего
        // масштаба и НЕ двигается/не ресайзится на кадрах анимации (это и было причиной фризов DWM
        // и чёрных углов). Кадр страницы режется по силуэту и вклеивается в фиксированный буфер.
        // FPS: снимаем clip-область (только сам островок), а не весь вьюпорт, а альфа-маску кешируем
        // по геометрии — на кадр остаются лишь декод маленького JPEG-кропа, альфа-перемножение и
        // UpdateLayeredWindow (раньше маска строилась через GDI+ на каждом кадре и резала FPS).
        var id = 720000;
        var screenDc = GetDC(IntPtr.Zero);
        var memDc = CreateCompatibleDC(screenDc);
        IntPtr dib = IntPtr.Zero;
        var dibW = 0;
        var dibH = 0;
        IntPtr pixels = IntPtr.Zero;
        byte[]? boxBuf = null;
        // JPEG_REUSE: переиспользуем буферы декода, чтобы не аллоцировать на каждый кадр.
        byte[]? jpegBuf = null;
        var jpegStream = new MemoryStream();
        var fpsWatch = System.Diagnostics.Stopwatch.StartNew();
        var framesInWindow = 0;
        try
        {
            while (!ct.IsCancellationRequested)
            {
                await Task.Yield();
                Geometry g;
                lock (GeomSync)
                {
                    if (_geom is not { } cur)
                    {
                        Monitor.Wait(GeomSync, 15);
                        continue;
                    }
                    g = cur;
                }
                var hwnd = _native;
                if (hwnd == IntPtr.Zero)
                {
                    await Task.Delay(15, ct);
                    continue;
                }
                if (_dragging && (GetAsyncKeyState(VkLeftButton) & 0x8000) == 0)
                    _dragging = false;

                var boxW = (int)Math.Round(g.W * g.Dpr);
                var boxH = (int)Math.Round(g.H * g.Dpr);
                if (boxW <= 0 || boxH <= 0)
                {
                    await Task.Delay(15, ct);
                    continue;
                }
                var offsetX = (int)Math.Round((screenWidth - g.Iw * g.Dpr) / 2.0);
                var viewportMidX = (int)Math.Round(g.Iw * g.Dpr / 2.0);
                var scale = g.Scale > 0 ? g.Scale : 1;

                if (_winReady == 0)
                {
                    var maxW = Math.Min((int)Math.Round(660 * scale) + 8, (int)Math.Round(g.Iw * g.Dpr));
                    var maxH = Math.Min((int)Math.Round(430 * scale) + 8, (int)Math.Round(g.Ih * g.Dpr));
                    _winW = Math.Max(maxW, boxW);
                    _winH = Math.Max(maxH, boxH);
                    // MOVE_ISLAND: _winBaseX/_winBaseY — ЯКОРЬ, относительно которого остров центрирован
                    // внутри окна. Он не меняется ни при перетаскивании, ни при восстановлении позиции
                    // (иначе dstX скомпенсирует смещение и остров снова окажется по центру).
                    _winBaseX = offsetX + viewportMidX - _winW / 2;
                    _winBaseY = 0;
                    var winX = _winBaseX;
                    var winY = _winBaseY;
                    if (TryLoadWindowPos(_winW, _winH, out var savedX, out var savedY))
                    {
                        winX = savedX;
                        winY = savedY;
                    }
                    SetWindowPos(hwnd, HwndTopmost, winX, winY, _winW, _winH, SwpNoActivate);
                    _winReady = 1;
                }

                // Позиция островка внутри фиксированного окна фиксирована; если окно перетащили,
                // островок едет вместе с окном (рисуем в той же точке буфера).
                var dstX = offsetX + (int)Math.Round(g.X * g.Dpr) - _winBaseX;
                var dstY = (int)Math.Round(g.Y * g.Dpr) - _winBaseY;
                _hitX = dstX;
                _hitY = dstY;
                _hitW = boxW;
                _hitH = boxH;
                _hitRad = (int)Math.Round(g.Rad * scale);
                GetWindowRect(hwnd, out var winRect);
                lock (MapSync)
                    _mapping = new WindowMapping(winRect.L + dstX - (int)Math.Round(g.X * g.Dpr), winRect.T + dstY - (int)Math.Round(g.Y * g.Dpr), g.Dpr);

                var json = string.Create(CultureInfo.InvariantCulture,
                    $"{{\"id\":{id++},\"method\":\"Page.captureScreenshot\",\"params\":{{\"format\":\"jpeg\",\"quality\":70,\"fromSurface\":true,\"optimizeForSpeed\":true,\"clip\":{{\"x\":{g.X:0.##},\"y\":{g.Y:0.##},\"width\":{g.W:0.##},\"height\":{g.H:0.##},\"scale\":{g.Dpr:0.##}}}}}}}");
                string? response;
                try { response = await cdp.CallAsync(json, id - 1, ct); }
                catch (OperationCanceledException) { throw; }
                if (response is null)
                    return;
                int jpegLen;
                try
                {
                    using var doc = JsonDocument.Parse(response);
                    var data = doc.RootElement.GetProperty("result").GetProperty("data").GetString();
                    if (data is null)
                        continue;
                    // JPEG_REUSE: декодируем base64 в переиспользуемый буфер (без new byte[] на кадр).
                    if (jpegBuf is null || jpegBuf.Length < data.Length)
                        jpegBuf = new byte[data.Length];
                    if (!Convert.TryFromBase64Chars(data.AsSpan(), jpegBuf, out jpegLen))
                    {
                        await Task.Delay(15, ct);
                        continue;
                    }
                }
                catch (Exception ex) when (ex is JsonException or KeyNotFoundException or FormatException)
                {
                    await Task.Delay(15, ct);
                    continue;
                }

                // JPEG_REUSE: перезаписываем один MemoryStream и декодируем Bitmap из него (без new на кадр).
                jpegStream.SetLength(0);
                jpegStream.Position = 0;
                jpegStream.Write(jpegBuf, 0, jpegLen);
                jpegStream.Position = 0;
                System.Drawing.Bitmap crop;
                try { crop = new System.Drawing.Bitmap(jpegStream); }
                catch (Exception ex) when (ex is ArgumentException or OutOfMemoryException) { continue; }
                using (crop)
                {
                    var bw = crop.Width;
                    var bh = crop.Height;
                    if (bw <= 0 || bh <= 0)
                        continue;

                    if (dib == IntPtr.Zero || dibW != _winW || dibH != _winH)
                    {
                        if (dib != IntPtr.Zero)
                        {
                            SelectObject(memDc, IntPtr.Zero);
                            DeleteObject(dib);
                        }
                        var info = new BitmapInfoHeader
                        {
                            biSize = (uint)Marshal.SizeOf<BitmapInfoHeader>(),
                            biWidth = _winW,
                            biHeight = -_winH,
                            biPlanes = 1,
                            biBitCount = 32,
                        };
                        dib = CreateDIBSection(screenDc, ref info, 0, out pixels, IntPtr.Zero, 0);
                        if (dib == IntPtr.Zero)
                            return;
                        SelectObject(memDc, dib);
                        dibW = _winW;
                        dibH = _winH;
                        // DIB_FRESH: свежий DIB не инициализирован — зануляем один раз (быстрый memset).
                        unsafe { new Span<byte>(pixels.ToPointer(), _winW * 4 * _winH).Clear(); }
                    }
                    var winStride = _winW * 4;
                    var total = winStride * _winH;
                    // DIB_CLEAR: быстрый memset вместо Marshal.Copy(zero). Пропускаем, когда кадр целиком
                    // закрывает окно (все пиксели перезапишутся) — в раскрытом виде это экономит полный
                    // проход по ~734x481.
                    var coversWindow = dstX <= 0 && dstY <= 0 && dstX + bw >= _winW && dstY + bh >= _winH;
                    if (!coversWindow)
                    {
                        unsafe { new Span<byte>(pixels.ToPointer(), total).Clear(); }
                    }

                    // MASK_CACHE: маска строится один раз на геометрию, а не на каждый кадр.
                    byte[] mask;
                    if (_maskCache is not null && _maskW == bw && _maskH == bh && _maskGeom == g)
                    {
                        mask = _maskCache;
                    }
                    else
                    {
                        mask = BuildAlphaMask(g, bw, bh);
                        _maskCache = mask;
                        _maskW = bw;
                        _maskH = bh;
                        _maskGeom = g;
                    }

                    var boxStride = bw * 4;
                    if (boxBuf is null || boxBuf.Length < boxStride * bh)
                        boxBuf = new byte[boxStride * bh];

                    var bits = crop.LockBits(new System.Drawing.Rectangle(0, 0, bw, bh),
                        System.Drawing.Imaging.ImageLockMode.ReadOnly, System.Drawing.Imaging.PixelFormat.Format32bppArgb);
                    try
                    {
                        Marshal.Copy(bits.Scan0, boxBuf, 0, boxStride * bh);
                        // ISLAND_ALPHA: UpdateLayeredWindow с AC_SRC_ALPHA ожидает ПРЕУМНОЖЕННЫЙ
                        // альфа-канал. JPEG не хранит альфу: в углах страница прозрачна, и браузер
                        // кодирует её белым, поэтому просто обнулить альфу недостаточно — белый RGB
                        // остаётся и даёт белые уголки. Умножаем RGB на итоговую альфу маски.
                        // FAST_PREMUL: маска 255 почти всюду (JPEG даёт alpha=255), 0 — снаружи,
                        // 1–254 — только антиалиасинг кромки (~1–2% пикселей). Поэтому для 255 ничего
                        // не делаем, для 0 обнуляем 4 байта, а умножаем только кромку — минус ~98% умножений.
                        unsafe
                        {
                            fixed (byte* buf = boxBuf)
                            {
                                var p = buf;
                                for (var px = 0; px < bw * bh; px++)
                                {
                                    var m = mask[px];
                                    if (m == 255)
                                    {
                                        p += 4;
                                        continue;
                                    }
                                    if (m == 0)
                                    {
                                        p[0] = 0; p[1] = 0; p[2] = 0; p[3] = 0;
                                        p += 4;
                                        continue;
                                    }
                                    var a = (byte)(p[3] * m / 255);
                                    p[3] = a;
                                    p[0] = (byte)(p[0] * a / 255);
                                    p[1] = (byte)(p[1] * a / 255);
                                    p[2] = (byte)(p[2] * a / 255);
                                    p += 4;
                                }
                            }
                        }
                    }
                    finally
                    {
                        crop.UnlockBits(bits);
                    }

                    var firstRow = Math.Max(0, -dstY);
                    var lastRow = Math.Min(bh, _winH - dstY);
                    var firstCol = Math.Max(0, -dstX);
                    var lastCol = Math.Min(bw, _winW - dstX);
                    if (firstRow >= lastRow || firstCol >= lastCol)
                        continue;
                    var chunk = (lastCol - firstCol) * 4;
                    for (var row = firstRow; row < lastRow; row++)
                    {
                        var target = (dstX + firstCol) * 4 + (dstY + row) * winStride;
                        Marshal.Copy(boxBuf, row * boxStride + firstCol * 4, IntPtr.Add(pixels, target), chunk);
                    }

                    var size = new Size { cx = _winW, cy = _winH };
                    var srcPoint = new Point { X = 0, Y = 0 };
                    var blend = new BlendFunction { SourceConstantAlpha = 255, AlphaFormat = 1 };
                    // MOVE_ISLAND: позицию читаем заново под тем же локом, что и drag, и там же рисуем —
                    // иначе UpdateLayeredWindow с «прошлым» winRect откатывал окно на место при перетаскивании.
                    var painted = false;
                    lock (WinPosSync)
                    {
                        GetWindowRect(hwnd, out var dst);
                        var dstPoint = new Point { X = dst.L, Y = dst.T };
                        painted = UpdateLayeredWindow(hwnd, screenDc, ref dstPoint, ref size, memDc, ref srcPoint, 0, ref blend, UlwAlpha);
                    }
                    if (!painted)
                    {
                        if (!_paintErrorLogged)
                        {
                            _paintErrorLogged = true;
                            Log("UpdateLayeredWindow не удался, lastError=" + Marshal.GetLastWin32Error());
                        }
                        continue;
                    }
                    if (!_shown)
                    {
                        _shown = true;
                        ShowWindow(hwnd, SwShowNoActivate);
                        Log("островок показан: layered-окно " + _winW + "x" + _winH + " в " + winRect.L + "," + winRect.T);
                    }
                    if (_frames++ == 0)
                        Log("первый кадр: островок " + bw + "x" + bh + " px в окне " + _winW + "x" + _winH);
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
                    // MOVE_ISLAND: двигаем layered-окно сами по смещению курсора. WM_NCLBUTTONDOWN с
                    // HTCAPTION на окне без WS_CAPTION не всегда запускает штатный перенос — ручной
                    // цикл надёжен и не блокирует CDP-приёмник (бежит в отдельном Task).
                    {
                        var hwnd = _native;
                        if (hwnd != IntPtr.Zero && !_dragging)
                        {
                            _dragging = true;
                            _ = Task.Run(() => DragMove(hwnd, runCts.Token));
                        }
                    }
                    break;
                case "center":
                    CenterWindow();
                    break;
                case "desktop":
                    // ISLAND_DESKTOP: «Открыть десктоп» — поднять главное окно приложения.
                    try { _openDesktop?.Invoke(); }
                    catch (Exception ex) when (ex is InvalidOperationException or ObjectDisposedException) { Log("открыть десктоп: " + ex.GetType().Name); }
                    break;
                case "media":
                    // ISLAND_MEDIA: нативные мультимедийные клавиши Windows — prev/next/playpause/volup/voldown/mute.
                    {
                        var key = payload.TryGetProperty("key", out var k) ? k.GetString() : null;
                        switch (key)
                        {
                            case "prev": SendMediaKey(VkMediaPrevTrack); break;
                            case "next": SendMediaKey(VkMediaNextTrack); break;
                            case "playpause": SendMediaKey(VkMediaPlayPause); break;
                            case "volup": SendMediaKey(VkVolumeUp); break;
                            case "voldown": SendMediaKey(VkVolumeDown); break;
                            case "mute": SendMediaKey(VkVolumeMute); break;
                        }
                        break;
                    }
                case "url":
                    // ISLAND_URL: открыть ссылку в браузере пользователя (UseShellExecute) — только http(s).
                    {
                        var url = payload.TryGetProperty("url", out var u) ? u.GetString() : null;
                        if (!string.IsNullOrWhiteSpace(url)
                            && (url.StartsWith("http://", StringComparison.OrdinalIgnoreCase)
                                || url.StartsWith("https://", StringComparison.OrdinalIgnoreCase)))
                        {
                            try { Process.Start(new ProcessStartInfo(url) { UseShellExecute = true }); }
                            catch (Exception ex) { Log("открыть ссылку: " + ex.GetType().Name + ": " + ex.Message); }
                        }
                        break;
                    }
                case "off":
                    Log("островок выключен из настроек");
                    // PUMP_NONBLOCK: запись настроек — синхронный IO на диске; не делаем его на pump-потоке.
                    _ = Task.Run(() => ClientConfig.SaveIslandEnabled(false));
                    runCts.Cancel();
                    break;
                case "quit":
                    Log("«Закрыть Conexy» из настроек островка");
                    _ = Task.Run(() => ClientConfig.SaveIslandEnabled(false));
                    try { _quit?.Invoke(); } catch (ObjectDisposedException) { }
                    runCts.Cancel();
                    break;
                case "openArtifact":
                    // ISLAND_ARTIFACT: «Открыть» у артефакта — поднять визуальный десктоп на чате/артефакте.
                    {
                        var chatId = payload.TryGetProperty("chatId", out var chatEl) ? chatEl.GetString() : null;
                        var artifactId = payload.TryGetProperty("artifactId", out var artEl) ? artEl.GetString() : null;
                        if (!string.IsNullOrWhiteSpace(chatId) && !string.IsNullOrWhiteSpace(artifactId))
                        {
                            try { _openArtifact?.Invoke(chatId, artifactId); }
                            catch (Exception ex) when (ex is InvalidOperationException or ObjectDisposedException) { Log("открыть артефакт: " + ex.GetType().Name); }
                        }
                        break;
                    }
            }
        }
        catch (JsonException) { }
    }

    // ISLAND_MEDIA: постит нажатие и отпускание мультимедийной клавиши в системную очередь ввода.
    // keybd_event не требует message loop и корректно работает из CDP-приёмника (не UI-потока).
    private static void SendMediaKey(byte vk)
    {
        keybd_event(vk, 0, 0, UIntPtr.Zero);
        keybd_event(vk, 0, KeyEventfKeyUp, UIntPtr.Zero);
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
                _geom = new Geometry(dpr, iw, ih, bx, by, bw, bh, outline, dropRect, sx, sy, sw, sh, rad, GetDouble(payload, "s"));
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

    private static async Task DropStaleDevToolsPortAsync(CancellationToken ct)
    {
        var portFile = Path.Combine(ProfileDir, "DevToolsActivePort");
        if (!File.Exists(portFile))
            return;
        try
        {
            var lines = File.ReadAllLines(portFile);
            if (lines.Length > 0 && int.TryParse(lines[0].Trim(), NumberStyles.Integer, CultureInfo.InvariantCulture, out var port) && port > 0 && await IsPortAliveAsync(port, ct))
                return;
        }
        catch (Exception ex) when (ex is IOException or FormatException) { }
        try { File.Delete(portFile); } catch (Exception ex) when (ex is IOException or UnauthorizedAccessException) { }
    }

    private static async Task<bool> IsPortAliveAsync(int port, CancellationToken ct)
    {
        try
        {
            using var client = new System.Net.Sockets.TcpClient();
            // ISLAND_ALIVE: полностью асинхронная проверка порта (без task.Wait на потоке) — раньше
            // синхронное ожидание на TcpClient блокировало запуск островка.
            await client.ConnectAsync("127.0.0.1", port).WaitAsync(TimeSpan.FromMilliseconds(400), ct);
            return client.Connected;
        }
        catch (Exception ex) when (ex is System.Net.Sockets.SocketException or TimeoutException or OperationCanceledException or ObjectDisposedException)
        {
            return false;
        }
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

    /// <summary>MUTEX_OWNED: освобождаем только переданный мьютекс (тот, что создал сам Start), а не
    /// текущее статическое поле — так старый RunAsync не освободит мьютекс нового запуска.</summary>
    private static void ReleaseMutex(Mutex? mutex)
    {
        if (mutex is null)
            return;
        try { mutex.ReleaseMutex(); } catch (ApplicationException) { }
        mutex.Dispose();
        lock (Sync)
        {
            if (ReferenceEquals(_mutex, mutex))
                _mutex = null;
        }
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

    // ── OLE drag-and-drop файлов из Проводника на «полку» ──

    /// <summary>
    /// OLE_DROP_SIGNAL: асинхронно шлёт выражение на страницу островка через активный CDP-клиент.
    /// Не блокирует ни COM-коллбэк (STA-поток окна), ни pump-поток: отправка идёт в фоне.
    /// </summary>
    private static void PostToPage(string expr)
    {
        var cdp = _cdp;
        if (cdp is null)
            return;
        var id = Interlocked.Increment(ref _evalId);
        var json = string.Create(CultureInfo.InvariantCulture,
            $"{{\"id\":{id},\"method\":\"Runtime.evaluate\",\"params\":{{\"expression\":{JsonSerializer.Serialize(expr)},\"returnByValue\":false}}}}");
        _ = Task.Run(async () =>
        {
            try { await cdp.SendAsync(json, CancellationToken.None); }
            catch (Exception ex) when (ex is WebSocketException or InvalidOperationException or ObjectDisposedException) { }
        });
    }

    private static void SignalToPage(string type) =>
        PostToPage($"window.__conexyIsland && window.__conexyIsland('{type}')");

    private static void SignalToPage(string type, string jsonArg) =>
        PostToPage($"window.__conexyIsland && window.__conexyIsland('{type}', {jsonArg})");

    // COM-интерфейсы/структуры для IDropTarget (OLE drop). Поток окна — STA, это корректно для COM.
    [ComImport, Guid("00000122-0000-0000-C000-000000000046"), InterfaceType(ComInterfaceType.InterfaceIsIUnknown)]
    private interface IDropTarget
    {
        [PreserveSig] int DragEnter(IDataObject pDataObj, uint grfKeyState, POINTL pt, ref uint pdwEffect);
        [PreserveSig] int DragOver(uint grfKeyState, POINTL pt, ref uint pdwEffect);
        [PreserveSig] int DragLeave();
        [PreserveSig] int Drop(IDataObject pDataObj, uint grfKeyState, POINTL pt, ref uint pdwEffect);
    }

    // IDataObject: нужен только GetData (первый vtable-слот), чтобы вытащить HDROP из CF_HDROP.
    [ComImport, Guid("0000010E-0000-0000-C000-000000000046"), InterfaceType(ComInterfaceType.InterfaceIsIUnknown)]
    private interface IDataObject
    {
        [PreserveSig] int GetData(ref FORMATETC format, out STGMEDIUM medium);
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct FORMATETC
    {
        public ushort cfFormat;
        public IntPtr ptd;
        public uint dwAspect;
        public int lindex;
        public uint tymed;
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct STGMEDIUM
    {
        public uint tymed;
        public IntPtr unionmember;   // HGLOBAL (HDROP) при TYMED_HGLOBAL
        public IntPtr pUnkForRelease;
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct POINTL { public int x; public int y; }

    private const ushort CfHdrop = 15;
    private const uint TymedHglobal = 1;
    private const uint DvAspectContent = 1;
    private const uint DropEffectNone = 0;
    private const uint DropEffectCopy = 1;
    private const int SOk = 0;
    private const uint DragQueryFileAll = 0xFFFFFFFF;

    // OLE_DROP: ComVisible + явный GUID — без них CLR не создаёт CCW для управляемого DropTarget, и
    // RegisterDragDrop не может передать его в OLE (ошибка E_OUTOFMEMORY).
    [ComVisible(true), Guid("9F8E2D1C-4B3A-4C2E-9D1F-8A7B6C5D4E3F")]
    private sealed class DropTarget : IDropTarget
    {
        private bool _inside;

        public int DragEnter(IDataObject pDataObj, uint grfKeyState, POINTL pt, ref uint pdwEffect)
        {
            if (Inside(pt))
            {
                pdwEffect = DropEffectCopy;
                SetInside(true);
            }
            else
            {
                pdwEffect = DropEffectNone;
                SetInside(false);
            }
            return SOk;
        }

        public int DragOver(uint grfKeyState, POINTL pt, ref uint pdwEffect)
        {
            // OLE_DROP_HIT: реагируем только над силуэтом островка (клик-сквозь вне силуэта отдаёт
            // окну HTTRANSPARENT, но вторичная проверка по _hitX/_hitW держит и скруглённые углы).
            if (Inside(pt))
            {
                pdwEffect = DropEffectCopy;
                SetInside(true);
            }
            else
            {
                pdwEffect = DropEffectNone;
                SetInside(false);
            }
            return SOk;
        }

        public int DragLeave()
        {
            SetInside(false);   // шлёт dragleave на фронте «внутри→вне»
            return SOk;
        }

        public int Drop(IDataObject pDataObj, uint grfKeyState, POINTL pt, ref uint pdwEffect)
        {
            if (!Inside(pt))
            {
                pdwEffect = DropEffectNone;
                SetInside(false);
                return SOk;
            }
            pdwEffect = DropEffectCopy;
            SetInside(false);
            var paths = ReadFiles(pDataObj);
            SignalToPage("drop", JsonSerializer.Serialize(paths));
            return SOk;
        }

        // SIGNAL_ONCE: dragenter шлём только на фронте «вне→внутри», иначе DragOver спамил бы CDP.
        private void SetInside(bool value)
        {
            if (value && !_inside)
                SignalToPage("dragenter");
            if (!value && _inside)
                SignalToPage("dragleave");
            _inside = value;
        }

        private static bool Inside(POINTL pt)
        {
            var hwnd = _native;
            if (hwnd == IntPtr.Zero || _winReady == 0 || _hitW <= 0 || _hitH <= 0)
                return false;
            var p = new Point { X = pt.x, Y = pt.y };
            if (!ScreenToClient(hwnd, ref p))
                return false;
            return p.X >= _hitX && p.Y >= _hitY && p.X < _hitX + _hitW && p.Y < _hitY + _hitH;
        }

        private static List<string> ReadFiles(IDataObject data)
        {
            var result = new List<string>();
            var fmt = new FORMATETC { cfFormat = CfHdrop, ptd = IntPtr.Zero, dwAspect = DvAspectContent, lindex = -1, tymed = TymedHglobal };
            var medium = default(STGMEDIUM);
            try
            {
                if (data.GetData(ref fmt, out medium) != SOk || medium.tymed != TymedHglobal || medium.unionmember == IntPtr.Zero)
                    return result;
                var count = DragQueryFile(medium.unionmember, DragQueryFileAll, null, 0);
                for (uint i = 0; i < count; i++)
                {
                    var sb = new System.Text.StringBuilder(32768);
                    if (DragQueryFile(medium.unionmember, i, sb, (uint)sb.Capacity) > 0)
                        result.Add(sb.ToString());
                }
            }
            finally
            {
                if (medium.unionmember != IntPtr.Zero)
                    ReleaseStgMedium(ref medium);
            }
            return result;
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
    [DllImport("user32.dll", SetLastError = true)] private static extern void keybd_event(byte bVk, byte bScan, uint dwFlags, UIntPtr dwExtraInfo);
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
    [DllImport("ole32.dll")] private static extern int OleInitialize(IntPtr reserved);
    [DllImport("ole32.dll")] private static extern void OleUninitialize();
    [DllImport("ole32.dll")] private static extern int RegisterDragDrop(IntPtr hwnd, IDropTarget pDropTarget);
    [DllImport("ole32.dll")] private static extern int RevokeDragDrop(IntPtr hwnd);
    [DllImport("ole32.dll")] private static extern void ReleaseStgMedium(ref STGMEDIUM medium);
    [DllImport("shell32.dll", CharSet = CharSet.Unicode)] private static extern uint DragQueryFile(IntPtr hDrop, uint iFile, System.Text.StringBuilder? lpszFile, uint cch);
    [DllImport("user32.dll")] private static extern bool ScreenToClient(IntPtr hwnd, ref Point lpPoint);
}