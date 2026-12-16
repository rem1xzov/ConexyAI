using System.Diagnostics;
using System.Globalization;
using System.Runtime.InteropServices;
using System.Text;

namespace ConexyAI.Desktop;

// VISUAL_DESKTOP: визуальный десктоп — та же веб-версия ConexyAI, но в отдельном окне-приложении на
// этом ПК, рядом с консольным клиентом. Переключаться можно в любой момент: окно и консоль работают
// с одним аккаунтом и одним ПК.
//
// Как устроено: веб-приложение открывается в Chromium (Edge/Chrome) в режиме установленного
// приложения (`--app`), со своим профилем в %APPDATA%\ConexyAI\visual-desktop — поэтому там
// сохраняется вход, история и настройки, как в обычном браузере, но это отдельное окно без вкладок
// и адресной строки. Вклад входа переносится одноразовым кодом (POST /api/auth/desktop-handoff →
// ссылка `?handoff=`), который SPA меняет на сессию: пользователю не нужно входить второй раз.
//
// Окно опознаётся по процессу браузера, запущенному с нашим --user-data-dir (PID + время старта),
// а не только по заголовку: заголовок "ConexyAI Desktop" выставляет сама веб-страница на /desktop,
// поэтому его носит и обычная вкладка браузера пользователя. Заголовок используется только как
// запасной вариант для ФОКУСИРОВКИ: чужое окно нельзя закрывать (WM_CLOSE закрыл бы все вкладки)
// и тем более убивать вместе с деревом процессов браузера.
public static class VisualDesktop
{
    /// <summary>Заголовок окна визуального десктопа; его выставляет SPA на маршруте <see cref="Route"/>.</summary>
    public const string WindowTitle = "ConexyAI Desktop";

    /// <summary>Маршрут веб-приложения, который открывается в визуальном окне.</summary>
    public const string Route = "/desktop";

    /// <summary>Combo переключения консоль ↔ визуальный режим. Три модификатора — чтобы не отнимать
    /// у других программ частые сочетания (Ctrl+Alt+V — «вставить как» в Word, Ctrl+Shift+V — консоли/IDE).</summary>
    public const string HotkeyLabel = "Ctrl+Alt+Shift+V";

    /// <summary>Страница входа в обычном браузере (запасной вариант, когда Chromium-браузера нет).</summary>
    public const string FallbackUrl = "https://conexyai.ru";

    private const int HotkeyId = 0x0CE1;
    private const uint ModAlt = 0x0001;
    private const uint ModControl = 0x0002;
    private const uint ModShift = 0x0004;
    private const uint VkV = 0x56;
    private const uint WmHotkey = 0x0312;
    private const uint WmClose = 0x0010;
    private const int SwHide = 0;
    private const int SwShow = 5;
    private const int SwMinimize = 6;
    private const int SwRestore = 9;

    private static readonly object Sync = new();
    private static readonly object LogSync = new();
    private static int _hotkeyStarted;
    private static int _watcherStarted;
    private static int _consoleHidden;
    private static int _consoleHideNoticeShown;
    private static IntPtr _consoleWindow;
    private static Process? _browser;
    private static IntPtr _visualWindow;

    // VISUAL_OWNERSHIP: окно визуального десктопа принадлежит процессу браузера, который мы запустили
    // с --user-data-dir нашего профиля. Храним PID, время старта (защита от переиспользования PID) и имя
    // exe: по ним окно опознаётся и в этом сеансе, и после перезапуска клиента (файл BrowserStatePath).
    private static int _browserPid;
    private static long _browserStartUtcTicks;
    private static string? _browserExeName;
    private static bool _browserIdentityLoaded;

    /// <summary>
    /// Профиль окна: вход, история и настройки визуального десктопа. По умолчанию лежит рядом с
    /// настройками клиента; CONEXY_VISUAL_PROFILE_DIR переносит его на другой диск (портативная
    /// установка, тесты в песочнице, где профиль пользователя недоступен).
    /// </summary>
    public static string ProfileDir =>
        Environment.GetEnvironmentVariable("CONEXY_VISUAL_PROFILE_DIR") is { Length: > 0 } custom
            ? Path.GetFullPath(custom)
            : Path.Combine(ProjectStore.ConfigDir, "visual-desktop");

    public static string LogPath => Path.Combine(ProjectStore.ConfigDir, "visual-desktop.log");

    /// <summary>
    /// VISUAL_OWNERSHIP: файл с идентичностью браузера нашего профиля (pid, время старта, имя exe).
    /// Нужен, чтобы после перезапуска клиента опознать своё окно, но не принять за него браузер
    /// пользователя: PID без времени старта переиспользуется системой, поэтому одного PID мало.
    /// </summary>
    private static string BrowserStatePath => Path.Combine(ProjectStore.ConfigDir, "visual-desktop.browser");

    /// <summary>Визуальный десктоп есть только на Windows: остальным доступна веб-версия в браузере.</summary>
    public static bool IsSupported => OperatingSystem.IsWindows();

    /// <summary>Удалось ли занять <see cref="HotkeyLabel"/> под переключение консоль/визуальный режим.</summary>
    public static bool HotkeyRegistered { get; private set; }

    /// <summary>Горячую клавишу вообще пытались зарегистрировать (интерактивный клиент это делает всегда).</summary>
    public static bool HotkeyStarted { get; private set; }

    /// <summary>
    /// Консоль свёрнута, потому что пользователь ушёл в визуальный десктоп. Отдельный признак от
    /// <see cref="IsOpen"/>: в терминале IDE окно консоли не находится и скрыть его нельзя, но визуальный
    /// режим всё равно активен. Маршрутизацию подтверждений решает IsOpen (см. RoutingApprover), а этот
    /// флаг — только для возврата терминала и ConsoleApprover.
    /// </summary>
    public static bool ConsoleHiddenByVisual => Volatile.Read(ref _consoleHidden) == 1;

    /// <summary>
    /// Открыто ли окно визуального десктопа НАШЕГО профиля. Единый источник для маршрутизации
    /// подтверждений: окно открыто, даже если консоль не удалось скрыть (терминал IDE). Чужое окно с
    /// тем же заголовком (обычный браузер с открытым /desktop) визуальным десктопом не считается.
    /// </summary>
    public static bool IsOpen => OwnedWindow() != IntPtr.Zero;

