using System.Diagnostics;
using System.Globalization;
using System.Runtime.InteropServices;
using System.Text.Json;
using Microsoft.Web.WebView2.Core;

namespace ConexyAI.Desktop;

// ISLAND_WINDOW: компаньон демона. Видимая сущность — нативное Win32-окно (WS_POPUP, toolwindow,
// topmost) поверх всех приложений по центру сверху. Внутри живёт WebView2, который рисует страницу
// /island НАТИВНО (без screenshot-зеркала через CDP): текст чёткий, ввод мыши/клавиатуры и
// HTML5-drag из Проводника работают напрямую. Прозрачность — через WS_EX_NOREDIRECTIONBITMAP +
// DefaultBackgroundColor = Transparent, поэтому CSS border-radius пилюли даёт честные скруглённые
// углы. Клик-сквозь по углам — WM_NCHITTEST по скруглённому силуэту из {t:'size', w, h, r}.
internal static class IslandWindow
{
    public const string WindowTitle = "ConexyAI Island";
    public const string Route = "/island";

    private const string MutexName = @"Local\ConexyAI-Island";
    private const string ProfileFolderName = "island-window";
    private const string NativeClass = "ConexyIslandWebView2";

    private const int WmClose = 0x0010;
    private const int WmDestroy = 0x0002;
    private const int WmEraseBkgnd = 0x0014;
    private const int WmNcHitTest = 0x0084;
    private const int WmMouseActivate = 0x0021;
    private const int HtTransparent = -1;
    private const int HtClient = 1;
    private const uint SwpNoActivate = 0x0010;
    private const uint SwpNoZOrder = 0x0004;
    private const int SwShowNoActivate = 4;
    private const uint WsExToolWindow = 0x00000080;
    private const uint WsExTopmost = 0x00000008;
    // ISLAND_TRANSPARENT: без этого флага WebView2 с прозрачным DefaultBackgroundColor рисует
    // непрозрачный прямоугольник. Флаг включает композицию окна через DWM, и прозрачные пиксели
    // страницы показывают рабочий стол под островком.
    private const uint WsExNoRedirectionBitmap = 0x00200000;
    private const uint WsPopup = 0x80000000;
    // ISLAND_WV2_VISIBLE: окно создаём СРАЗУ видимым. Иначе WebView2 создаёт свои дочерние HWND
    // (Chrome_WidgetWin_0 / Chrome_RenderWidgetHostHWND) скрытыми (без WS_VISIBLE) — и после
    // ShowWindow(родителя) контент так и не отрисовывается: окно показывает пустой чёрный фон.
    private const uint WsVisible = 0x10000000;
    private const int VkLeftButton = 0x01;
    // ISLAND_MEDIA: виртуальные коды мультимедийных клавиш Windows (постим через keybd_event).
    private const byte VkMediaPrevTrack = 0xB1;
    private const byte VkMediaNextTrack = 0xB0;
    private const byte VkMediaPlayPause = 0xB3;
    private const byte VkVolumeUp = 0xAF;
    private const byte VkVolumeDown = 0xAE;
    private const byte VkVolumeMute = 0xAD;
    private const uint KeyEventfKeyUp = 0x0002;
    private static readonly IntPtr HwndTopmost = new(-1);
    private static readonly IntPtr ArrowCursor = LoadCursor(IntPtr.Zero, new IntPtr(32512));

    // ISLAND_REGION_FALLBACK: запасной путь прозрачности, если скругление через композицию вдруг
    // не сработает на конкретной машине — окно точно по размеру пилюли + регион из CreateRoundRectRgn.
    // По умолчанию выключен: регион даёт ступенчатые (не антиалиасированные) углы, поэтому основной
    // путь — прозрачный фон WebView2. Не const, чтобы компилятор не отбрасывал ветку как мёртвую.
    private static readonly bool UseRegionFallback = false;

