using System.Diagnostics;
using System.Globalization;
using System.Net.Http;
using System.Net.WebSockets;
using System.Runtime.InteropServices;
using System.Text;
using System.Text.Json;

namespace ConexyAI.Desktop;

// ISLAND_WINDOW: окно-компаньон демона. Ровно как раньше круглый пузырёк (FLOAT_BUBBLE), только
// вместо круга — динамический островок:
//
//   • ЖИВЁТ, ПОКА ЖИВ ДЕМОН. Демон сам запускает для островка отдельное окно Chromium в режиме
//     приложения (`--app=/island`, собственный профиль) — не визуальный десктоп. Закрыли окно/упал
//     браузер — клиент поднимает его заново (как пузырёк возвращался через минуту-таймер).
//   • ПОВЕРХ ВСЕХ ПРИЛОЖЕНИЙ И ПО ЦЕНТРУ СВЕРХУ. Окно ставится TOPMOST, без рамки и без задачи
//     в панели задач, на всю ширину экрана; островок внутри страницы сам висит по центру сверху.
//   • ПРОЗРАЧНО ВОКРУГ И КЛИКИ МИМО. Окно обрезается по РЕАЛЬНОЙ форме островка (прямоугольник +
//     радиус, который присылает сама страница). Всё, что вне формы, не рисуется и не принимает
//     мышь — пользователь видит и трогает приложения под окном.
//   • СТИЛЬ НЕ МЕНЯЕТСЯ. Страница /island рисует только существующий ConexyIsland; никакого
//     редизайна, никакой новой вёрстки. Связь страница → клиент идёт через remote-debugging порт
//     Chromium (`console.log('@@island ...')`): форма островка, перетаскивание за пилюлю,
//     выключение и «Закрыть Conexy».
//
// Почему Chromium, а не WebView2: WebView2 на этом ПК не поднимает контроллер (0x800700AA), а
// Chromium-окно с remote-debugging работает всегда и не тянет в поставку лишних нативных библиотек.
internal static class IslandWindow
{
    /// <summary>Заголовок документа страницы /island — по нему клиент находит окно нашего профиля.</summary>
    public const string WindowTitle = "ConexyAI Island";

    /// <summary>Маршрут веб-приложения, который открывается в окне-компаньоне.</summary>
    public const string Route = "/island";

    private const string MutexName = @"Local\ConexyAI-Island";
    private const string ProfileFolderName = "island-window";

    private const int GwlStyle = -16;
    private const int GwlExStyle = -20;
    private const long WsCaption = 0x00C00000L;
    private const long WsThickFrame = 0x00040000L;
    private const long WsSysMenu = 0x00080000L;
    private const long WsMinimizeBox = 0x00020000L;
    private const long WsMaximizeBox = 0x00010000L;
    private const long WsExToolWindow = 0x00000080L;
    private const int WmClose = 0x0010;
    private const int WmNcLButtonDown = 0x00A1;
    private const int HtCaption = 2;
    private const uint SwpNoActivate = 0x0010;
    private const uint SwpNoMove = 0x0002;
    private const uint SwpNoSize = 0x0001;
    private const uint SwpFrameChanged = 0x0020;
    private const uint SwpShowWindow = 0x0040;
    private const int SwShowNoActivate = 4;
    private const int RgnOr = 2;
    private const int RgnWinding = 2;
    private const int VkLeftButton = 0x01;
    private const int VkRightButton = 0x02;
    private const int WmApp = 0x8000;
    private static readonly IntPtr HwndTopmost = new(-1);

    // DWM_FRAME_OFF: Windows/DWM рисует для окна рамку, тень и Mica-подложку по ПРЯМОУГОЛЬНИКУ окна,
    // а не по региону. Окно островка на весь экран (чтобы страница жила в своём вьюпорте), поэтому
    // такая подложка накрывала всю верхнюю часть экрана тёмно-красным прямоугольником — пользователь
    // видел «красную хуйню» вместо приложения под островком. Отключаем non-client рендеринг DWM и
    // Mica: остаётся ровно то, что нарисовала страница и вырезал регион.
    private const int DwmwaNcRenderingPolicy = 2;
    private const int DwmwaWindowCornerPreference = 33;
    private const int DwmwaSystemBackdropType = 38;
    private const int DwmncrpDisabled = 2;
    private const int DwmwcpDoNotRound = 1;
    private const int DwmsbtNone = 1;

    private static readonly object Sync = new();
    private static readonly object LogSync = new();
    private static readonly object MapSync = new();
    private static Mutex? _mutex;
    private static CancellationTokenSource? _cts;
    private static Task? _task;
    private static Process? _browser;
    private static IntPtr _hwnd;
    private static Action? _quit;
    private static WindowMapping? _mapping;

    // ISLAND_MIRROR: кадр геометрии страницы и состояние покадрового зеркала.
    private readonly record struct IslandGeometry(double Dpr, int Iw, int Ih, double BoxX, double BoxY, double BoxW, double BoxH);
    private static IslandGeometry? _geom;
    private static readonly object GeomSync = new();
    private static volatile bool _dragging;
    private static volatile bool _mirrorShown;
    private static volatile bool _fallbackRegion;
    private static DateTime _mirrorStart;
    private static IntPtr _dibPixels;
    private const int WsExLayered = 0x00080000;
    private const uint UlwAlpha = 0x00000002;

    // CURSOR_FEED: пока окно островка обрезано по пилюле, ОС присылает мышь только когда курсор
    // физически над островком. Раньше (в полноэкранном окне визуального десктопа) страница получала
    // pointermove по всему окну — поэтому облачко следило глазами и пилюля «текла» за курсором.
    // Теперь демон сам раз в 40 мс пересылает реальную позицию курсора в страницу через CDP
    // Input.dispatchMouseEvent, и динамика снова работает: глаза, наклон капли, реакция на курсор рядом.
    private readonly record struct WindowMapping(int WindowLeft, int WindowTop, int OffsetX, int OffsetY,
        double Dpr, int PageWidth, int PageHeight);

    /// <summary>Журнал окна-компаньона рядом с настройками клиента.</summary>
    public static string LogPath => Path.Combine(ProjectStore.ConfigDir, "island-window.log");

    /// <summary>Профиль окна: вход, тема и настройки самого островка сохраняются между запусками.</summary>
    public static string ProfileDir => Path.Combine(ProjectStore.ConfigDir, ProfileFolderName);

    /// <summary>Окно есть только на Windows: на других ОС островок не нужен — там нет и пузырька.</summary>
    public static bool IsSupported => OperatingSystem.IsWindows() && VisualDesktop.FindBrowser() is not null;

    /// <summary>Окно-компаньон сейчас работает (поток демона владеет им).</summary>
    public static bool IsRunning
    {
        get
        {
            lock (Sync)
                return _task is { IsCompleted: false };
        }
    }

    /// <summary>Человеческое состояние для команды `/island status`.</summary>
    public static string Describe()
    {
        var enabled = ClientConfig.LoadIslandEnabled();
        var browser = OperatingSystem.IsWindows() ? VisualDesktop.FindBrowser() : null;
        var lines = new List<string>
        {
            enabled
                ? "Островок: включён (запускается вместе с демоном и висит поверх всех приложений по центру сверху)."
                : "Островок: выключен. Включить: /island on.",
            IsRunning
                ? "Окно островка: открыто."
                : "Окно островка: закрыто — /island on откроет его сейчас, демон откроет при следующем запуске.",
            browser is null
                ? "Microsoft Edge / Google Chrome не найдены — окно островка недоступно, нужен Edge."
                : "Браузер окна: " + browser,
            "Профиль окна (вход и настройки островка): " + ProfileDir,
            "Журнал: " + LogPath,
            "Чаты островка сохраняются в общем списке сессий, как и раньше.",
        };
        return string.Join("\n  ", lines);
    }