    /// <summary>
    /// Открывает визуальный десктоп или поднимает уже открытое окно. Возвращает строку для консоли:
    /// что именно произошло (включая запасной вариант «открыл в браузере»).
    /// </summary>
    public static async Task<string> OpenAsync(ServerClient? server, string? extraQuery = null, CancellationToken ct = default)
    {
        // Пока окно не открылось, фокус ещё может быть в терминале — фиксируем его handle заранее.
        CaptureConsoleWindow();
        var open = OwnedWindow();
        if (open != IntPtr.Zero)
        {
            // ISLAND_ARTIFACT: если окно уже открыто, просто фокусируем — ?chat/&artifact прочитает
            // фронт при следующем открытии (навигацию уже открытой страницы мы не трогаем).
            FocusWindow(open);
            HideConsoleWindow(notify: true);
            return "Визуальный десктоп уже открыт — поднял окно." + ReturnHint;
        }

        if (!OperatingSystem.IsWindows())
        {
            var fallback = BuildUrl(server?.BaseUrl, handoff: null, extraQuery);
            OpenInDefaultBrowser(fallback);
            return "Визуальный десктоп доступен только на Windows. Открыл веб-версию в браузере: " + fallback;
        }

        var browser = FindBrowser();
        if (browser is null)
        {
            // Chromium (Edge/Chrome) — обязательное условие режима приложения. Вместо ошибки открываем
            // обычный браузер: веб-версия работает так же, просто без отдельного окна и переключения.
            var fallback = BuildUrl(server?.BaseUrl, handoff: null, extraQuery);
            OpenInDefaultBrowser(fallback);
            return "Не нашёл Microsoft Edge или Google Chrome — открыл веб-версию в браузере. " +
                   "Поставьте Edge, чтобы получить отдельное окно и переключение " + HotkeyLabel + ".";
        }

        // VISUAL_DESKTOP: одноразовый код для входа в окне. Если сервер его не выдал, страница
        // откроется как обычно — пользователь сможет войти в ней сам, как на сайте.
        string? handoff = null;
        for (var attempt = 0; server is not null && attempt < 3 && handoff is null; attempt++)
        {
            ct.ThrowIfCancellationRequested();
            if (attempt > 0) await Task.Delay(400 * attempt, ct);
            using var timeout = CancellationTokenSource.CreateLinkedTokenSource(ct);
            timeout.CancelAfter(TimeSpan.FromSeconds(7));
            handoff = await server.CreateVisualHandoffAsync(timeout.Token);
        }
        ct.ThrowIfCancellationRequested();
        if (server is not null && handoff is null)
            return "Не удалось передать вход в визуальный клиент. Проверьте соединение и повторите /visual. Консоль остаётся доступной.";
        var url = BuildUrl(server?.BaseUrl, handoff, extraQuery);
        if (server != null && !url.Contains('#')) url += PluginWindow.Start(server);
        if (!Launch(browser, url))
            return "Не удалось открыть отдельное окно ConexyAI. Запрошен запуск веб-версии в браузере.";

        // Окно создаётся асинхронно; ждём его появления именно у НАШЕГО процесса: заголовок
        // "ConexyAI Desktop" есть и у обычной вкладки браузера, поэтому поиск по заголовку для
        // определения «своё/чужое» не годится.
        var exitedAt = -1;
        for (var attempt = 0; attempt < 60; attempt++)
        {
            await Task.Delay(250, ct);
            var window = OwnedWindow();
            if (window != IntPtr.Zero)
            {
                FocusWindow(window);
                // Терминал больше не нужен: пользователь работает в визуальном окне. Подтверждения теперь
                // маршрутизируются по IsOpen, а не по факту скрытия консоли (в IDE-терминале её не найти).
                HideConsoleWindow(notify: true);
                return "Открыл визуальный десктоп: это веб-версия в отдельном окне, вход — как на сайте." +
                       (ConsoleHiddenByVisual ? " Терминал скрыт." : string.Empty) + ToggleHint + ReturnHint;
            }

            if (!LaunchedBrowserExited())
                continue;

            // Chromium мог передать запуск уже работающему браузеру этого профиля (прошлый сеанс
            // клиента): тогда наш процесс сразу завершается, а окно принадлежит чужому PID. Даём окну
            // несколько секунд появиться — но только для фокусировки, закрывать/убивать его нельзя.
            exitedAt = exitedAt < 0 ? attempt : exitedAt;
            if (attempt - exitedAt < 12) // ~3 секунды
                continue;
            break;
        }

        // Окно профиля уже открыто другим процессом клиента (либо наш запуск передал его туда, либо это
        // остаток прошлого сеанса, который не удалось опознать). Поднимаем по заголовку — но только
        // фокусируем: закрывать/убивать процесс, которым мы не управляем, нельзя.
        if (WindowHandle() is var foreignWindow && foreignWindow != IntPtr.Zero)
        {
            FocusWindow(foreignWindow);
            return "Окно визуального десктопа уже открыто другим процессом (например, прошлым сеансом conexy) — поднял его. " +
                   "Закройте его вручную, чтобы клиент мог им управлять." + ReturnHint;
        }

        return "Браузер запущен, но окно визуального десктопа пока не появилось. " + ToggleHint;
    }

    /// <summary>Поднимает открытое окно визуального десктопа (или открывает его).</summary>
    public static async Task<string> ToggleAsync()
    {
        var window = OwnedWindow();
        if (window != IntPtr.Zero)
        {
            if (IsForeground(window))
            {
                ShowConsole();
                return "Визуальный десктоп закрыт — вы в консоли.";
            }

            FocusWindow(window);
            HideConsoleWindow();
            return "Вернулся в визуальный десктоп." + ReturnHint;
        }

        // Окно с нашим заголовком может принадлежать браузеру пользователя (вкладка /desktop) или
        // прошлому процессу клиента: поднять его можно, но режим не переключаем и консоль не прячем —
        // этим окном мы не управляем.
        if (WindowHandle() is var foreignWindow && foreignWindow != IntPtr.Zero)
        {
            FocusWindow(foreignWindow);
            return "Поднял окно ConexyAI Desktop. Этот сеанс клиента им не управляет: закрыть окно можно в браузере.";
        }

        return await OpenAsync(ServerClient.Current);
    }

    /// <summary>
    /// Режимы не живут одновременно: визуальное окно закрывается, консоль возвращается на экран.
    /// Вызывается командой /console, кнопкой «В консоль» в окне и горячей клавишей.
    /// </summary>
    public static bool ShowConsole()
    {
        CloseVisualWindow();
        return RestoreConsoleWindow();
    }