    private static readonly object Sync = new();
    private static readonly object LogSync = new();
    private static Mutex? _mutex;
    private static CancellationTokenSource? _cts;
    private static Task? _task;
    private static volatile IntPtr _native;
    private static Thread? _nativeThread;
    private static WndProcDelegate? _wndProc;
    private static CoreWebView2Controller? _controller;
    private static Action? _quit;
    private static Action? _openDesktop;
    private static Action<string, string>? _openArtifact;
    // ISLAND_GEN: номер поколения запуска — защищает очистку от гонки «старый finally против нового Start».
    private static long _generation;
    private static readonly ManualResetEventSlim WindowReady = new(false);
    private static volatile bool _dragging;
    // ISLAND_SIZE: физический размер окна и радиус скругления пилюли (в пикселях). Окно == пилюле,
    // поэтому hit-test проверяет скруглённый прямоугольник (0,0,_winW,_winH,_hitRad).
    private static volatile int _winW;
    private static volatile int _winH;
    private static volatile int _hitRad;
    private static volatile int _sized; // 0/1 — получили ли первый {t:'size'}
    private static volatile int _dpi = 96;
    // ISLAND_CONTROL: кэш реальных громкости/яркости (обновляет фоновый поток, отдаём странице).
    private static int _sysVolume = -1;
    private static int _sysBright = -1;

    public static string LogPath => Path.Combine(ProjectStore.ConfigDir, "island-window.log");
    public static string ProfileDir => Path.Combine(ProjectStore.ConfigDir, ProfileFolderName);
    /// <summary>
    /// ISLAND_WV2_PROFILE: отдельный профиль WebView2, чтобы не переиспользовать каталог старого
    /// headless-Chromium (его кэш/состояние заставлял WebView2 виснуть на загрузке страницы).
    /// </summary>
    private static string WebView2ProfileDir => Path.Combine(ProjectStore.ConfigDir, "island-webview2");
    /// <summary>MOVE_POS: сохранённая позиция окна островка (x,y) — восстанавливается при старте.</summary>
    private static string PosFile => Path.Combine(ProfileDir, "island-window.pos");
    public static bool IsSupported
    {
        get
        {
            if (!OperatingSystem.IsWindows())
                return false;
            try
            {
                _ = CoreWebView2Environment.GetAvailableBrowserVersionString();
                return true;
            }
            catch (Exception ex) when (ex is WebView2RuntimeNotFoundException or DllNotFoundException)
            {
                return false;
            }
        }
    }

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
        var runtime = "не Windows";
        if (OperatingSystem.IsWindows())
        {
            try { runtime = "WebView2 Runtime: " + CoreWebView2Environment.GetAvailableBrowserVersionString(); }
            catch (Exception ex) when (ex is WebView2RuntimeNotFoundException or DllNotFoundException) { runtime = "WebView2 Runtime не найден"; }
        }
        return string.Join("\n  ", new List<string>
        {
            enabled
                ? "Островок: включён (висит поверх всех приложений по центру сверху, без окна)."
                : "Островок: выключен. Включить: /island on.",
            IsRunning ? "Островок работает." : "Островок остановлен — /island on поднимет его.",
            runtime,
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
            Log("островок: цикл запущен (нативный WebView2)");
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
        // несовпадение и не тронет ресурсы, которые мы чистим здесь.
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
        CloseController();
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
            // ISLAND_GEN: чистим только если мы — актуальное поколение.
            if (Volatile.Read(ref _generation) == myGen)
            {
                CloseController();
                DestroyNative();
                ClearState();
                ReleaseMutex(myMutex);
            }
        }
    }