    /// <summary>
    /// Поднимает окно-компаньон (если островок не выключен). Безопасно вызывать несколько раз: окно
    /// живёт в фоне и само перезапускается, если его закрыли. Повторный вызов ничего не дублирует.
    /// </summary>
    /// <param name="quit">Что сделать по команде «Закрыть Conexy» из настроек островка.</param>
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
                try
                {
                    owned = _mutex.WaitOne(0);
                }
                catch (AbandonedMutexException)
                {
                    // Прошлый демон завершился, не отпустив мьютекс: окно его профиля уже мертво,
                    // новый демон имеет право занять место.
                    owned = true;
                }

                if (!owned)
                {
                    _mutex.Dispose();
                    _mutex = null;
                    Log("окно уже обслуживает другой процесс клиента");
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
            Log("островок: цикл окна запущен");
        }
    }

    /// <summary>Закрывает окно и браузерный процесс; следующий Start поднимет всё заново.</summary>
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

        try { cts?.Cancel(); }
        catch (ObjectDisposedException) { }

        KillBrowser();
        // ADOPT: если окно принадлежит уже запущенному браузеру (мы к нему только подключились),
        // KillBrowser его не закроет — закрываем окно и, если процесс не ушёл, гасим его дерево.
        var hwnd = _hwnd;
        if (hwnd != IntPtr.Zero && IsWindow(hwnd))
        {
            GetWindowThreadProcessId(hwnd, out var pid);
            PostMessage(hwnd, WmClose, IntPtr.Zero, IntPtr.Zero);
            for (var attempt = 0; attempt < 20 && IsWindow(hwnd); attempt++)
                Thread.Sleep(100);
            if (IsWindow(hwnd) && pid != 0)
                KillProcessTree((int)pid);
        }

        ClearWindow();
        try { cts?.Dispose(); } catch (ObjectDisposedException) { }
        ReleaseMutex();
        if (task is { IsCompleted: false })
            Log("окно остановлено");
    }

    private static async Task RunAsync(ServerClient? server, CancellationToken ct)
    {
        Log("островок: старт цикла");
        // ISLAND_NO_STORM: неудачный запуск (браузер не дал окно/страницу) не должен превращаться в
        // шторм из окон и вкладок /island: повторяем всё реже (3 → 10 → 30 → 60 с), а после
        // успешного окна снова возвращаемся к 3 с — так закрытое пользователем окно вернётся быстро.
        var retryDelay = TimeSpan.FromSeconds(3);
        try
        {
            while (!ct.IsCancellationRequested)
            {
                var connected = false;
                try
                {
                    connected = await RunOnceAsync(server, ct);
                }
                catch (OperationCanceledException) when (ct.IsCancellationRequested)
                {
                    break;
                }
                catch (Exception ex)
                {
                    Log("окно: " + ex.GetType().Name + ": " + ex.Message);
                }

                if (ct.IsCancellationRequested)
                    break;
                if (!ClientConfig.LoadIslandEnabled())
                    break;

                retryDelay = connected
                    ? TimeSpan.FromSeconds(3)
                    : TimeSpan.FromSeconds(Math.Min(60, retryDelay.TotalSeconds * 2));
                try
                {
                    await Task.Delay(retryDelay, ct);
                }
                catch (OperationCanceledException)
                {
                    break;
                }
            }
        }
        finally
        {
            KillBrowser();
            ClearWindow();
            ReleaseMutex();
        }
    }

    /// <summary>
    /// Один цикл: либо подключаемся к уже открытому окну островка (после перезапуска демона или
    /// предыдущей неудачной попытки), либо запускаем браузер ровно один раз. Возвращает true,
    /// если окно реально жило и страница была подключена (тогда следующая попытка — быстрая).
    /// </summary>
    private static async Task<bool> RunOnceAsync(ServerClient? server, CancellationToken ct)
    {
        // ADOPT: Chromium с нашим профилем уже запущен (например, демон перезапустили, а окно
        // осталось). Подключаемся к нему, а не плодим новые окна/вкладки /island.
        if (await TryAdoptAsync(ct))
            return true;

        var browser = VisualDesktop.FindBrowser();
        if (browser is null)
        {
            Log("Microsoft Edge / Google Chrome не найдены — окно островка не открыть");
            return false;
        }

        // ORPHAN: окно, оставшееся от прошлого запуска демона, закрываем — новый демон поднимет своё.
        CloseOrphanWindow();
        // Не удаляем DevToolsActivePort у живого экземпляра: по нему и происходит ADOPT. Удаляем
        // только явно протухший файл (порт не отвечает) — иначе новый запуск уходил «в руку»
        // старому браузеру, а мы теряли порт и бесконечно перезапускались.
        DropStaleDevToolsPort();

        var profile = ProfileDir;
        Directory.CreateDirectory(profile);

        var handoff = server is null ? null : await server.CreateVisualHandoffAsync(ct);
        var url = BuildUrl(server?.BaseUrl, handoff);
        var screenWidth = GetSystemMetrics(0);
        var screenHeight = GetSystemMetrics(1);
        var windowHeight = Math.Min(screenHeight, 900);
        var previousForeground = GetForegroundWindow();

        var start = new ProcessStartInfo
        {
            FileName = browser,
            UseShellExecute = false,
            CreateNoWindow = true,
            // Не наследуем консольные потоки клиента (см. VisualDesktop.Launch): забираем их сами,
            // чтобы браузер не держал stdout демона открытым.
            RedirectStandardOutput = true,
            RedirectStandardError = true,
            RedirectStandardInput = true,
        };
        start.ArgumentList.Add("--app=" + url);
        start.ArgumentList.Add("--user-data-dir=" + profile);
        start.ArgumentList.Add("--window-size=" + screenWidth.ToString(CultureInfo.InvariantCulture) + "," +
                               windowHeight.ToString(CultureInfo.InvariantCulture));
        start.ArgumentList.Add("--window-position=0,0");
        start.ArgumentList.Add("--no-first-run");
        start.ArgumentList.Add("--no-default-browser-check");
        start.ArgumentList.Add("--disable-sync");
        // Раннеры первого запуска рисуют свои окна поверх островка — в окне-компаньоне они не нужны.
        start.ArgumentList.Add("--disable-features=msEdgeFirstRunExperience,msEdgeSyncPromo,msEdgeSidebarV2");
        start.ArgumentList.Add("--disable-session-crashed-bubble");
        // CDP: через этот порт клиент слушает форму островка и команды страницы. Порт случайный,
        // слушает только 127.0.0.1, профиль — собственный, поэтому окно пользовательского Edge не задето.
        start.ArgumentList.Add("--remote-debugging-port=0");

        Process process;
        try
        {
            var launched = Process.Start(start);
            if (launched is null)
            {
                Log("браузер не запустился");
                return false;
            }
            process = launched;
            lock (Sync)
                _browser = launched;
            DrainAsync(process.StandardOutput);
            DrainAsync(process.StandardError);
            Log("окно запущено pid=" + process.Id + " (" + url + ")");
        }
        catch (Exception ex) when (ex is IOException or System.ComponentModel.Win32Exception or InvalidOperationException)
        {
            Log("не удалось запустить браузер: " + ex.GetType().Name);
            return false;
        }

        try
        {
            // Chromium мог передать запуск уже работающему экземпляру нашего профиля — тогда наш
            // процесс сразу завершается, а окно принадлежит другому pid. Не плодим второй запуск:
            // даём окну появиться и подключаемся к нему.
            if (process.HasExited)
            {
                await Task.Delay(TimeSpan.FromSeconds(2), ct);
                if (await TryAdoptAsync(ct))
                    return true;
                Log("браузер передал запуск другому экземпляру, окно островка не найдено");
                return false;
            }

            var port = await WaitForDevToolsPortAsync(process, ct);
            if (port <= 0)
            {
                Log(process.HasExited ? "браузер завершился, не подняв devtools-порт" : "страница не подняла devtools-порт");
                return false;
            }

            var wsUrl = await FindPageAsync(port, process, ct);
            if (wsUrl is null)
            {
                Log("не нашёл страницу островка");
                return false;
            }

            var hwnd = await WaitForWindowAsync(process.Id, ct);
            if (hwnd == IntPtr.Zero)
            {
                Log("окно браузера не появилось");
                return false;
            }

            return await ControlWindowAsync(hwnd, wsUrl, screenWidth, windowHeight, previousForeground, ct);
        }
        catch (OperationCanceledException) when (ct.IsCancellationRequested)
        {
            // Демон выключают — штатный выход.
            return false;
        }
        finally
        {
            KillBrowser();
            ClearWindow();
        }
    }

    /// <summary>
    /// ADOPT: если Chromium с нашим профилем уже открыт, подключаемся к его странице по
    /// DevTools-порту и берём окно под управление. Так перезапуск демона/неудачная попытка не
    /// открывают новое окно (и не сыплют вкладками /island).
    /// </summary>
    private static async Task<bool> TryAdoptAsync(CancellationToken ct)
    {
        var portFile = Path.Combine(ProfileDir, "DevToolsActivePort");
        if (!File.Exists(portFile))
            return false;

        var port = await ReadDevToolsPortAsync(portFile, ct);
        if (port <= 0)
        {
            DropStaleDevToolsPort();
            return false;
        }

        // Порт из файла мог остаться от убитого браузера: если его никто не слушает — сразу мимо,
        // иначе HttpClient с системным прокси может висеть на 127.0.0.1 (см. CreateLocalHttpClient).
        if (!IsPortAlive(port))
        {
            DropStaleDevToolsPort();
            return false;
        }

        var wsUrl = await FindPageAsync(port, process: null, ct, attempts: 5);
        if (wsUrl is null)
        {
            Log("живой devtools-порт есть, но страница островка не найдена — считаю порт протухшим");
            DropStaleDevToolsPort();
            return false;
        }

        var hwnd = FindWindowByTitle(WindowTitle);
        if (hwnd == IntPtr.Zero)
        {
            await Task.Delay(TimeSpan.FromSeconds(1), ct);
            hwnd = FindWindowByTitle(WindowTitle);
        }
        if (hwnd == IntPtr.Zero)
        {
            Log("devtools-порт живой, но окно островка не найдено");
            return false;
        }

        Log("подключаюсь к уже открытому окну островка hwnd=" + hwnd);
        return await ControlWindowAsync(hwnd, wsUrl, GetSystemMetrics(0), Math.Min(GetSystemMetrics(1), 900),
            GetForegroundWindow(), ct, alreadyLaunched: true);
    }

    /// <summary>
    /// Поднимает окно и читает команды страницы. true — страница была подключена и жесты работали
    /// (окно закрыли/выключили штатно), false — CDP не поднялся.
    /// </summary>
    private static async Task<bool> ControlWindowAsync(IntPtr hwnd, string wsUrl, int screenWidth, int windowHeight,
        IntPtr previousForeground, CancellationToken ct, bool alreadyLaunched = false)
    {
        _hwnd = hwnd;
        _mirrorShown = alreadyLaunched && IsWindowVisible(hwnd);
        _fallbackRegion = false;
        _mirrorStart = DateTime.UtcNow;
        ConfigureWindow(hwnd, screenWidth, windowHeight);
        if (!alreadyLaunched)
            RestoreForeground(previousForeground);
        Log("окно готово hwnd=" + hwnd);

        using var runCts = CancellationTokenSource.CreateLinkedTokenSource(ct);
        var runToken = runCts.Token;

        await using var cdp = await CdpClient.ConnectAsync(wsUrl, runToken);
        if (cdp is null)
        {
            Log("не удалось подключиться к странице островка");
            return false;
        }

        await cdp.SendAsync("{\"id\":1,\"method\":\"Runtime.enable\"}", runToken);
        Log("страница островка подключена");

        using var watchCts = CancellationTokenSource.CreateLinkedTokenSource(runToken);
        var watcher = WatchWindowAsync(watchCts.Token);
        // CURSOR_FEED: возвращаем динамику островка — пересылаем странице реальную позицию курсора.
        var cursorFeed = FeedCursorAsync(cdp, watchCts.Token);
        // ISLAND_MIRROR: покадровое зеркало страницы в layered-окно — попиксельная альфа,
        // идеально ровные антиалиасированные края вместо 1-битного региона.
        var mirror = MirrorAsync(cdp, watchCts.Token);
        var closed = cdp.StartPump(message => HandleMessage(message, runCts));
        try
        {
            await closed.WaitAsync(runToken);
            Log("страница островка закрылась");
        }
        catch (OperationCanceledException) when (runToken.IsCancellationRequested)
        {
            // штатный выход
        }
        finally
        {
            watchCts.Cancel();
            try { await cursorFeed; }
            catch (OperationCanceledException) { }
            try { await mirror; }
            catch (OperationCanceledException) { }
            try { await watcher; }
            catch (OperationCanceledException) { }
        }

        return true;
    }

    /// <summary>
    /// CURSOR_FEED: окно обрезано по пилюле, поэтому ОС не шлёт странице движения мыши вне островка.
    /// Каждые 40 мс читаем реальную позицию курсора и отправляем её в страницу через CDP
    /// Input.dispatchMouseEvent (координаты — CSS-пиксели вьюпорта). Так облачко снова следит
    /// глазами за курсором, капля реагирует на приближение, и остров «течёт» как раньше.
    /// </summary>
    private static async Task FeedCursorAsync(CdpClient cdp, CancellationToken ct)
    {
        var lastX = int.MinValue;
        var lastY = int.MinValue;
        var id = 200000;
        try
        {
            while (!ct.IsCancellationRequested)
            {
                // ISLAND_SMOOTH: 100 Гц вместо 25 Гц — жидкая кромка тянется за курсором плавно,
                // а не ступеньками раз в 40 мс. Страница дополнительно сглаживает тягу пружиной.
                await Task.Delay(10, ct);
                if (!GetCursorPos(out var cursor))
                    continue;

                // CURSOR_FEED_DRAG: пока пользователь держит кнопку мыши (тащит ползунок/файл/
                // перетаскивает окно), синтетические pointermove извне мешают Chromium вести drag:
                // ползунок размера «прыгал» и островок мерцал. На время drag кормилку выключаем.
                if ((GetAsyncKeyState(VkLeftButton) & 0x8000) != 0 || (GetAsyncKeyState(VkRightButton) & 0x8000) != 0)
                {
                    lastX = cursor.X;
                    lastY = cursor.Y;
                    continue;
                }

                if (Math.Abs(cursor.X - lastX) < 1 && Math.Abs(cursor.Y - lastY) < 1)
                    continue;
                lastX = cursor.X;
                lastY = cursor.Y;

                WindowMapping mapping;
                lock (MapSync)
                {
                    if (_mapping is not { } current)
                        continue;
                    mapping = current;
                }

                var x = (cursor.X - mapping.WindowLeft - mapping.OffsetX) / mapping.Dpr;
                var y = (cursor.Y - mapping.WindowTop - mapping.OffsetY) / mapping.Dpr;
                // Далеко от окна не шлём: за пределами вьюпорта курсору всё равно незачем следить.
                if (x < -400 || y < -400
                    || (mapping.PageWidth > 0 && x > mapping.PageWidth + 400)
                    || (mapping.PageHeight > 0 && y > mapping.PageHeight + 400))
                    continue;

                var json = string.Create(CultureInfo.InvariantCulture,
                    $"{{\"id\":{id++},\"method\":\"Input.dispatchMouseEvent\",\"params\":{{\"type\":\"mouseMoved\",\"x\":{x:0.##},\"y\":{y:0.##},\"button\":\"none\",\"buttons\":0}}}}");
                await cdp.SendAsync(json, ct);
            }
        }
        catch (OperationCanceledException)
        {
            // Штатный выход.
        }
        catch (Exception ex) when (ex is WebSocketException or InvalidOperationException or ObjectDisposedException)
        {
            // Страница закрылась — цикл управления всё равно завершится.
        }
    }

    /// <summary>Читает порт из DevToolsActivePort (Chromium пишет его, когда поднял devtools-сервер).</summary>
    private static async Task<int> ReadDevToolsPortAsync(string portFile, CancellationToken ct)
    {
        try
        {
            var lines = await File.ReadAllLinesAsync(portFile, ct);
            return lines.Length > 0
                   && int.TryParse(lines[0].Trim(), NumberStyles.Integer, CultureInfo.InvariantCulture, out var port)
                   && port > 0
                ? port
                : 0;
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or FormatException)
        {
            return 0;
        }
    }

    /// <summary>Удаляет DevToolsActivePort, только если записанный в нём порт уже никто не слушает.</summary>
    private static void DropStaleDevToolsPort()
    {
        var portFile = Path.Combine(ProfileDir, "DevToolsActivePort");
        if (!File.Exists(portFile))
            return;
        try
        {
            var lines = File.ReadAllLines(portFile);
            if (lines.Length > 0
                && int.TryParse(lines[0].Trim(), NumberStyles.Integer, CultureInfo.InvariantCulture, out var port)
                && port > 0
                && IsPortAlive(port))
                return; // экземпляр жив — файл нужен для ADOPT
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or FormatException)
        {
            // не смогли прочитать — считаем протухшим
        }

        try { File.Delete(portFile); }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException) { /* занят — не мешает */ }
    }

    private static bool IsPortAlive(int port)
    {
        try
        {
            using var client = new System.Net.Sockets.TcpClient();
            var task = client.ConnectAsync("127.0.0.1", port);
            return task.Wait(TimeSpan.FromMilliseconds(400)) && client.Connected;
        }
        catch (Exception ex) when (ex is System.Net.Sockets.SocketException or AggregateException or ObjectDisposedException)
        {
            return false;
        }
    }

    /// <summary>Разбирает сообщение от страницы: форма островка, перетаскивание, выключение, выход.</summary>
    private static void HandleMessage(string message, CancellationTokenSource runCts)
    {
        if (!message.Contains("@@island", StringComparison.Ordinal))
            return;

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
                    // Fallback: если зеркало не дало кадр за 4 с — режем окном по силуэту (как DeepSeek).
                    if (_fallbackRegion)
                        ApplyRegion(payload);
                    break;
                case "drag":
                    _dragging = true;
                    StartWindowDrag();
                    break;
                case "off":
                    Log("островок выключен из настроек");
                    ClientConfig.SaveIslandEnabled(false);
                    runCts.Cancel();
                    break;
                case "quit":
                    Log("«Закрыть Conexy» из настроек островка");
                    ClientConfig.SaveIslandEnabled(false);
                    try { _quit?.Invoke(); }
                    catch (ObjectDisposedException) { }
                    runCts.Cancel();
                    break;
            }
        }
        catch (JsonException)
        {
            // Не наше сообщение или страница ушла в момент разбора — не мешает работе окна.
        }
    }

    /// <summary>
    /// ISLAND_MIRROR: запоминает кадр геометрии страницы. Окно больше НЕ режется регионом
    /// (1-битная маска давала пиксельные края): layered-окно показывает покадровое зеркало
    /// страницы с попиксельной альфой, а размер/позиция окна берутся из bounding box силуэта.
    /// </summary>
    private static void ApplyGeometry(JsonElement payload)
    {
        if (_hwnd == IntPtr.Zero)
            return;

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

            lock (GeomSync)
                _geom = new IslandGeometry(dpr, iw, ih, bx, by, bw, bh);

            // CURSOR_FEED: viewport layered-окна совпадает с клиентской областью без отступов.
            if (GetWindowRect(_hwnd, out var windowRect))
            {
                lock (MapSync)
                    _mapping = new WindowMapping(windowRect.Left, windowRect.Top, 0, 0, dpr, iw, ih);
            }
        }
        catch (Exception ex) when (ex is InvalidOperationException or KeyNotFoundException)
        {
            // Битый кадр формы — просто пропускаем.
        }
    }

    /// <summary>
    /// Fallback DeepSeek: обрезка окна по силуэту-многоугольнику, если покадровое зеркало не пошло.
    /// Геометрия та же, что рисует SVG на странице, поэтому расхождений («ушей») нет.
    /// </summary>
    private static void ApplyRegion(JsonElement payload)
    {
        if (_hwnd == IntPtr.Zero || _mirrorShown)
            return;
        try
        {
            var dpr = payload.TryGetProperty("dpr", out var d) ? d.GetDouble() : 1;
            if (dpr <= 0)
                dpr = 1;
            var (originX, originY, clientWidth, clientHeight) = ClientMetrics();
            var pageWidth = (int)Math.Round(GetDouble(payload, "iw") * dpr);
            var pageHeight = (int)Math.Round(GetDouble(payload, "ih") * dpr);
            var chromeLeft = pageWidth > 0 ? Math.Max(0, (clientWidth - pageWidth) / 2) : 0;
            var chromeTop = pageHeight > 0 ? Math.Max(0, clientHeight - pageHeight) : 0;
            var offsetX = originX + chromeLeft;
            var offsetY = originY + chromeTop;

            var region = IntPtr.Zero;
            if (payload.TryGetProperty("outline", out var outline)
                && outline.ValueKind == JsonValueKind.Array
                && outline.GetArrayLength() >= 24
                && outline.GetArrayLength() <= 8192
                && outline.GetArrayLength() % 2 == 0)
            {
                var count = outline.GetArrayLength() / 2;
                var points = new Point[count];
                var index = 0;
                var valid = true;
                foreach (var value in outline.EnumerateArray())
                {
                    if (value.ValueKind != JsonValueKind.Number || !value.TryGetDouble(out var number))
                    {
                        valid = false;
                        break;
                    }
                    var target = index / 2;
                    if (index % 2 == 0)
                        points[target].X = offsetX + (int)Math.Round(number * dpr);
                    else
                        points[target].Y = offsetY + (int)Math.Round(number * dpr);
                    index++;
                }
                if (valid)
                    region = CreatePolygonRgn(points, count, 2 /* WINDING */);
            }

            if (region == IntPtr.Zero)
            {
                var x = offsetX + (int)Math.Round(GetDouble(payload, "x") * dpr);
                var y = offsetY + (int)Math.Round(GetDouble(payload, "y") * dpr);
                var w = (int)Math.Round(GetDouble(payload, "w") * dpr);
                var h = (int)Math.Round(GetDouble(payload, "h") * dpr);
                var radius = (int)Math.Round(GetDouble(payload, "r") * dpr);
                if (w <= 0 || h <= 0)
                    return;
                region = CreateRoundRectRgn(x, y, x + w + 1, y + h + 1, Math.Max(1, radius * 2), Math.Max(1, radius * 2));
            }
            if (region == IntPtr.Zero)
                return;

            if (payload.TryGetProperty("drop", out var drop) && drop.ValueKind == JsonValueKind.Object)
            {
                var dx = offsetX + (int)Math.Round(GetDouble(drop, "x") * dpr);
                var dy = offsetY + (int)Math.Round(GetDouble(drop, "y") * dpr);
                var dw = (int)Math.Round(GetDouble(drop, "w") * dpr);
                var dh = (int)Math.Round(GetDouble(drop, "h") * dpr);
                var dr = (int)Math.Round(GetDouble(drop, "r") * dpr);
                if (dw > 0 && dh > 0)
                {
                    var dropRegion = CreateRoundRectRgn(dx, dy, dx + dw + 1, dy + dh + 1, Math.Max(1, dr * 2), Math.Max(1, dr * 2));
                    if (dropRegion != IntPtr.Zero)
                    {
                        CombineRgn(region, region, dropRegion, 2 /* OR */);
                        DeleteObject(dropRegion);
                    }
                }
            }

            SetWindowRgn(_hwnd, region, false);
            ShowWindow(_hwnd, SwShowNoActivate);
        }
        catch (Exception ex) when (ex is InvalidOperationException or KeyNotFoundException)
        {
            // битый кадр — пропускаем
        }
    }

    private static (int X, int Y, int Width, int Height) ClientMetrics()
    {
        if (!GetWindowRect(_hwnd, out var windowRect) || !GetClientRect(_hwnd, out var clientRect))
            return (0, 0, 0, 0);
        var origin = new Point { X = 0, Y = 0 };
        if (!ClientToScreen(_hwnd, ref origin))
            return (0, 0, clientRect.Right, clientRect.Bottom);
        return (origin.X - windowRect.Left, origin.Y - windowRect.Top, clientRect.Right, clientRect.Bottom);
    }

    /// <summary>
    /// ISLAND_MIRROR: покадровый захват страницы (CDP Page.captureScreenshot) и вывод в layered-окно
    /// через UpdateLayeredWindow с попиксельной альфой. Края силуэта антиалиасированы самой страницей,
    /// поэтому волна, тяга к курсору и капля выглядят ровно так же, как в браузере и в exuupery/island.
    /// Прозрачные пиксели окна пропускают клики мимо — рабочий стол под островком живой.
    /// </summary>
    [System.Runtime.Versioning.SupportedOSPlatform("windows")]
    private static async Task MirrorAsync(CdpClient cdp, CancellationToken ct)
    {
        var id = 300000;
        var screenDc = GetDC(IntPtr.Zero);
        var memDc = CreateCompatibleDC(screenDc);
        IntPtr dib = IntPtr.Zero;
        var dibW = 0;
        var dibH = 0;
        try
        {
            while (!ct.IsCancellationRequested)
            {
                // ISLAND_WINDOW_FIX: зеркало не пошло за 4 с — отдаём окно регион-режиму DeepSeek,
                // чтобы островок гарантированно был виден, а не прятался навсегда.
                if (!_mirrorShown && DateTime.UtcNow - _mirrorStart > TimeSpan.FromSeconds(4))
                {
                    _fallbackRegion = true;
                    Log("зеркало не дало кадр — fallback на регион силуэта");
                    return;
                }
                IslandGeometry g;
                lock (GeomSync)
                {
                    if (_geom is not { } current)
                    {
                        Monitor.Wait(GeomSync, 50);
                        continue;
                    }
                    g = current;
                }

                var hwnd = _hwnd;
                if (hwnd == IntPtr.Zero || !IsWindow(hwnd))
                    return;

                // Перетаскивание: окно двигает Windows — позицию не перебиваем, пока кнопка держится.
                if (_dragging && (GetAsyncKeyState(VkLeftButton) & 0x8000) == 0)
                    _dragging = false;

                var w = (int)Math.Round(g.BoxW * g.Dpr);
                var h = (int)Math.Round(g.BoxH * g.Dpr);
                var x = (GetSystemMetrics(0) - w) / 2;
                var y = (int)Math.Round(10 - g.BoxY * g.Dpr);
                if (!_dragging && GetWindowRect(hwnd, out var cur)
                    && (cur.Left != x || cur.Top != y || cur.Right - cur.Left != w || cur.Bottom - cur.Top != h))
                {
                    SetWindowPos(hwnd, HwndTopmost, x, y, w, h, SwpNoActivate);
                    lock (MapSync)
                        _mapping = new WindowMapping(x, y, 0, 0, g.Dpr, g.Iw, g.Ih);
                }

                if (w <= 0 || h <= 0 || w > 4096 || h > 4096)
                {
                    await Task.Delay(30, ct);
                    continue;
                }

                var json = string.Create(CultureInfo.InvariantCulture,
                    $"{{\"id\":{id++},\"method\":\"Page.captureScreenshot\",\"params\":{{\"format\":\"png\",\"fromSurface\":true,\"clip\":{{\"x\":0,\"y\":0,\"width\":{g.Iw},\"height\":{g.Ih},\"scale\":{g.Dpr:0.##}}}}}}}");
                string? response;
                try
                {
                    response = await cdp.CallAsync(json, id - 1, ct);
                }
                catch (OperationCanceledException)
                {
                    throw;
                }
                if (response is null)
                    return;

                byte[] png;
                try
                {
                    using var doc = JsonDocument.Parse(response);
                    var data = doc.RootElement.GetProperty("result").GetProperty("data").GetString();
                    if (data is null)
                    {
                        await Task.Delay(30, ct);
                        continue;
                    }
                    png = Convert.FromBase64String(data);
                }
                catch (Exception ex) when (ex is JsonException or KeyNotFoundException or FormatException)
                {
                    await Task.Delay(30, ct);
                    continue;
                }

                // PNG → 32bpp premultiplied BGRA для UpdateLayeredWindow.
                using var bitmap = new System.Drawing.Bitmap(new MemoryStream(png));
                var pw = bitmap.Width;
                var ph = bitmap.Height;
                if (pw <= 0 || ph <= 0)
                {
                    await Task.Delay(30, ct);
                    continue;
                }
                var rect = new System.Drawing.Rectangle(0, 0, pw, ph);
                var bits = bitmap.LockBits(rect, System.Drawing.Imaging.ImageLockMode.ReadOnly, System.Drawing.Imaging.PixelFormat.Format32bppArgb);
                try
                {
                    if (dib == IntPtr.Zero || dibW != pw || dibH != ph)
                    {
                        if (dib != IntPtr.Zero)
                        {
                            SelectObject(memDc, IntPtr.Zero);
                            DeleteObject(dib);
                        }
                        var info = new BitmapInfoHeader
                        {
                            biSize = (uint)Marshal.SizeOf<BitmapInfoHeader>(),
                            biWidth = pw,
                            biHeight = -ph, // top-down
                            biPlanes = 1,
                            biBitCount = 32,
                            biCompression = 0,
                        };
                        dib = CreateDIBSection(screenDc, ref info, 0, out var pixels, IntPtr.Zero, 0);
                        if (dib == IntPtr.Zero)
                            return;
                        SelectObject(memDc, dib);
                        dibW = pw;
                        dibH = ph;
                        _dibPixels = pixels;
                    }
                    var stride = pw * 4;
                    var src = new byte[stride * ph];
                    Marshal.Copy(bits.Scan0, src, 0, src.Length);
                    // GDI+ отдаёт straight alpha; layered-окну нужна premultiplied.
                    for (var i = 0; i < src.Length; i += 4)
                    {
                        var a = src[i + 3];
                        src[i] = (byte)(src[i] * a / 255);
                        src[i + 1] = (byte)(src[i + 1] * a / 255);
                        src[i + 2] = (byte)(src[i + 2] * a / 255);
                    }
                    Marshal.Copy(src, 0, _dibPixels, src.Length);
                }
                finally
                {
                    bitmap.UnlockBits(bits);
                }

                GetWindowRect(hwnd, out var dst);
                var dstPoint = new Point { X = dst.Left, Y = dst.Top };
                var size = new Size { cx = pw, cy = ph };
                var srcPoint = new Point { X = 0, Y = 0 };
                var blend = new BlendFunction { BlendOp = 0, BlendFlags = 0, SourceConstantAlpha = 255, AlphaFormat = 1 };
                UpdateLayeredWindow(hwnd, screenDc, ref dstPoint, ref size, memDc, ref srcPoint, 0, ref blend, UlwAlpha);
                if (!_mirrorShown)
                {
                    _mirrorShown = true;
                    ShowWindow(hwnd, SwShowNoActivate);
                    Log("зеркало островка: первый кадр, окно показано");
                }

                // Захват сам по себе задаёт темп (~кадр страницы); маленькая пауза против спина.
                await Task.Delay(1, ct);
            }
        }
        catch (OperationCanceledException)
        {
            // штатный выход
        }
        catch (Exception ex) when (ex is WebSocketException or InvalidOperationException or ObjectDisposedException or System.ComponentModel.Win32Exception)
        {
            Log("зеркало островка: " + ex.GetType().Name);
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

    private static double GetDouble(JsonElement element, string name) =>
        element.TryGetProperty(name, out var value) && value.TryGetDouble(out var number) ? number : 0;



    /// <summary>Перетаскивание за свёрнутую пилюлю: двигать окно начинает сама Windows.</summary>
    private static void StartWindowDrag()
    {
        var hwnd = _hwnd;
        if (hwnd == IntPtr.Zero)
            return;
        ReleaseCapture();
        SendMessage(hwnd, WmNcLButtonDown, (IntPtr)HtCaption, IntPtr.Zero);
    }

    /// <summary>
    /// Убирает у окна рамку и кнопки, ставит его поверх всех приложений на всю ширину экрана и
    /// сначала полностью обрезает (пустой регион), пока страница не пришлёт форму островка.
    /// </summary>
    private static void ConfigureWindow(IntPtr hwnd, int width, int height)
    {
        var style = GetWindowLongPtr(hwnd, GwlStyle).ToInt64();
        style &= ~(WsCaption | WsThickFrame | WsSysMenu | WsMinimizeBox | WsMaximizeBox);
        SetWindowLongPtr(hwnd, GwlStyle, new IntPtr(style));
        // ISLAND_MIRROR: layered-окно с попиксельной альфой; регион больше не нужен.
        var exStyle = GetWindowLongPtr(hwnd, GwlExStyle).ToInt64() | WsExToolWindow | WsExLayered;
        SetWindowLongPtr(hwnd, GwlExStyle, new IntPtr(exStyle));
        DisableDwmFrame(hwnd);
        // ISLAND_WINDOW_FIX: окно СКРЫТО до первого готового кадра — никакого белого мелькания.
        SetWindowPos(hwnd, HwndTopmost, (width - 1) / 2, 0, 1, 1,
            SwpNoActivate | SwpFrameChanged);
        ShowWindow(hwnd, 0 /* SW_HIDE */);
    }

    /// <summary>
    /// DWM_FRAME_OFF: выключает у окна рамку/тень/Mica, которые DWM рисует по прямоугольнику окна.
    /// Без этого над островком висела тёмная подложка на весь экран (окно-то на весь экран, а регион
    /// DWM для подложки не учитывает). Ошибки игнорируем: на старых Windows этих атрибутов нет.
    /// </summary>
    private static void DisableDwmFrame(IntPtr hwnd)
    {
        if (!OperatingSystem.IsWindows())
            return;
        var disabled = DwmncrpDisabled;
        DwmSetWindowAttribute(hwnd, DwmwaNcRenderingPolicy, ref disabled, sizeof(int));
        var none = DwmsbtNone;
        DwmSetWindowAttribute(hwnd, DwmwaSystemBackdropType, ref none, sizeof(int));
        var noRound = DwmwcpDoNotRound;
        DwmSetWindowAttribute(hwnd, DwmwaWindowCornerPreference, ref noRound, sizeof(int));
    }

    /// <summary>
    /// Окно должно висеть поверх всех приложений и не пропадать: Win+D/«Свернуть все окна» прячет и
    /// topmost-окна, поэтому раз в полсекунды возвращаем его на место.
    /// </summary>
    private static async Task WatchWindowAsync(CancellationToken ct)
    {
        try
        {
            while (!ct.IsCancellationRequested)
            {
                await Task.Delay(500, ct);
                var hwnd = _hwnd;
                if (hwnd == IntPtr.Zero || !IsWindow(hwnd))
                    return;
                // Показываем только когда есть что показать: первый кадр зеркала или регион-fallback.
                if ((_mirrorShown || _fallbackRegion) && (!IsWindowVisible(hwnd) || IsIconic(hwnd)))
                    ShowWindow(hwnd, SwShowNoActivate);
                SetWindowPos(hwnd, HwndTopmost, 0, 0, 0, 0,
                    SwpNoMove | SwpNoSize | SwpNoActivate | SwpShowWindow);
                // Chromium/DWM могут вернуть окну рамку — подложка снова накрыла бы экран.
                DisableDwmFrame(hwnd);
            }
        }
        catch (OperationCanceledException)
        {
            // Штатный выход.
        }
    }

    /// <summary>Закрывает окно островка, оставшееся от прошлого демона (иначе их будет два).</summary>
    private static void CloseOrphanWindow()
    {
        // ISLAND_WINDOW_FIX: сирота мог не догрузить страницу и остаться с заголовком-URL —
        // именно он висел «белым окном». Ищем и по заголовку, и по адресу /island.
        var orphan = FindWindowByTitle(WindowTitle);
        if (orphan == IntPtr.Zero)
            orphan = FindWindowContaining("/island");
        if (orphan == IntPtr.Zero)
            return;
        GetWindowThreadProcessId(orphan, out var pid);
        Log("закрываю окно прошлого запуска pid=" + pid);
        PostMessage(orphan, WmClose, IntPtr.Zero, IntPtr.Zero);
        for (var attempt = 0; attempt < 20 && IsWindow(orphan); attempt++)
            Thread.Sleep(100);
        if (IsWindow(orphan) && pid != 0)
            KillProcessTree((int)pid);
    }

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
                    if (lines.Length > 0
                        && int.TryParse(lines[0].Trim(), NumberStyles.Integer, CultureInfo.InvariantCulture, out var port)
                        && port > 0)
                        return port;
                }
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or FormatException)
            {
                // Файл ещё пишется — повторим.
            }

            await Task.Delay(200, ct);
        }

        return 0;
    }

    /// <summary>
    /// CDP-запросы идут только на 127.0.0.1 и не должны использовать системный/корпоративный прокси:
    /// иначе HttpClient пытается отправить localhost через прокси и висит до таймаута.
    /// </summary>
    private static HttpClient CreateLocalHttpClient() =>
        new(new System.Net.Http.SocketsHttpHandler { UseProxy = false })
        {
            Timeout = TimeSpan.FromSeconds(3),
        };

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
                        foreach (var target in doc.RootElement.EnumerateArray())
                        {
                            if (!target.TryGetProperty("type", out var type) || type.GetString() != "page")
                                continue;
                            if (!target.TryGetProperty("webSocketDebuggerUrl", out var socket)
                                || socket.GetString() is not { Length: > 0 } socketUrl)
                                continue;
                            var targetUrl = target.TryGetProperty("url", out var url) ? url.GetString() ?? "" : "";
                            if (targetUrl.Contains(Route, StringComparison.OrdinalIgnoreCase))
                                return socketUrl;
                            fallback ??= socketUrl;
                        }

                        if (fallback is not null)
                            return fallback;
                    }
                }
            }
            catch (Exception ex) when (ex is HttpRequestException or TaskCanceledException)
            {
                // DevTools-сервер ещё не готов — повторим.
            }

            await Task.Delay(200, ct);
        }

        return null;
    }

    private static async Task<IntPtr> WaitForWindowAsync(int pid, CancellationToken ct)
    {
        // ISLAND_WINDOW_FIX: ждём окно С ЗАГОЛОВКОМ островка (его ставит страница). Раньше брали
        // «самое крупное видимое окно» сразу — им мог оказаться служебный окно первого запуска,
        // и рамку/регион применяли не к тому окну: настоящее оставалось белым с рамкой.
        for (var attempt = 0; attempt < 150; attempt++)
        {
            ct.ThrowIfCancellationRequested();
            var hwnd = FindTitledWindow(pid);
            if (hwnd != IntPtr.Zero)
                return hwnd;
            await Task.Delay(200, ct);
        }

        return FindWindowOfProcess(pid);
    }

    private static IntPtr FindTitledWindow(int pid)
    {
        var found = IntPtr.Zero;
        EnumWindows((hwnd, _) =>
        {
            if (!IsWindowVisible(hwnd))
                return true;
            GetWindowThreadProcessId(hwnd, out var windowPid);
            if (windowPid != (uint)pid)
                return true;
            if (WindowText(hwnd).StartsWith(WindowTitle, StringComparison.OrdinalIgnoreCase))
            {
                found = hwnd;
                return false;
            }
            return true;
        }, IntPtr.Zero);
        return found;
    }

    /// <summary>
    /// Видимое окно нашего браузерного процесса: сначала с заголовком островка (его выставляет сама
    /// страница), иначе — самое крупное окно процесса (Chromium создаёт окно раньше заголовка).
    /// </summary>
    private static IntPtr FindWindowOfProcess(int pid)
    {
        var titled = IntPtr.Zero;
        var largest = IntPtr.Zero;
        var largestArea = 0;
        EnumWindows((hwnd, _) =>
        {
            if (!IsWindowVisible(hwnd))
                return true;
            GetWindowThreadProcessId(hwnd, out var windowPid);
            if (windowPid != (uint)pid)
                return true;
            var title = WindowText(hwnd);
            if (title.StartsWith(WindowTitle, StringComparison.OrdinalIgnoreCase))
            {
                titled = hwnd;
                return true;
            }

            if (GetWindowRect(hwnd, out var rect))
            {
                var area = Math.Max(0, rect.Right - rect.Left) * Math.Max(0, rect.Bottom - rect.Top);
                if (area > largestArea)
                {
                    largestArea = area;
                    largest = hwnd;
                }
            }

            return true;
        }, IntPtr.Zero);
        return titled != IntPtr.Zero ? titled : largest;
    }

    private static IntPtr FindWindowContaining(string fragment)
    {
        var found = IntPtr.Zero;
        EnumWindows((hwnd, _) =>
        {
            if (!IsWindowVisible(hwnd))
                return true;
            if (WindowText(hwnd).Contains(fragment, StringComparison.OrdinalIgnoreCase))
            {
                found = hwnd;
                return false;
            }
            return true;
        }, IntPtr.Zero);
        return found;
    }

    private static IntPtr FindWindowByTitle(string title)
    {
        var found = IntPtr.Zero;
        EnumWindows((hwnd, _) =>
        {
            if (!IsWindowVisible(hwnd))
                return true;
            if (WindowText(hwnd).StartsWith(title, StringComparison.OrdinalIgnoreCase))
            {
                found = hwnd;
                return true;
            }

            return true;
        }, IntPtr.Zero);
        return found;
    }

    private static string WindowText(IntPtr hwnd)
    {
        var buffer = new StringBuilder(512);
        var length = GetWindowText(hwnd, buffer, buffer.Capacity);
        return length <= 0 ? string.Empty : buffer.ToString();
    }

    /// <summary>Возвращает фокус окну, которое пользователь держал до запуска островка.</summary>
    private static void RestoreForeground(IntPtr previous)
    {
        if (previous == IntPtr.Zero || GetForegroundWindow() != _hwnd)
            return;
        // Windows не даёт фоновому процессу забрать фокус — нажатие Alt снимает этот запрет.
        keybd_event(0x12, 0, 0, UIntPtr.Zero);
        keybd_event(0x12, 0, 0x0002, UIntPtr.Zero);
        SetForegroundWindow(previous);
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
        catch (Exception ex) when (ex is InvalidOperationException or System.ComponentModel.Win32Exception)
        {
            // Процесс уже завершился — нормальный исход.
        }
        finally
        {
            browser.Dispose();
        }
    }

    private static void ClearWindow()
    {
        _hwnd = IntPtr.Zero;
        lock (GeomSync)
            _geom = null;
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
        try { mutex.ReleaseMutex(); }
        catch (ApplicationException) { /* мьютекс уже не наш */ }
        finally { mutex.Dispose(); }
    }

    private static void DrainAsync(StreamReader reader)
    {
        _ = Task.Run(async () =>
        {
            try
            {
                while (await reader.ReadLineAsync() is { } line)
                {
                    // Вывод Chromium в журнал клиента не нужен: он шумный и не наш.
                    _ = line;
                }
            }
            catch (Exception ex) when (ex is IOException or ObjectDisposedException or OperationCanceledException)
            {
                // Поток закрылся вместе с браузером.
            }
        });
    }

    private static void KillProcessTree(int pid)
    {
        try
        {
            using var process = Process.GetProcessById(pid);
            if (!process.HasExited)
                process.Kill(entireProcessTree: true);
        }
        catch (Exception ex) when (ex is ArgumentException or InvalidOperationException or System.ComponentModel.Win32Exception)
        {
            // Процесс уже завершился.
        }
    }

    /// <summary>Ссылка на окно-компаньон: маршрут /island и одноразовый код входа, если он есть.</summary>
    internal static string BuildUrl(string? serverUrl, string? handoff)
    {
        var root = string.IsNullOrWhiteSpace(serverUrl) ? VisualDesktop.FallbackUrl : serverUrl.TrimEnd('/');
        var url = root + Route;
        return string.IsNullOrEmpty(handoff) ? url : $"{url}?handoff={Uri.EscapeDataString(handoff)}";
    }

    private static void EnsureDpiAware()
    {
        // Окно позиционируется и обрезается в физических пикселях — процесс должен быть DPI-aware.
        // Инструменты ПК делают то же самое лениво; повторный вызов просто вернёт false.
        try { SetProcessDpiAwarenessContext(new IntPtr(-4)); }
        catch (Exception ex) when (ex is EntryPointNotFoundException or DllNotFoundException)
        {
            try { SetProcessDPIAware(); }
            catch (Exception ex2) when (ex2 is EntryPointNotFoundException or DllNotFoundException) { }
        }
    }

    private static void Log(string message)
    {
        try
        {
            lock (LogSync)
                File.AppendAllText(LogPath,
                    DateTime.Now.ToString("yyyy-MM-dd HH:mm:ss", CultureInfo.InvariantCulture) + " " + message + Environment.NewLine);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            // Журнал рядом с настройками недоступен — окно всё равно должно работать.
        }
    }

    // ── CDP ─────────────────────────────────────────────────────────────────

    /// <summary>
    /// Клиент DevTools-протокола Chromium: слушает события страницы. По нему же приходят формы
    /// островка и команды (перетаскивание, выключение, «Закрыть Conexy»).
    /// </summary>
    private sealed class CdpClient : IAsyncDisposable
    {
        private readonly ClientWebSocket _socket = new();
        // CURSOR_FEED шлёт мышь параллельно с командами управления — WebSocket не терпит
        // одновременный SendAsync из двух мест, поэтому отправка сериализуется.
        private readonly SemaphoreSlim _sendLock = new(1, 1);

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

        // ISLAND_MIRROR: один приёмник на сокет: ответы на запросы (id) уходят в CallAsync,
        // события страницы — в обработчик команд. Раньше цикл управления читал сокет сам,
        // и параллельный покадровый захват экрана не мог получать свои ответы.
        private readonly System.Collections.Concurrent.ConcurrentDictionary<int, TaskCompletionSource<string?>> _pending = new();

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
            catch (JsonException)
            {
                return null;
            }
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

        /// <summary>Ждёт следующее сообщение; null — соединение закрыто или отменено.</summary>
        public async Task<string?> ReceiveAsync(CancellationToken ct)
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
                    if (message.Length > 1024 * 1024) // не копим бесконечность
                        return null;
                    if (result.EndOfMessage)
                        return Encoding.UTF8.GetString(message.ToArray());
                }
            }
            catch (OperationCanceledException)
            {
                return null;
            }
            catch (WebSocketException)
            {
                return null;
            }
        }

        public ValueTask DisposeAsync()
        {
            try { _socket.Dispose(); }
            catch (Exception ex) when (ex is ObjectDisposedException or WebSocketException) { }
            return ValueTask.CompletedTask;
        }
    }

    // ── Win32 ───────────────────────────────────────────────────────────────

    private delegate bool EnumWindowsProc(IntPtr hwnd, IntPtr lParam);

    [StructLayout(LayoutKind.Sequential)]
    private struct Point
    {
        public int X;
        public int Y;
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct Rect
    {
        public int Left;
        public int Top;
        public int Right;
        public int Bottom;
    }

    [DllImport("user32.dll")] private static extern bool EnumWindows(EnumWindowsProc callback, IntPtr lParam);
    [DllImport("user32.dll", CharSet = CharSet.Unicode, EntryPoint = "GetWindowTextW")]
    private static extern int GetWindowText(IntPtr hwnd, StringBuilder text, int maxCount);
    [DllImport("user32.dll")] private static extern bool IsWindowVisible(IntPtr hwnd);
    [DllImport("user32.dll")] private static extern bool IsWindow(IntPtr hwnd);
    [DllImport("user32.dll")] private static extern bool IsIconic(IntPtr hwnd);
    [DllImport("user32.dll")] private static extern uint GetWindowThreadProcessId(IntPtr hwnd, out uint pid);
    [DllImport("user32.dll", SetLastError = true)] private static extern IntPtr SetWindowLongPtr(IntPtr hwnd, int index, IntPtr value);
    [DllImport("user32.dll", SetLastError = true)] private static extern IntPtr GetWindowLongPtr(IntPtr hwnd, int index);
    [DllImport("user32.dll")] private static extern bool SetWindowPos(IntPtr hwnd, IntPtr after, int x, int y, int width, int height, uint flags);
    [DllImport("user32.dll")] private static extern bool ShowWindow(IntPtr hwnd, int command);
    [DllImport("user32.dll")] private static extern bool GetWindowRect(IntPtr hwnd, out Rect rect);
    [DllImport("user32.dll")] private static extern bool GetClientRect(IntPtr hwnd, out Rect rect);
    [DllImport("user32.dll")] private static extern bool ClientToScreen(IntPtr hwnd, ref Point point);
    [DllImport("user32.dll")] private static extern IntPtr GetForegroundWindow();
    [DllImport("user32.dll")] private static extern bool SetForegroundWindow(IntPtr hwnd);
    [DllImport("user32.dll")] private static extern void keybd_event(byte virtualKey, byte scanCode, uint flags, UIntPtr extraInfo);
    [DllImport("user32.dll")] private static extern bool ReleaseCapture();
    [DllImport("user32.dll")] private static extern IntPtr SendMessage(IntPtr hwnd, int message, IntPtr wParam, IntPtr lParam);
    [DllImport("user32.dll", EntryPoint = "PostMessageW")] private static extern bool PostMessage(IntPtr hwnd, int message, IntPtr wParam, IntPtr lParam);
    [DllImport("user32.dll")] private static extern int GetSystemMetrics(int index);
    [DllImport("user32.dll")] private static extern bool GetCursorPos(out Point point);
    [DllImport("user32.dll")] private static extern short GetAsyncKeyState(int virtualKey);
    [DllImport("user32.dll")] private static extern bool SetProcessDpiAwarenessContext(IntPtr context);
    [DllImport("user32.dll")] private static extern bool SetProcessDPIAware();
    [DllImport("dwmapi.dll")] private static extern int DwmSetWindowAttribute(IntPtr hwnd, int attribute, ref int value, int size);
    [DllImport("gdi32.dll")] private static extern bool DeleteObject(IntPtr handle);
    [DllImport("user32.dll", SetLastError = true)] private static extern int SetWindowRgn(IntPtr hwnd, IntPtr region, bool redraw);
    [DllImport("gdi32.dll")] private static extern IntPtr CreateRoundRectRgn(int left, int top, int right, int bottom, int ellipseWidth, int ellipseHeight);
    [DllImport("gdi32.dll")] private static extern IntPtr CreatePolygonRgn(Point[] points, int count, int mode);
    [DllImport("gdi32.dll")] private static extern int CombineRgn(IntPtr destination, IntPtr source1, IntPtr source2, int mode);
    [DllImport("gdi32.dll")] private static extern IntPtr CreateCompatibleDC(IntPtr hdc);
    [DllImport("gdi32.dll")] private static extern bool DeleteDC(IntPtr hdc);
    [DllImport("gdi32.dll")] private static extern IntPtr SelectObject(IntPtr hdc, IntPtr handle);
    [DllImport("gdi32.dll")] private static extern IntPtr CreateDIBSection(IntPtr hdc, ref BitmapInfoHeader info, uint usage, out IntPtr pixels, IntPtr section, uint offset);
    [DllImport("user32.dll")] private static extern IntPtr GetDC(IntPtr hwnd);
    [DllImport("user32.dll")] private static extern int ReleaseDC(IntPtr hwnd, IntPtr hdc);
    [DllImport("user32.dll")] private static extern bool UpdateLayeredWindow(IntPtr hwnd, IntPtr hdcDst, ref Point pptDst, ref Size psize, IntPtr hdcSrc, ref Point pptSrc, uint crKey, ref BlendFunction blend, uint flags);

    [StructLayout(LayoutKind.Sequential)]
    private struct Size
    {
        public int cx;
        public int cy;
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
}