    /// <summary>Сворачивает окно визуального десктопа, не трогая фокус (его уже держит консоль).</summary>
    public static bool Minimize()
    {
        var window = OwnedWindow();
        if (window == IntPtr.Zero)
            return false;
        if (!IsIconic(window))
            ShowWindow(window, SwMinimize);
        return true;
    }

    /// <summary>Закрывает окно визуального десктопа (сессия входа остаётся в его профиле).</summary>
    public static bool Close()
    {
        var hadWindow = CloseVisualWindow();
        // Закрыли окно — пользователь остался без интерфейса: возвращаем консоль сразу.
        RestoreConsoleWindow();
        return hadWindow;
    }

    /// <summary>
    /// Закрывает окно и процесс ТОЛЬКО нашего профиля и дожидается выхода процесса: если просто
    /// свернуть, рядом останется живое окно, а пользователь просил переключаться между режимами, а не
    /// держать оба. Чужое окно с заголовком визуального десктопа (обычный браузер пользователя или окно
    /// другого сеанса без подтверждённой идентичности) не закрываем: WM_CLOSE закрыл бы весь браузер со
    /// всеми вкладками, а KillBrowser — весь процесс браузера пользователя.
    /// </summary>
    private static bool CloseVisualWindow()
    {
        var window = OwnedWindow();
        if (window != IntPtr.Zero)
        {
            var pid = ProcessIdOf(window);
            PostMessage(window, WmClose, IntPtr.Zero, IntPtr.Zero);
            for (var attempt = 0; attempt < 30 && OwnedWindow() != IntPtr.Zero; attempt++)
                Thread.Sleep(100);
            if (OwnedWindow() != IntPtr.Zero)
                KillBrowser(pid);

            _visualWindow = IntPtr.Zero;
            // Chromium обычно завершается после WM_CLOSE, но может остаться фоновым процессом
            // (background mode) и держать профиль. Даём ему пару секунд завершиться штатно, затем
            // добиваем ТОЛЬКО свой процесс; идентичность нужна, только пока он жив.
            for (var attempt = 0; attempt < 15 && BrowserAlive(); attempt++)
                Thread.Sleep(100);
            if (BrowserAlive())
                KillOwnedBrowser();
            if (!BrowserAlive())
                ClearBrowserTracking();
            return true;
        }

        // Окна нет, но наш процесс мог остаться в фоне (Chromium держит профиль) — закрываем только его.
        return KillOwnedBrowser();
    }

    /// <summary>
    /// Прячет окно консоли, пока пользователь работает в визуальном десктопе: он не должен видеть
    /// два интерфейса сразу. Скрытое окно остаётся живым — оно хранит сессию и горячую клавишу, —
    /// и возвращается кнопкой «В консоль», /console или Ctrl+Alt+Shift+V.
    /// </summary>
    /// <param name="notify">
    /// Сообщить пользователю, что терминал спрятать не удалось. Только для вызовов из интерактивного
    /// клиента: по горячей клавише печатать в консоль нельзя — TUI в этот момент читает ввод.
    /// </param>
    private static void HideConsoleWindow(bool notify = false)
    {
        if (!OperatingSystem.IsWindows())
            return;
        // CONSOLE_OWNERSHIP: с этого момента интерфейсом владеет визуальное окно. Владельца переключаем
        // ДО любых сообщений: Ui сам решит, что можно писать в (скрытую) консоль, а что — нет.
        ConsoleOutput.SetOwner(ConsoleOwner.VisualDesktop, consoleVisible: false);
        var console = ConsoleWindowForHide();
        if (console == IntPtr.Zero)
        {
            // VISUAL_APPROVALS: в терминале IDE (Rider/VS Code) окно консоли не находится — прятать нечего.
            // Раньше это молчало, и подтверждения уходили в терминал, который пользователь не видит.
            // Теперь они маршрутизируются по IsOpen, а пользователю говорим, где их искать.
            if (notify && Interlocked.Exchange(ref _consoleHideNoticeShown, 1) == 0)
                Ui.Notice("  ◦ Окно терминала не удалось скрыть (так бывает в терминале IDE) — " +
                          "подтверждения будут открываться в визуальном окне ConexyAI.");
            return;
        }
        _consoleWindow = console;
        // Сначала убираем окно с экрана (SW_HIDE), а если хост терминала не дал спрятать его —
        // сворачиваем: в обоих случаях пользователь видит только визуальный десктоп.
        ShowWindow(console, SwHide);
        Thread.Sleep(150);
        if (IsWindowVisible(console))
            ShowWindow(console, SwMinimize);
        Volatile.Write(ref _consoleHidden, 1);
        Log("console hidden: " + TitleOf(console) + " hwnd=" + console);
    }

    /// <summary>Возвращает на экран консоль, которую мы спрятали при переходе в визуальный режим.</summary>
    public static bool RestoreConsoleWindow()
    {
        if (!OperatingSystem.IsWindows())
        {
            // Визуального окна здесь нет: консоль — единственный интерфейс, владение не меняется.
            ConsoleOutput.SetOwner(ConsoleOwner.InteractiveConsole, consoleVisible: true);
            return false;
        }

        // Скрытое окно не находится перебором видимых окон — держим его handle, а при протухании
        // ищем заново (например, после перезапуска терминала).
        var console = _consoleWindow != IntPtr.Zero && IsWindow(_consoleWindow) ? _consoleWindow : ConsoleWindow();
        if (console == IntPtr.Zero)
        {
            Volatile.Write(ref _consoleHidden, 0);
            RestoreConsoleOwnership();
            return false;
        }

        _consoleWindow = console;
        ShowWindow(console, SwRestore);
        FocusWindow(console);
        Volatile.Write(ref _consoleHidden, 0);
        RestoreConsoleOwnership();
        return true;
    }

    /// <summary>
    /// CONSOLE_OWNERSHIP: консоль снова активный интерфейс. Владельца переключаем и сразу же просим Ui
    /// стереть недорисованные элементы и перерисовать рамку ввода, чтобы на экране не осталось мусора
    /// от вывода, который шёл, пока окно было открыто.
    /// </summary>
    private static void RestoreConsoleOwnership()
    {
        ConsoleOutput.SetOwner(ConsoleOwner.InteractiveConsole, consoleVisible: true);
        Ui.AfterVisualReturn();
    }