    private static async Task<bool> RunOnceAsync(ServerClient? server, CancellationToken ct, long myGen)
    {
        try
        {
            Directory.CreateDirectory(ProfileDir);
            // ISLAND_HANDOFF_RETRY: VPN-прокси рвёт соединение с сервером — desktop-handoff бывает
            // null (connection closed). Пробуем несколько раз с паузой, чтобы островок не остался пустым.
            string? handoff = null;
            for (var attempt = 0; attempt < 5 && handoff is null; attempt++)
            {
                if (attempt > 0)
                    await Task.Delay(800, ct);
                handoff = server is null ? null : await server.CreateVisualHandoffAsync(ct);
            }
            var url = BuildUrl(server?.BaseUrl, handoff);

            var closed = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);
            using var runCts = CancellationTokenSource.CreateLinkedTokenSource(ct);
            StartNativeWindow(url, runCts, closed);

            if (!WindowReady.Wait(TimeSpan.FromSeconds(15)))
            {
                Log("нативное окно островка не создалось");
                return false;
            }
            return await closed.Task.WaitAsync(runCts.Token);
        }
        catch (OperationCanceledException) { return false; }
        catch (Exception ex)
        {
            Log("островок WebView2: " + ex.GetType().Name + ": " + ex.Message);
            return false;
        }
        finally
        {
            if (Volatile.Read(ref _generation) == myGen)
            {
                CloseController();
                DestroyNative();
                ClearState();
            }
        }
    }

    // ── Нативное окно + WebView2 (всё на одном STA-потоке с message-loop) ──

    private static void StartNativeWindow(string url, CancellationTokenSource runCts, TaskCompletionSource<bool> closed)
    {
        if (_nativeThread is { IsAlive: true })
            return;
        WindowReady.Reset();
        _nativeThread = new Thread(() => NativeThreadBody(url, runCts, closed))
        {
            IsBackground = true,
            Name = "conexy-island-webview2",
        };
        _nativeThread.SetApartmentState(ApartmentState.STA);
        _nativeThread.Start();
    }

    private static void NativeThreadBody(string url, CancellationTokenSource runCts, TaskCompletionSource<bool> closed)
    {
        var connected = false;
        CoreWebView2Controller? controller = null;
        // ISLAND_CONTROL: фоновый опрос реальных громкости/яркости ПК. WMI (яркость) медленный и
        // блокировал бы STA-поток — поэтому читаем здесь, а странице отдаём из кэша.
        _ = Task.Run(async () =>
        {
            while (!runCts.IsCancellationRequested)
            {
                try
                {
                    Volatile.Write(ref _sysVolume, SystemControl.GetVolume());
                    Volatile.Write(ref _sysBright, SystemControl.GetBrightness());
                }
                catch { /* ignore */ }
                try { await Task.Delay(4000, runCts.Token).ConfigureAwait(false); }
                catch (OperationCanceledException) { break; }
            }
        });
        try
        {
            var wc = new WndClass
            {
                lpfnWndProc = Marshal.GetFunctionPointerForDelegate(_wndProc = WndProc),
                hInstance = GetModuleHandle(null),
                lpszClassName = NativeClass,
                hCursor = ArrowCursor,
                hbrBackground = IntPtr.Zero,
            };
            RegisterClass(ref wc);
            _native = CreateWindowEx(
                WsExNoRedirectionBitmap | WsExToolWindow | WsExTopmost,
                NativeClass, WindowTitle, WsPopup | WsVisible,
                0, 0, 1, 1, IntPtr.Zero, IntPtr.Zero, wc.hInstance, IntPtr.Zero);
            if (_native == IntPtr.Zero)
            {
                Log("не удалось создать нативное окно островка, lastError=" + Marshal.GetLastWin32Error());
                return;
            }
            Log("нативное окно островка создано hwnd=" + _native);
            WindowReady.Set();

            // ISLAND_ENV_FLAGS: глушим лишний UI WebView2 (Edge sidebar/PDF/SmartScreen), разрешаем
            // автовоспроизведение и фиксируем per-monitor DPI-awareness встроенного браузера.
            var options = new CoreWebView2EnvironmentOptions
            {
                AdditionalBrowserArguments =
                    "--disable-features=msWebOOUI,msPdfOOUI,msSmartScreenProtection " +
                    "--autoplay-policy=no-user-gesture-required " +
                    // NO_PROXY: VPN-прокси (127.0.0.1:108xx) рвёт conexyai.ru и не маршрутизирует
                    // api.open-meteo.com — островку нужен прямой доступ (погода + сама страница).
                    "--no-proxy-server",
            };
            // ISLAND_WV2_PUMP: CreateCoreWebView2ControllerAsync завершается через сообщения окна;
            // блокирующий .GetResult() на STA-потоке ДО старта message-loop даёт deadlock. Поэтому во
            // время ожидания прокачиваем очередь сообщений окна (PeekMessage+Dispatch).
            var env = WaitWithPump(CoreWebView2Environment.CreateAsync(userDataFolder: WebView2ProfileDir, options: options));
            controller = WaitWithPump(env.CreateCoreWebView2ControllerAsync(_native));
            lock (Sync) _controller = controller;

            // ISLAND_DPI: UseRawPixels — Bounds в физических пикселях; RasterizationScale = dpi/96
            // задаёт, как CSS-пиксели страницы ложатся на физические (devicePixelRatio).
            controller.BoundsMode = CoreWebView2BoundsMode.UseRawPixels;
            _dpi = GetDpiForWindowSafe(_native);
            controller.RasterizationScale = _dpi / 96.0;
            controller.DefaultBackgroundColor = System.Drawing.Color.Transparent;
            var settings = controller.CoreWebView2.Settings;
            settings.AreDefaultScriptDialogsEnabled = false;
            settings.AreDevToolsEnabled = false;
            settings.IsStatusBarEnabled = false;
            settings.IsZoomControlEnabled = false;

            controller.CoreWebView2.WebMessageReceived += (_, e) =>
            {
                try { Log("webmsg raw: " + e.WebMessageAsJson); } catch { }
                OnWebMessage(controller, e, runCts);
            };
            controller.CoreWebView2.NavigationCompleted += (_, e) =>
            {
                Log("WebView2 NavigationCompleted: success=" + e.IsSuccess + " status=" + (int)e.HttpStatusCode + " err=" + e.WebErrorStatus);
            };
            controller.CoreWebView2.ProcessFailed += (_, e) =>
            {
                if (e.ProcessFailedKind is CoreWebView2ProcessFailedKind.BrowserProcessExited
                    or CoreWebView2ProcessFailedKind.RenderProcessExited
                    or CoreWebView2ProcessFailedKind.RenderProcessUnresponsive
                    or CoreWebView2ProcessFailedKind.FrameRenderProcessExited)
                {
                    Log("процесс WebView2 упал: " + e.ProcessFailedKind + " " + e.ProcessDescription);
                    try { runCts.Cancel(); } catch (ObjectDisposedException) { }
                }
            };

            controller.CoreWebView2.Navigate(url);
            connected = true;
            Log("страница островка загружается в WebView2: " + url);

            while (GetMessage(out var msg, IntPtr.Zero, 0, 0) > 0)
            {
                TranslateMessage(ref msg);
                DispatchMessage(ref msg);
            }
        }
        catch (Exception ex)
        {
            Log("поток окна WebView2: " + ex.GetType().Name + ": " + ex.Message);
        }
        finally
        {
            // Закрываем ИМЕННО свой локальный контроллер, а не поле: так старый STA-поток не
            // закроет контроллер нового запуска, если новый Start() случился до его выхода.
            if (controller is not null)
            {
                lock (Sync) { if (ReferenceEquals(_controller, controller)) _controller = null; }
                try { controller.Close(); } catch (Exception) { }
            }
            WindowReady.Set();
            closed.TrySetResult(connected);
        }
    }

    /// <summary>
    /// ISLAND_WV2_PUMP: синхронно ждём WebView2-инициализацию, прокачивая очередь сообщений окна.
    /// Без этого CreateCoreWebView2ControllerAsync зависает на STA-потоке (сообщения некому разобрать).
    /// </summary>
    private static T WaitWithPump<T>(Task<T> task)
    {
        while (!task.IsCompleted)
        {
            if (PeekMessage(out var msg, IntPtr.Zero, 0, 0, 1 /* PM_REMOVE */))
            {
                TranslateMessage(ref msg);
                DispatchMessage(ref msg);
            }
            else
            {
                try { task.Wait(5); } catch (AggregateException) { /* пробросим ниже через GetResult */ }
            }
        }
        return task.GetAwaiter().GetResult();
    }

    private static IntPtr WndProc(IntPtr hwnd, uint msg, IntPtr wParam, IntPtr lParam)
    {
        switch (msg)
        {
            case WmNcHitTest:
            {
                // CLICK_THROUGH: окно == пилюле; вне скруглённого силуэта отдаём HTTRANSPARENT(-1),
                // и клик уходит в приложение под островком.
                if (_sized == 0 || _winW <= 0 || _winH <= 0)
                    return new IntPtr(HtTransparent);
                if (!GetWindowRect(hwnd, out var winRect))
                    return new IntPtr(HtClient);
                var screenX = (short)((long)lParam & 0xFFFF);
                var screenY = (short)(((long)lParam >> 16) & 0xFFFF);
                var cx = screenX - winRect.L;
                var cy = screenY - winRect.T;
                if (cx < 0 || cy < 0 || cx >= _winW || cy >= _winH)
                    return new IntPtr(HtTransparent);
                var r = Math.Max(0, Math.Min(_hitRad, Math.Min(_winW, _winH) / 2));
                if (r > 0)
                {
                    var dx = Math.Min(cx, _winW - cx);
                    var dy = Math.Min(cy, _winH - cy);
                    if (dx < r && dy < r)
                    {
                        var ddx = r - dx;
                        var ddy = r - dy;
                        if (ddx * ddx + ddy * ddy > r * r)
                            return new IntPtr(HtTransparent);
                    }
                }
                return new IntPtr(HtClient);
            }
            case WmMouseActivate:
                return new IntPtr(1); // MA_ACTIVATE
            case WmEraseBkgnd:
                // ISLAND_ALPHA: фон не затираем (возврат 1 = «фон стёрт»), чтобы белая кисть не светилась.
                return new IntPtr(1);
            case WmDestroy:
                PostQuitMessage(0);
                return IntPtr.Zero;
        }
        return DefWindowProc(hwnd, msg, wParam, lParam);
    }

    // ── Канал страница → демон (window.chrome.webview.postMessage) ──

    private static void OnWebMessage(CoreWebView2Controller controller, CoreWebView2WebMessageReceivedEventArgs e, CancellationTokenSource runCts)
    {
        if (!TryGetPayload(e, out var payload) || payload.ValueKind != JsonValueKind.Object)
            return;
        if (!payload.TryGetProperty("t", out var t) || t.GetString() is not { } kind)
            return;
        Log("web-msg: " + kind);
        switch (kind)
        {
            case "size":
                HandleSize(controller, payload);
                break;
            case "drag":
                // MOVE_ISLAND: двигаем окно сами по смещению курсора (страница сообщила, что пользователь
                // потащил островок за шапку). Надёжнее WM_NCLBUTTONDOWN на окне без WS_CAPTION.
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
            case "control.get":
                // ISLAND_CONTROL: страница запрашивает реальные громкость/яркость — отдаём из кэша,
                // который обновляет фоновый поток (WMI/COM нельзя звать на STA-потоке — заморозит UI).
                PostToPage(new { t = "control", volume = Volatile.Read(ref _sysVolume), brightness = Volatile.Read(ref _sysBright) });
                break;
            case "volume.set":
                {
                    var v = (int)GetDouble(payload, "v");
                    if (v is >= 0 and <= 100)
                        _ = Task.Run(() => { SystemControl.SetVolume(v); Volatile.Write(ref _sysVolume, v); });
                }
                break;
            case "brightness.set":
                {
                    var v = (int)GetDouble(payload, "v");
                    if (v is >= 0 and <= 100)
                        _ = Task.Run(() => { SystemControl.SetBrightness(v); Volatile.Write(ref _sysBright, v); });
                }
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
                }
                break;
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
                }
                break;
            case "off":
                Log("островок выключен из настроек");
                _ = Task.Run(() => ClientConfig.SaveIslandEnabled(false));
                try { runCts.Cancel(); } catch (ObjectDisposedException) { }
                break;
            case "quit":
                Log("«Закрыть Conexy» из настроек островка");
                _ = Task.Run(() => ClientConfig.SaveIslandEnabled(false));
                try { _quit?.Invoke(); } catch (ObjectDisposedException) { }
                try { runCts.Cancel(); } catch (ObjectDisposedException) { }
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
                }
                break;
        }
    }

    private static bool TryGetPayload(CoreWebView2WebMessageReceivedEventArgs e, out JsonElement payload)
    {
        payload = default;
        string raw;
        try { raw = e.WebMessageAsJson; }
        catch (Exception ex) when (ex is InvalidOperationException or ArgumentException) { return false; }
        if (string.IsNullOrWhiteSpace(raw))
            return false;
        try
        {
            using var doc = JsonDocument.Parse(raw);
            var root = doc.RootElement;
            // Страница шлёт window.chrome.webview.postMessage(JSON.stringify(payload)) — тогда приходит
            // строка, внутри которой лежит JSON объекта; постят и сам объект — тогда это уже объект.
            if (root.ValueKind == JsonValueKind.String)
            {
                var inner = root.GetString();
                if (string.IsNullOrWhiteSpace(inner))
                    return false;
                using var innerDoc = JsonDocument.Parse(inner);
                payload = innerDoc.RootElement.Clone();
                return true;
            }
            payload = root.Clone();
            return true;
        }
        catch (JsonException) { return false; }
    }

    /// <summary>
    /// ISLAND_SIZE: страница сообщает реальный размер пилюли (CSS px) и радиус скругления. Ресайзим
    /// окно до w*dpi/96 и кладём WebView2 в те же физические пиксели (BoundsMode=UseRawPixels).
    /// </summary>
    private static void HandleSize(CoreWebView2Controller controller, JsonElement payload)
    {
        try
        {
            var w = GetDouble(payload, "w");
            var h = GetDouble(payload, "h");
            var r = GetDouble(payload, "r");
            if (w <= 0 || h <= 0)
                return;
            var hwnd = _native;
            if (hwnd == IntPtr.Zero)
                return;

            var dpi = GetDpiForWindowSafe(hwnd);
            var scale = dpi / 96.0;
            var winW = Math.Max(1, (int)Math.Round(w * scale));
            var winH = Math.Max(1, (int)Math.Round(h * scale));
            var rad = Math.Max(0, (int)Math.Round(r * scale));

            _winW = winW;
            _winH = winH;
            _hitRad = rad;
            _dpi = dpi;

            try
            {
                controller.RasterizationScale = scale;
                controller.Bounds = new System.Drawing.Rectangle(0, 0, winW, winH);
            }
            catch (Exception ex) when (ex is InvalidOperationException or ObjectDisposedException or COMException)
            {
                Log("Bounds WebView2: " + ex.GetType().Name);
            }

            int x;
            int y;
            if (_sized == 0)
            {
                // Первый размер: сверху по центру или восстановленная позиция прошлого запуска.
                if (TryLoadWindowPos(winW, winH, out x, out y)) { }
                else { x = (GetSystemMetrics(0) - winW) / 2; y = 0; }
            }
            else if (GetWindowRect(hwnd, out var rect))
            {
                // Ресайз при анимации раскрытия: держим горизонтальный центр и верх окна.
                x = rect.L + ((rect.R - rect.L) - winW) / 2;
                y = rect.T;
            }
            else
            {
                x = (GetSystemMetrics(0) - winW) / 2;
                y = 0;
            }
            SetWindowPos(hwnd, HwndTopmost, x, y, winW, winH, SwpNoActivate);

            if (Interlocked.Exchange(ref _sized, 1) == 0)
            {
                ShowWindow(hwnd, SwShowNoActivate);
                Log("островок показан: WebView2 " + winW + "x" + winH + " (dpi=" + dpi + ", r=" + rad + ")");
            }

            if (UseRegionFallback)
                ApplyRoundedRegion(hwnd, winW, winH, rad);
        }
        catch (Exception ex) when (ex is InvalidOperationException or KeyNotFoundException) { }
    }

    private static double GetDouble(JsonElement element, string name) =>
        element.TryGetProperty(name, out var value) && value.TryGetDouble(out var number) ? number : 0;

    // ── Канал демон → страница (нужен редко: HTML5-drag Проводника идёт нативно) ──

    /// <summary>
    /// ISLAND_POST: отправка JSON-объекта на страницу островка через PostWebMessageAsJson.
    /// Сейчас не используется: drag-файлов из Проводника и остальные сигналы идут нативно через
    /// WebView2. Оставлен на случай будущих команд странице.
    /// </summary>
    private static void PostToPage(object payload)
    {
        CoreWebView2Controller? controller;
        lock (Sync) controller = _controller;
        if (controller is null)
            return;
        try
        {
            controller.CoreWebView2.PostWebMessageAsJson(JsonSerializer.Serialize(payload));
        }
        catch (Exception ex) when (ex is InvalidOperationException or ObjectDisposedException or COMException) { }
    }

    // ISLAND_MEDIA: постит нажатие и отпускание мультимедийной клавиши в системную очередь ввода.
    private static void SendMediaKey(byte vk)
    {
        keybd_event(vk, 0, 0, UIntPtr.Zero);
        keybd_event(vk, 0, KeyEventfKeyUp, UIntPtr.Zero);
    }

    // ── Позиция окна: перетаскивание, центр, сохранение ──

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
    /// MOVE_ISLAND: ручной перенос окна по смещению курсора от точки нажатия. По отпусканию сохраняем.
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
            // MOVE_POS_OFFSCREEN: не восстанавливаем позицию, где верх островка уходит за верх экрана
            // (раньше sy < -40 допускал y=-8 — островок «прятался» над краем, и его не было видно).
            if (sx < -winW + 60 || sx > screenW - 60 || sy < 0 || sy > screenH - 60)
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
        if (hwnd == IntPtr.Zero || _winW <= 0 || _winH <= 0)
            return;
        var x = (GetSystemMetrics(0) - _winW) / 2;
        var y = 0;
        SetWindowPos(hwnd, HwndTopmost, x, y, _winW, _winH, SwpNoActivate);
        try { File.Delete(PosFile); } catch (IOException) { }
    }

    // ── Служебное: очистка, регион-fallback, лог, мьютекс ──

    private static void DestroyNative()
    {
        var hwnd = _native;
        _native = IntPtr.Zero;
        if (hwnd != IntPtr.Zero)
            PostMessage(hwnd, WmClose, IntPtr.Zero, IntPtr.Zero);
        _nativeThread = null;
    }

    private static void CloseController()
    {
        CoreWebView2Controller? controller;
        lock (Sync) { controller = _controller; _controller = null; }
        if (controller is null)
            return;
        try { controller.Close(); } catch (Exception) { }
    }

    private static void ClearState()
    {
        _dragging = false;
        _sized = 0;
        _winW = 0;
        _winH = 0;
        _hitRad = 0;
        _dpi = 96;
    }

    private static void ApplyRoundedRegion(IntPtr hwnd, int w, int h, int rad)
    {
        try
        {
            var rr = Math.Max(0, Math.Min(rad, Math.Min(w, h) / 2));
            var region = rr > 0 ? CreateRoundRectRgn(0, 0, w + 1, h + 1, rr * 2, rr * 2) : IntPtr.Zero;
            SetWindowRgn(hwnd, region, true);
        }
        catch (Exception ex) when (ex is EntryPointNotFoundException or DllNotFoundException) { }
    }

    internal static string BuildUrl(string? serverUrl, string? handoff)
    {
        var baseUrl = string.IsNullOrWhiteSpace(serverUrl) ? "https://conexyai.ru" : serverUrl.TrimEnd('/');
        var url = baseUrl + Route;
        if (!string.IsNullOrWhiteSpace(handoff))
            url += "?handoff=" + Uri.EscapeDataString(handoff);
        return url;
    }

    /// <summary>MUTEX_OWNED: освобождаем только переданный мьютекс (тот, что создал сам Start).</summary>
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

    private static int GetDpiForWindowSafe(IntPtr hwnd)
    {
        try
        {
            var dpi = GetDpiForWindow(hwnd);
            return dpi > 0 ? (int)dpi : 96;
        }
        catch (Exception ex) when (ex is EntryPointNotFoundException or DllNotFoundException) { return 96; }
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

    // ── Win32 ──

    private delegate IntPtr WndProcDelegate(IntPtr hwnd, uint msg, IntPtr wParam, IntPtr lParam);

    [StructLayout(LayoutKind.Sequential)]
    private struct Point { public int X; public int Y; }

    [StructLayout(LayoutKind.Sequential)]
    private struct Rect { public int L; public int T; public int R; public int B; }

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

    [DllImport("user32.dll", CharSet = CharSet.Unicode)] private static extern ushort RegisterClass(ref WndClass wc);
    [DllImport("user32.dll", CharSet = CharSet.Unicode)] private static extern IntPtr CreateWindowEx(uint exStyle, string className, string windowName, uint style, int x, int y, int w, int h, IntPtr parent, IntPtr menu, IntPtr instance, IntPtr param);
    [DllImport("user32.dll")] private static extern IntPtr DefWindowProc(IntPtr hwnd, uint msg, IntPtr wParam, IntPtr lParam);
    [DllImport("user32.dll")] private static extern int GetMessage(out Msg msg, IntPtr hwnd, uint min, uint max);
    [DllImport("user32.dll")] private static extern bool PeekMessage(out Msg msg, IntPtr hwnd, uint min, uint max, uint remove);
    [DllImport("user32.dll")] private static extern bool TranslateMessage(ref Msg msg);
    [DllImport("user32.dll")] private static extern IntPtr DispatchMessage(ref Msg msg);
    [DllImport("user32.dll")] private static extern void PostQuitMessage(int code);
    [DllImport("user32.dll")] private static extern bool PostMessage(IntPtr hwnd, uint msg, IntPtr wParam, IntPtr lParam);
    [DllImport("user32.dll")] private static extern bool SetWindowPos(IntPtr hwnd, IntPtr after, int x, int y, int w, int h, uint flags);
    [DllImport("user32.dll")] private static extern bool GetWindowRect(IntPtr hwnd, out Rect rect);
    [DllImport("user32.dll")] private static extern bool ShowWindow(IntPtr hwnd, int cmd);
    [DllImport("user32.dll")] private static extern bool GetCursorPos(out Point point);
    [DllImport("user32.dll")] private static extern IntPtr LoadCursor(IntPtr instance, IntPtr name);
    [DllImport("user32.dll", SetLastError = true)] private static extern void keybd_event(byte bVk, byte bScan, uint dwFlags, UIntPtr dwExtraInfo);
    [DllImport("user32.dll")] private static extern short GetAsyncKeyState(int vk);
    [DllImport("user32.dll")] private static extern int GetSystemMetrics(int index);
    [DllImport("user32.dll")] private static extern uint GetDpiForWindow(IntPtr hwnd);
    [DllImport("user32.dll")] private static extern bool SetProcessDpiAwarenessContext(IntPtr context);
    [DllImport("user32.dll")] private static extern bool SetProcessDPIAware();
    [DllImport("user32.dll")] private static extern int SetWindowRgn(IntPtr hwnd, IntPtr hRgn, bool redraw);
    [DllImport("kernel32.dll", CharSet = CharSet.Unicode)] private static extern IntPtr GetModuleHandle(string? name);
    [DllImport("gdi32.dll")] private static extern IntPtr CreateRoundRectRgn(int left, int top, int right, int bottom, int width, int height);
}