    /// <summary>
    /// Следит за визуальным окном: если пользователь закрыл его крестиком, консоль возвращается на
    /// экран сама — без этого клиент остался бы в фоне со свёрнутым терминалом.
    /// </summary>
    public static void StartWatcher()
    {
        if (!OperatingSystem.IsWindows())
            return;
        if (Interlocked.Exchange(ref _watcherStarted, 1) == 1)
            return;

        var thread = new Thread(ConsoleWatcherLoop)
        {
            IsBackground = true,
            Name = "conexy-visual-console-watch",
        };
        thread.Start();
    }

    private static void ConsoleWatcherLoop()
    {
        while (true)
        {
            Thread.Sleep(700);
            if (OwnedWindow() != IntPtr.Zero)
                continue;
            // CONSOLE_OWNERSHIP: окно закрыто, но консоль может оставаться скрытой (или владение ещё
            // числится за окном, если терминал в IDE спрятать не удалось) — возвращаем терминал.
            if (!ConsoleHiddenByVisual && !ConsoleOutput.IsVisualOwner)
                continue;
            // Окно визуального десктопа закрыто внешне — возвращаем терминал.
            if (RestoreConsoleWindow())
                Log("visual desktop closed; console restored");
        }
    }

    /// <summary>
    /// Удаляет профиль визуального окна вместе с сохранённой сессией. Вызывается при выходе из
    /// аккаунта и при смене ключа, чтобы на общем ПК визуальный десктоп не остался вошедшим под
    /// прежним пользователем. Возвращает true, только если профиля больше нет; false — вызывающий
    /// обязан показать ошибку, а не писать «Ключ удалён», оставляя окно залогиненным.
    /// </summary>
    public static bool Reset()
    {
        if (!OperatingSystem.IsWindows())
        {
            // VISUAL_DESKTOP: окна здесь нет, P/Invoke в user32 бросил бы DllNotFoundException. Профиль
            // всё равно чистим: вход не должен переехать на другой аккаунт.
            _visualWindow = IntPtr.Zero;
            var cleared = DeleteProfileWithRetry();
            if (cleared)
                ClearBrowserTracking(); // файл идентичности, если остался от другой ОС/сборки, больше не нужен
            return cleared;
        }

        // Сначала закрываем ТОЛЬКО наш процесс (чужой браузер пользователя не трогаем — см.
        // CloseVisualWindow), затем удаляем профиль с повторами: Chromium отпускает файлы не сразу.
        CloseVisualWindow();
        var deleted = DeleteProfileWithRetry();
        if (deleted)
            ClearBrowserTracking(); // профиля больше нет — запомненная идентичность и Process-хэндл не нужны
        _visualWindow = IntPtr.Zero;
        RestoreConsoleWindow();
        return deleted;
    }

    /// <summary>
    /// DELETE_PROFILE_RETRY: Chromium/антивирус отпускают файлы профиля не мгновенно, поэтому удаляем
    /// несколько раз с нарастающей паузой. false — профиль остался (например, его держит браузер,
    /// которым этот сеанс не управляет); вызывающий не должен рапортовать успех.
    /// </summary>
    private static bool DeleteProfileWithRetry()
    {
        if (DeleteProfile())
            return true;

        // Профиль может держать фоновый процесс нашего же браузера — закрываем только его.
        KillOwnedBrowser();

        var delayMs = 200;
        for (var attempt = 0; attempt < 5; attempt++)
        {
            Thread.Sleep(delayMs);
            if (DeleteProfile())
                return true;
            delayMs = Math.Min(delayMs * 2, 2000);
        }

        Log("profile cleanup failed; it may stay signed in: " + ProfileDir);
        return false;
    }

    private static bool DeleteProfile()
    {
        try
        {
            if (!Directory.Exists(ProfileDir))
                return true;
            Directory.Delete(ProfileDir, recursive: true);
            return true;
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            return false;
        }
    }

    private static void KillBrowser(int pid)
    {
        if (pid <= 0)
            return;
        try
        {
            using var process = Process.GetProcessById(pid);
            if (!process.HasExited)
                process.Kill(entireProcessTree: true);
        }
        catch (Exception ex) when (ex is ArgumentException or InvalidOperationException or System.ComponentModel.Win32Exception)
        {
            // Процесс уже завершился — это нормальный исход.
        }
    }

    /// <summary>Человеческое состояние визуального десктопа для команды `/visual status`.</summary>
    public static string Describe()
    {
        if (!OperatingSystem.IsWindows())
            return "Визуальный десктоп доступен только на Windows. Веб-версия открывается в браузере.";

        var browser = FindBrowser();
        var window = OwnedWindow();
        // VISUAL_OWNERSHIP: чужое окно с нашим заголовком (вкладка /desktop в обычном браузере или окно
        // другого сеанса) видно, но закрывать/убивать его нельзя — показываем это честно.
        var foreignWindow = window == IntPtr.Zero ? WindowHandle() : IntPtr.Zero;
        var windowState = window != IntPtr.Zero
            ? "Окно визуального десктопа открыто (управляется этим клиентом)."
            : foreignWindow != IntPtr.Zero
                ? "Окно с заголовком визуального десктопа открыто другим процессом (этим клиентом не управляется)."
                : "Окно визуального десктопа закрыто.";
        var lines = new List<string>
        {
            windowState,
            browser is null
                ? "Microsoft Edge / Google Chrome не найдены — доступна только веб-версия в браузере."
                : "Браузер: " + browser,
            "Профиль окна (вход и настройки): " + ProfileDir,
            ConsoleHiddenByVisual
                ? "Терминал скрыт: вы в визуальном режиме. /console или кнопка «В консоль» закроют окно и вернут терминал."
                : "Терминал на экране.",
            "По умолчанию при запуске: " + (ClientConfig.LoadVisualDefault() ? "визуальный десктоп" : "консоль") +
            " (/visual default — переключить).",
            HotkeyRegistered
                ? "Переключение консоль ↔ визуальный режим: " + HotkeyLabel + "."
                : HotkeyStarted
                    ? HotkeyLabel + " занят другим приложением — переключайтесь через /visual и /console."
                    : "Горячая клавиша не запущена: она работает в интерактивном клиенте (conexy).",
        };
        return string.Join("\n  ", lines);
    }

    /// <summary>Включает глобальное переключение <see cref="HotkeyLabel"/>. Безопасно вызывать несколько раз.</summary>
    public static void StartHotkey()
    {
        if (!OperatingSystem.IsWindows())
            return;
        if (Interlocked.Exchange(ref _hotkeyStarted, 1) == 1)
            return;

        HotkeyStarted = true;
        var thread = new Thread(HotkeyLoop)
        {
            IsBackground = true,
            Name = "conexy-visual-hotkey",
        };
        thread.Start();
    }

    /// <summary>Ссылка на визуальный десктоп: маршрут /desktop и одноразовый код входа, если он есть.</summary>
    internal static string BuildUrl(string? serverUrl, string? handoff, string? extraQuery = null)
    {
        var root = string.IsNullOrWhiteSpace(serverUrl) ? FallbackUrl : serverUrl.TrimEnd('/');
        var url = root + Route;
        if (!string.IsNullOrEmpty(handoff))
            url += "?handoff=" + Uri.EscapeDataString(handoff);
        // ISLAND_ARTIFACT: дописываем ?chat=...&artifact=... корректно (первый ? либо & после handoff).
        if (!string.IsNullOrWhiteSpace(extraQuery))
            url += (url.Contains('?') ? "&" : "?") + extraQuery;
        return url;
    }

    /// <summary>Путь к Chromium-браузеру (Edge приоритетнее) или null, если его нет.</summary>
    internal static string? FindBrowser()
    {
        if (!OperatingSystem.IsWindows())
            return null;

        foreach (var root in new[]
                 {
                     Environment.GetEnvironmentVariable("ProgramFiles(x86)"),
                     Environment.GetEnvironmentVariable("ProgramFiles"),
                     Environment.GetEnvironmentVariable("LocalAppData"),
                 })
        {
            if (string.IsNullOrWhiteSpace(root))
                continue;

            var edge = Path.Combine(root, "Microsoft", "Edge", "Application", "msedge.exe");
            if (File.Exists(edge))
                return edge;

            var chrome = Path.Combine(root, "Google", "Chrome", "Application", "chrome.exe");
            if (File.Exists(chrome))
                return chrome;
        }

        return null;
    }

    private static string ToggleHint => HotkeyRegistered ? " " + HotkeyLabel + " — переключиться на консоль." : string.Empty;

    /// <summary>Как вернуться из визуального окна в терминал — показывается после открытия окна.</summary>
    public const string ReturnHint = " Вернуться в консоль: /console или кнопка «В консоль» в окне.";

    /// <summary>
    /// Запускает Chromium в режиме приложения. true — запустили отдельное окно; false — запуск не удался,
    /// и мы открыли веб-версию в браузере по умолчанию (тогда идентичности процесса нет и владеть окном
    /// нельзя).
    /// </summary>
    private static bool Launch(string browser, string url)
    {
        var start = new ProcessStartInfo
        {
            FileName = browser,
            UseShellExecute = false,
            CreateNoWindow = true,
            // Не наследуем консольные потоки клиента: иначе `conexy | tee log` (или CI-пайп) ждёт
            // закрытия браузера, потому что его процесс держит наш stdout.
            RedirectStandardOutput = true,
            RedirectStandardError = true,
            RedirectStandardInput = true,
        };
        // Режим установленного приложения: без вкладок, адресной строки и меню браузера.
        start.ArgumentList.Add("--app=" + url);
        start.ArgumentList.Add("--user-data-dir=" + ProfileDir);
        start.ArgumentList.Add("--window-size=1440,900");
        start.ArgumentList.Add("--no-first-run");
        start.ArgumentList.Add("--no-default-browser-check");
        start.ArgumentList.Add("--disable-session-crashed-bubble");
        // Отдельный профиль приложения должен открывать сервер тем же маршрутом, что и CLI.
        if (NetProxy.FromUrl(ClientConfig.LoadHttpProxy()) is null)
            start.ArgumentList.Add("--no-proxy-server");

        lock (Sync)
        {
            try
            {
                Directory.CreateDirectory(ProfileDir);
                // Хэндл предыдущего браузера больше не нужен; если запуск не удастся, объект не должен
                // остаться «полуживым» (обращение к нему бросило бы ObjectDisposedException).
                _browser?.Dispose();
                _browser = null;
                _browser = Process.Start(start);
                Log("launched browser pid=" + (_browser?.Id.ToString() ?? "?"));
            }
            catch (Exception ex) when (ex is IOException or System.ComponentModel.Win32Exception or InvalidOperationException)
            {
                Log("launch failed: " + ex.GetType().Name);
                _browser = null;
                OpenInDefaultBrowser(url);
                return false;
            }
        }

        // VISUAL_OWNERSHIP: запоминаем PID/время старта/exe — по ним опознаём своё окно, чтобы никогда
        // не закрыть обычный браузер пользователя с открытой вкладкой /desktop.
        if (_browser is not { } launched)
        {
            OpenInDefaultBrowser(url);
            return false;
        }

        RememberBrowser(launched, browser);
        return true;
    }

    private static void OpenInDefaultBrowser(string url)
    {
        try
        {
            if (OperatingSystem.IsWindows() || OperatingSystem.IsMacOS())
            {
                // PROCESS_LEAK: хэндл запускаемого процесса освобождаем сразу — браузер живёт сам.
                using var shellOpen = Process.Start(new ProcessStartInfo(url) { UseShellExecute = true });
                return;
            }

            using var opener = Process.Start(new ProcessStartInfo("xdg-open") { ArgumentList = { url }, UseShellExecute = false });
        }
        catch (Exception ex) when (ex is IOException or System.ComponentModel.Win32Exception or InvalidOperationException)
        {
            Log("default browser failed: " + ex.GetType().Name);
        }
    }

    private static void HotkeyLoop()
    {
        // Очередь сообщений нужна до RegisterHotKey: WM_HOTKEY доставляется в очередь потока.
        PeekMessage(out _, IntPtr.Zero, 0, 0, 0);
        if (!RegisterHotKey(IntPtr.Zero, HotkeyId, ModControl | ModAlt | ModShift, VkV))
        {
            Log("hotkey " + HotkeyLabel + " is already taken");
            return;
        }

        HotkeyRegistered = true;
        Log("hotkey " + HotkeyLabel + " registered");
        try
        {
            while (GetMessage(out var message, IntPtr.Zero, 0, 0) > 0)
            {
                if (message.message == WmHotkey && message.wParam == (IntPtr)HotkeyId)
                    _ = ToggleFromHotkeyAsync();
            }
        }
        finally
        {
            HotkeyRegistered = false;
            UnregisterHotKey(IntPtr.Zero, HotkeyId);
        }
    }

    /// <summary>
    /// Переключение по горячей клавише. Печатать в консоль нельзя: TUI в этот момент может читать
    /// ввод, поэтому режимы просто переключаются без сообщений.
    /// </summary>
    private static async Task ToggleFromHotkeyAsync()
    {
        try
        {
            await ToggleAsync();
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            Log("hotkey toggle failed: " + ex.GetType().Name);
        }
    }

    /// <summary>
    /// Окно с заголовком визуального десктопа, даже если оно принадлежит НЕ нашему процессу: обычная
    /// вкладка браузера пользователя с открытым /desktop или окно прошлого сеанса клиента. Годится
    /// ТОЛЬКО для фокусировки: WM_CLOSE чужому окну браузера закрыл бы все вкладки, а KillBrowser —
    /// весь браузер пользователя. Для закрытия/убийства используется только OwnedWindow.
    /// </summary>
    private static IntPtr WindowHandle()
    {
        if (!OperatingSystem.IsWindows())
            return IntPtr.Zero;

        var exact = FindWindow(null, WindowTitle);
        if (exact != IntPtr.Zero && IsWindowVisible(exact))
            return exact;

        // Запас на случай, если Chromium добавит к заголовку суффикс: ищем по началу строки.
        var found = IntPtr.Zero;
        EnumWindows((handle, _) =>
        {
            if (!IsWindowVisible(handle))
                return true;
            var title = TitleOf(handle);
            if (title.StartsWith(WindowTitle, StringComparison.OrdinalIgnoreCase))
            {
                found = handle;
                return false;
            }

            return true;
        }, IntPtr.Zero);
        return found;
    }

    /// <summary>
    /// Окно визуального десктопа, принадлежащее процессу НАШЕГО профиля (запущенному с нашим
    /// --user-data-dir). Только такое окно можно поднимать/прятать вместе с консолью, закрывать и
    /// убивать. 0 — окно закрыто или принадлежит другому процессу.
    /// </summary>
    private static IntPtr OwnedWindow()
    {
        // VISUAL_DESKTOP: окно и user32 существуют только в Windows. Без этой защиты поиск окна уходил
        // в FindWindow на macOS/Linux, где P/Invoke бросает DllNotFoundException — `conexy logout`,
        // `login` (сброс окна) и `--visual` падали вместо того, чтобы просто работать в консоли.
        if (!OperatingSystem.IsWindows())
            return IntPtr.Zero;

        var pid = OwnedBrowserPid();
        if (pid == 0)
        {
            _visualWindow = IntPtr.Zero;
            return IntPtr.Zero;
        }

        // Кэш handle: страница может менять document.title, но handle стабилен. Проверяем, что окно живо
        // и всё ещё принадлежит нашему процессу (система переиспользует handle после закрытия окна).
        if (_visualWindow != IntPtr.Zero)
        {
            if (IsWindow(_visualWindow) && IsWindowVisible(_visualWindow) && ProcessIdOf(_visualWindow) == pid)
                return _visualWindow;
            _visualWindow = IntPtr.Zero;
        }

        var window = MainWindowOf(pid);
        if (window == IntPtr.Zero)
            window = FindWindowOfProcess(pid);
        if (window != IntPtr.Zero)
            _visualWindow = window;
        return window;
    }

    /// <summary>
    /// Видимое окно процесса: запасной поиск, если Process.MainWindowHandle не дал handle (у Chromium
    /// окно-приложение иногда не попадает под эвристику MainWindowHandle). Ищем только среди окон
    /// НАШЕГО процесса — чужой браузер сюда попасть не может.
    /// </summary>
    private static IntPtr FindWindowOfProcess(int pid)
    {
        var titled = IntPtr.Zero;
        var any = IntPtr.Zero;
        EnumWindows((handle, _) =>
        {
            if (!IsWindowVisible(handle) || ProcessIdOf(handle) != pid)
                return true;
            var title = TitleOf(handle);
            if (title.StartsWith(WindowTitle, StringComparison.OrdinalIgnoreCase))
            {
                titled = handle;
                return false;
            }

            if (any == IntPtr.Zero && title.Length > 0)
                any = handle;
            return true;
        }, IntPtr.Zero);
        return titled != IntPtr.Zero ? titled : any;
    }

    /// <summary>Главное окно процесса нашего браузера. Chromium создаёт его до загрузки страницы.</summary>
    private static IntPtr MainWindowOf(int pid)
    {
        try
        {
            using var process = Process.GetProcessById(pid);
            if (process.HasExited)
                return IntPtr.Zero;
            process.Refresh();
            var window = process.MainWindowHandle;
            return window != IntPtr.Zero && IsWindow(window) && IsWindowVisible(window) ? window : IntPtr.Zero;
        }
        catch (Exception ex) when (ex is ArgumentException or InvalidOperationException or System.ComponentModel.Win32Exception)
        {
            return IntPtr.Zero;
        }
    }

    /// <summary>
    /// PID браузера нашего профиля: либо запущенного этим процессом, либо запомненного прошлым запуском
    /// клиента (BrowserStatePath). 0 — владелец неизвестен, и тогда чужие окна/процессы не трогаем.
    /// </summary>
    private static int OwnedBrowserPid()
    {
        if (_browserPid != 0)
        {
            if (ProcessMatches(_browserPid, _browserStartUtcTicks, _browserExeName))
                return _browserPid;
            ClearBrowserTracking(); // процесс завершился или PID переиспользован системой
            return 0;
        }

        if (_browserIdentityLoaded)
            return 0;

        _browserIdentityLoaded = true;
        try
        {
            if (!File.Exists(BrowserStatePath))
                return 0;
            var lines = File.ReadAllLines(BrowserStatePath);
            if (lines.Length < 3
                || !int.TryParse(lines[0], NumberStyles.Integer, CultureInfo.InvariantCulture, out var pid)
                || !long.TryParse(lines[1], NumberStyles.Integer, CultureInfo.InvariantCulture, out var startTicks)
                || string.IsNullOrWhiteSpace(lines[2]))
            {
                TryDeleteBrowserState();
                return 0;
            }

            var exeName = lines[2].Trim();
            if (!ProcessMatches(pid, startTicks, exeName))
            {
                // Файл остался от прошлого запуска: процесс давно завершился (или PID занят другим).
                TryDeleteBrowserState();
                return 0;
            }

            _browserPid = pid;
            _browserStartUtcTicks = startTicks;
            _browserExeName = exeName;
            return pid;
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            return 0;
        }
    }

    /// <summary>
    /// Проверяет, что PID всё ещё принадлежит тому же процессу. Время старта обязательно: система
    /// переиспользует PID, и без него можно «опознать» чужой браузер и убить его вместе с вкладками.
    /// </summary>
    private static bool ProcessMatches(int pid, long startUtcTicks, string? exeName)
    {
        if (pid <= 0)
            return false;
        try
        {
            using var process = Process.GetProcessById(pid);
            if (process.HasExited)
                return false;
            if (!string.IsNullOrWhiteSpace(exeName)
                && !process.ProcessName.Equals(exeName, StringComparison.OrdinalIgnoreCase))
                return false;

            if (startUtcTicks == 0)
            {
                // Время старта не записалось: доверяем только «живому» объекту процесса этого сеанса.
                lock (Sync)
                    return _browser is { HasExited: false } tracked && tracked.Id == pid;
            }

            // FILETIME → DateTime может потерять доли миллисекунды: допускаем секунду.
            var started = process.StartTime.ToUniversalTime().Ticks;
            return Math.Abs(started - startUtcTicks) <= TimeSpan.TicksPerSecond;
        }
        catch (Exception ex) when (ex is ArgumentException or InvalidOperationException or System.ComponentModel.Win32Exception)
        {
            return false;
        }
    }

    /// <summary>Процесс нашего браузера ещё жив (и это точно он, а не переиспользованный PID).</summary>
    private static bool BrowserAlive() =>
        _browserPid != 0 && ProcessMatches(_browserPid, _browserStartUtcTicks, _browserExeName);

    /// <summary>
    /// Запоминает браузер нашего профиля (PID + время старта + имя exe). Время старта и имя exe
    /// защищают от переиспользования PID после перезапуска клиента: без них идентичности нет, и
    /// закрывать/убивать процесс мы не станем.
    /// </summary>
    private static void RememberBrowser(Process process, string browserExe)
    {
        int pid;
        long startTicks = 0;
        try
        {
            pid = process.Id;
            try
            {
                startTicks = process.StartTime.ToUniversalTime().Ticks;
            }
            catch (Exception ex) when (ex is InvalidOperationException or System.ComponentModel.Win32Exception)
            {
                // Процесс уже завершился: идентичность без времени старта не переживёт перезапуск клиента.
            }
        }
        catch (InvalidOperationException)
        {
            return;
        }

        var exeName = Path.GetFileNameWithoutExtension(browserExe);
        var identityExe = string.IsNullOrWhiteSpace(exeName) ? null : exeName;
        lock (Sync)
        {
            _browserPid = pid;
            _browserStartUtcTicks = startTicks;
            _browserExeName = identityExe;
        }
        _browserIdentityLoaded = true;

        if (startTicks == 0)
        {
            TryDeleteBrowserState();
            return;
        }

        try
        {
            Directory.CreateDirectory(ProjectStore.ConfigDir);
            File.WriteAllLines(BrowserStatePath, new[]
            {
                pid.ToString(CultureInfo.InvariantCulture),
                startTicks.ToString(CultureInfo.InvariantCulture),
                identityExe ?? string.Empty,
            });
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            Log("browser identity save failed: " + ex.GetType().Name);
        }
    }

    /// <summary>Забывает идентичность браузера: Process-хэндл освобождается, файл состояния удаляется.</summary>
    private static void ClearBrowserTracking()
    {
        lock (Sync)
        {
            _browserPid = 0;
            _browserStartUtcTicks = 0;
            _browserExeName = null;
            _browser?.Dispose();
            _browser = null;
        }
        _browserIdentityLoaded = true; // файл уже прочитан/удалён — повторно не грузим
        TryDeleteBrowserState();
    }

    /// <summary>
    /// Убивает ТОЛЬКО процесс нашего профиля (с его дочерними процессами). Чужой браузер не трогаем:
    /// без подтверждённой идентичности метод ничего не делает.
    /// </summary>
    private static bool KillOwnedBrowser()
    {
        var pid = OwnedBrowserPid();
        if (pid == 0)
            return false;
        KillBrowser(pid);
        return true;
    }

    /// <summary>Наш запущенный браузер уже завершился (Chromium передал окно другому процессу профиля).</summary>
    private static bool LaunchedBrowserExited()
    {
        lock (Sync)
        {
            try
            {
                return _browser is null or { HasExited: true };
            }
            catch (InvalidOperationException)
            {
                return true;
            }
        }
    }

    private static void TryDeleteBrowserState()
    {
        try
        {
            if (File.Exists(BrowserStatePath))
                File.Delete(BrowserStatePath);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            // Файл — лишь подсказка для следующего сеанса; его отсутствие ничего не ломает.
        }
    }

    /// <summary>
    /// Запоминает окно терминала заранее — пока пользователь ещё в консоли. После запуска окна
    /// визуального десктопа Chromium забирает фокус, а у Windows Terminal несколько top-level окон;
    /// поэтому handle видимого терминала фиксируем до открытия окна (при /visual, --visual и старте).
    /// </summary>
    public static void CaptureConsoleWindow()
    {
        if (!OperatingSystem.IsWindows())
            return;
        if (_consoleWindow != IntPtr.Zero && IsWindow(_consoleWindow) && IsWindowVisible(_consoleWindow))
            return;

        // 1. Активное окно — если это терминал клиента (заголовок ставит сам TUI: «Conexy»).
        //    Проверяем именно заголовок, а не процесс: окно плавающего круга тоже живёт в
        //    powershell.exe, и раньше проверка «процесс — терминал» прятала круг вместо консоли.
        var foreground = GetForegroundWindow();
        if (foreground != IntPtr.Zero && IsWindowVisible(foreground) && IsConsoleWindowTitle(TitleOf(foreground)))
        {
            _consoleWindow = foreground;
            Log("console captured from foreground: " + DescribeWindow(foreground));
            return;
        }

        // 2. Видимое окно терминала с заголовком клиента (активная вкладка Windows Terminal).
        var byTitle = ConsoleWindow();
        if (byTitle != IntPtr.Zero)
        {
            _consoleWindow = byTitle;
            Log("console captured by title: " + DescribeWindow(byTitle));
            return;
        }

        // 3. Классический conhost: GetConsoleWindow даёт само окно терминала, если у него есть
        //    заголовок клиента. Служебное окно консоли (пустой заголовок) не берём.
        var console = GetConsoleWindow();
        if (console != IntPtr.Zero)
        {
            var root = GetAncestor(console, GaRoot);
            if (root != IntPtr.Zero)
                console = root;
            if (IsWindowVisible(console) && IsConsoleWindowTitle(TitleOf(console)))
            {
                _consoleWindow = console;
                Log("console captured by GetConsoleWindow: " + DescribeWindow(console));
                return;
            }
        }

        Log("console window not found; it will not be hidden");
    }

    private static string DescribeWindow(IntPtr window) =>
        "'" + TitleOf(window) + "' hwnd=" + window;
    /// <summary>
    /// Окно терминала, в котором запущен клиент. Сохранённый handle — приоритет: он взят до того,
    /// как фокус забрал визуальный десктоп.
    /// </summary>
    private static IntPtr ConsoleWindowForHide()
    {
        if (!OperatingSystem.IsWindows())
            return IntPtr.Zero;
        if (_consoleWindow != IntPtr.Zero && IsWindow(_consoleWindow) && IsWindowVisible(_consoleWindow))
            return _consoleWindow;

        var foreground = GetForegroundWindow();
        if (foreground != IntPtr.Zero && IsConsoleWindowTitle(TitleOf(foreground)))
            return foreground;

        // Резерв: активное окно не терминал (фокус уже у браузера) — ищем по заголовку, а затем
        // пробуем корень окна консоли текущего процесса (только если у него заголовок клиента).
        var found = ConsoleWindow();
        if (found != IntPtr.Zero)
            return found;
        var console = GetConsoleWindow();
        if (console == IntPtr.Zero)
            return IntPtr.Zero;
        var root = GetAncestor(console, GaRoot);
        if (root != IntPtr.Zero)
            console = root;
        return IsWindowVisible(console) && IsConsoleWindowTitle(TitleOf(console)) ? console : IntPtr.Zero;
    }

    private static bool IsConsoleWindowTitle(string title) =>
        title.Length > 0
        && (title.Equals(ClientWindow.WindowTitle, StringComparison.OrdinalIgnoreCase)
            || title.StartsWith(ClientWindow.WindowTitle + " ", StringComparison.OrdinalIgnoreCase)
            || title.StartsWith(ClientWindow.WindowTitle + " —", StringComparison.OrdinalIgnoreCase)
            || title.Contains(" — " + ClientWindow.WindowTitle, StringComparison.OrdinalIgnoreCase));

    private static IntPtr ConsoleWindow()
    {
        var found = IntPtr.Zero;
        EnumWindows((handle, _) =>
        {
            if (!IsWindowVisible(handle))
                return true;
            if (IsConsoleWindowTitle(TitleOf(handle)))
            {
                found = handle;
                return false;
            }

            return true;
        }, IntPtr.Zero);
        return found;
    }

    private static bool FocusConsole()
    {
        var console = ConsoleWindow();
        if (console == IntPtr.Zero)
            return false;
        FocusWindow(console);
        return true;
    }

    private static bool IsForeground(IntPtr window) => GetForegroundWindow() == window;

    private static int ProcessIdOf(IntPtr window)
    {
        GetWindowThreadProcessId(window, out var pid);
        return (int)pid;
    }

    private static void FocusWindow(IntPtr window)
    {
        if (IsIconic(window))
            ShowWindow(window, SwRestore);
        else
            ShowWindow(window, SwShow);
        // Windows не даёт фоновому процессу увести фокус без «своего» действия пользователя —
        // имитация нажатия Alt снимает это ограничение (тем же приёмом поднимает окно плавающий круг).
        keybd_event(0x12, 0, 0, UIntPtr.Zero);
        keybd_event(0x12, 0, 2, UIntPtr.Zero);
        SetForegroundWindow(window);
    }

    private static string TitleOf(IntPtr window)
    {
        var buffer = new StringBuilder(512);
        GetWindowText(window, buffer, buffer.Capacity);
        return buffer.ToString();
    }

    private static void Log(string message)
    {
        try
        {
            lock (LogSync)
            {
                Directory.CreateDirectory(ProjectStore.ConfigDir);
                File.AppendAllText(LogPath, $"{DateTime.Now:yyyy-MM-dd HH:mm:ss} {message}{Environment.NewLine}");
            }
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            // Журнал визуального окна — подсказка для разбора, его сбой не должен ломать клиент.
        }
    }

    private delegate bool EnumWindowsProc(IntPtr window, IntPtr parameter);

    [DllImport("user32.dll", CharSet = CharSet.Unicode, EntryPoint = "FindWindowW")]
    private static extern IntPtr FindWindow(string? className, string? windowName);

    [DllImport("user32.dll")]
    private static extern bool EnumWindows(EnumWindowsProc callback, IntPtr parameter);

    [DllImport("user32.dll", CharSet = CharSet.Unicode, EntryPoint = "GetWindowTextW")]
    private static extern int GetWindowText(IntPtr window, StringBuilder text, int maxCount);

    [DllImport("user32.dll")]
    private static extern bool IsWindow(IntPtr window);

    [DllImport("user32.dll")]
    private static extern bool IsWindowVisible(IntPtr window);

    [DllImport("user32.dll")]
    private static extern bool IsIconic(IntPtr window);

    [DllImport("user32.dll")]
    private static extern bool ShowWindow(IntPtr window, int command);

    [DllImport("user32.dll")]
    private static extern bool SetForegroundWindow(IntPtr window);

    [DllImport("user32.dll")]
    private static extern IntPtr GetForegroundWindow();

    private const uint GaRoot = 2;

    [DllImport("kernel32.dll")]
    private static extern IntPtr GetConsoleWindow();



    [DllImport("user32.dll")]
    private static extern IntPtr GetAncestor(IntPtr window, uint flags);

    [DllImport("user32.dll")]
    private static extern uint GetWindowThreadProcessId(IntPtr window, out uint processId);

    [DllImport("user32.dll")]
    private static extern bool PostMessage(IntPtr window, uint message, IntPtr wParam, IntPtr lParam);

    [DllImport("user32.dll")]
    private static extern void keybd_event(byte virtualKey, byte scanCode, uint flags, UIntPtr extraInfo);

    [DllImport("user32.dll")]
    private static extern bool RegisterHotKey(IntPtr window, int id, uint modifiers, uint virtualKey);

    [DllImport("user32.dll")]
    private static extern bool UnregisterHotKey(IntPtr window, int id);

    [DllImport("user32.dll")]
    private static extern int GetMessage(out Message message, IntPtr window, uint messageFilterMin, uint messageFilterMax);

    [DllImport("user32.dll")]
    private static extern bool PeekMessage(out Message message, IntPtr window, uint messageFilterMin, uint messageFilterMax, uint remove);

    [StructLayout(LayoutKind.Sequential)]
    private struct Message
    {
        public IntPtr hwnd;
        public uint message;
        public IntPtr wParam;
        public IntPtr lParam;
        public uint time;
        public int pointX;
        public int pointY;
    }
}
