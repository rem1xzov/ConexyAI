using System.Diagnostics;
using System.Runtime.InteropServices;

namespace ConexyAI.Desktop;

// WEB_DEVICE: добавлено 2026-10-18
/// <summary>
/// `conexy daemon`: фоновое подключение без консоли. Регистрирует ПК и проекты, не входит ни в какой чат и
/// выполняет задачи с сайта, пока его не остановят. Подтверждения и вопросы — на сайте.
/// </summary>
public static class Daemon
{
    private const string MutexName = "Global\\ConexyAI.Daemon";
    // Сигнал остановки: у фонового демона нет консоли, Ctrl+C ему не отправить.
    private const string StopEventName = "Global\\ConexyAI.Daemon.Stop";
    private const string RunKey = @"Software\Microsoft\Windows\CurrentVersion\Run";
    private const string RunValue = "ConexyAI";
    private const long MaxLogBytes = 5L * 1024 * 1024;

    private static readonly object LogSync = new();
    private static bool _console = true;

    public static string LogPath => Path.Combine(ProjectStore.ConfigDir, "daemon.log");

    [DllImport("kernel32.dll")]
    private static extern bool FreeConsole();

    /// <summary>Запущен ли демон (именованный мьютекс занят другим процессом).</summary>
    public static bool IsRunning()
    {
        try
        {
            if (Mutex.TryOpenExisting(MutexName, out var existing))
            {
                existing.Dispose();
                return true;
            }
        }
        catch (Exception ex) when (ex is UnauthorizedAccessException or IOException) { return true; }
        return false;
    }

    public static void Log(string message)
    {
        // DAEMON_LOG_MASK: журнал читается любым процессом пользователя — токены из команд/ответов не пишем.
        var line = $"{DateTime.Now:yyyy-MM-dd HH:mm:ss} {Tools.SecretMask.Mask(message)}";
        lock (LogSync)
        {
            try
            {
                Directory.CreateDirectory(ProjectStore.ConfigDir);
                if (File.Exists(LogPath) && new FileInfo(LogPath).Length > MaxLogBytes)
                    File.WriteAllText(LogPath, string.Empty);
                File.AppendAllText(LogPath, line + Environment.NewLine);
                if (!OperatingSystem.IsWindows())
                    File.SetUnixFileMode(LogPath, UnixFileMode.UserRead | UnixFileMode.UserWrite);
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException) { }
            if (_console)
            {
                try { Console.WriteLine(line); }
                catch (IOException) { _console = false; }
            }
        }
    }

    public static async Task<int> RunAsync(string[] args)
    {
        if (args.Contains("--install"))
            return Install();
        if (args.Contains("--uninstall"))
            return Uninstall();

        if (args.Contains("--background"))
        {
            _console = false;
            if (OperatingSystem.IsWindows())
                FreeConsole();
            Console.SetOut(TextWriter.Null);
            Console.SetError(TextWriter.Null);
        }

        using var mutex = new Mutex(initiallyOwned: true, MutexName, out var createdNew);
        if (!createdNew)
        {
            Console.Error.WriteLine("Демон ConexyAI уже запущен на этом ПК.");
            return 1;
        }

        var config = ClientConfig.Load();
        var key = config.GetKey();
        if (string.IsNullOrWhiteSpace(config.ServerUrl) || string.IsNullOrWhiteSpace(key))
        {
            Log("Нет ключа: сначала выполните conexy login.");
            return 2;
        }

        using var cts = new CancellationTokenSource();
        // Именованные события есть только в Windows; на Linux/macOS демоном управляет systemd/launchd.
        using var stopEvent = OperatingSystem.IsWindows() ? new EventWaitHandle(false, EventResetMode.AutoReset, StopEventName) : null;
        var stopWait = stopEvent is null ? null : ThreadPool.RegisterWaitForSingleObject(stopEvent, (_, _) =>
        {
            try { cts.Cancel(); }
            catch (ObjectDisposedException) { }
        }, null, Timeout.Infinite, executeOnlyOnce: true);
        Console.CancelKeyPress += (_, e) =>
        {
            e.Cancel = true;
            cts.Cancel();
        };
        AppDomain.CurrentDomain.ProcessExit += (_, _) =>
        {
            try { cts.Cancel(); }
            catch (ObjectDisposedException) { }
            // ISLAND_WINDOW: окно-компаньон не должно остаться сиротой после выхода демона.
            TrayIcon.Stop();
            IslandWindow.Stop();
        };

        using var server = new ServerClient(config.ServerUrl, key);
        // ISLAND_SURVIVE: значок в трее и островок — фоновая часть приложения, поэтому они поднимаются
        // сразу и принадлежат демону. Закрытие окна клиента крестиком больше не завершает приложение:
        // островок остаётся на экране, значок — в трее; полный выход — только из меню трея.
        // Визуальный десктоп при старте демона не открывается: островок не зависит от него.
        Action quitApp = () =>
        {
            try { cts.Cancel(); }
            catch (ObjectDisposedException) { }
        };
        // ISLAND_ARTIFACT: «Открыть» у артефакта — визуальный десктоп на нужном чате/артефакте.
        Action<string, string> openArtifact = (chatId, artifactId) => OpenArtifact(server, chatId, artifactId);
        // TRAY_ICON: значок в трее (как у круглого пузырька): открыть Conexy, включить/выключить
        // островок, «Закрыть Conexy» — останавливает демон вместе с островком.
        TrayIcon.Start(
            open: () => OpenClientWindow(server),
            toggleIsland: () => ToggleIsland(server, cts),
            islandEnabled: ClientConfig.LoadIslandEnabled,
            quit: quitApp,
            log: Log);
        // ISLAND_WINDOW: островок-компаньон — отдельное окно демона поверх всех приложений по центру
        // сверху (как раньше круглый пузырёк). Живёт, пока работает демон; /island off выключает.
        IslandWindow.Start(server, cts.Token, quit: quitApp, openDesktop: () => _ = VisualDesktop.OpenAsync(server), openArtifact: openArtifact);
        // ISLAND_HANDOFF: окно клиента могли закрыть прямо во время старта — островок ещё числится за
        // умирающим процессом. Дожимаем владение в фоне, чтобы островок не исчез с экрана.
        _ = Task.Run(async () =>
        {
            for (var attempt = 0; attempt < 20 && !cts.IsCancellationRequested; attempt++)
            {
                if (IslandWindow.IsRunning || !ClientConfig.LoadIslandEnabled())
                    return;
                try { await Task.Delay(TimeSpan.FromSeconds(2), cts.Token); }
                catch (OperationCanceledException) { return; }
                if (!cts.IsCancellationRequested && !IslandWindow.IsRunning && ClientConfig.LoadIslandEnabled())
                    IslandWindow.Start(server, cts.Token, quit: quitApp, openDesktop: () => _ = VisualDesktop.OpenAsync(server), openArtifact: openArtifact);
            }
        });
        var device = new DeviceTools(daemon: true, console: null, Log, server.GetGitHubTokenAsync);
        // LOCAL_MCP: Gmail, почта и локальные MCP — и в фоне: агент с сайта видит их, подтверждения идут на сайт.
        await using var local = new Mcp.LocalTools(device.Approver);
        foreach (var line in await local.StartAsync(cts.Token))
            Log(line);
        device.Local = local;
        Log($"Локальные инструменты: {local.WantedToolCount} (Google: {(local.Google.Connected ? "подключён" : "нет")}, почта: {(local.Mail.Connected ? "подключена" : "нет")})");
        Log($"Демон запущен (v{Ui.Version}), сервер {server.BaseUrl}, проектов: {device.Projects.Projects.Count}. Журнал: {LogPath}");
        // Восстановление после аварии. Сам оверлей включается при работе с экраном.
        CursorOverlay.Start();
        // UPDATE_TAKES_EFFECT: демон держит старый exe в памяти — после обновления новый клиент просит его перезапустить.
        WriteVersionMarker();
        if (device.Projects.Projects.Count == 0)
            Log("Проекты не настроены: conexy projects add <папка>");
        // REMOTE_APPROVAL_POLICY: видно, что именно сайт может одобрить удалённо.
        Log(ClientConfig.LoadRemoteApprovalLevel() == ClientConfig.RemoteLevelFull
            ? "Удалённые подтверждения: full (установка, письма, MCP и команды вне проекта разрешаются с сайта). Вернуть: conexy remote safe"
            : "Удалённые подтверждения: safe (установка, письма, MCP и команды вне проекта с сайта отклоняются). Разрешить: conexy remote full");

        var delay = TimeSpan.FromSeconds(2);
        while (!cts.IsCancellationRequested)
        {
            await using var session = new AgentSession(server, null, null, device) { Local = local, Log = Log, DaemonMode = true };
            try
            {
                await session.ConnectAsync(cts.Token);
                Log("Подключено.");
                delay = TimeSpan.FromSeconds(2);
                // Повторная регистрация раз в минуту: на сервере побеждает последняя, и после выхода из
                // интерактивного сеанса задачи с сайта снова идут сюда.
                while (!cts.IsCancellationRequested && !session.Closed.IsCompleted)
                {
                    for (var tick = 0; tick < 30 && !session.Closed.IsCompleted && !cts.IsCancellationRequested; tick++)
                    {
                        await Task.WhenAny(session.Closed, Task.Delay(TimeSpan.FromSeconds(2), cts.Token));
                        if (local.ConnectionsChanged) break;
                    }
                    if (cts.IsCancellationRequested || session.Closed.IsCompleted)
                        break;
                    try
                    {
                        if (local.ConnectionsChanged) await local.RefreshConnectionsAsync(cts.Token);
                        await session.RegisterAsync();
                    }
                    catch (Exception ex) when (ex is not OperationCanceledException) { /* переподключение само зарегистрирует */ }
                    // FLOAT_BUBBLE: круг мог закрыться вместе с окном клиента — возвращаем его.
                }
                if (!cts.IsCancellationRequested)
                    Log("Соединение закрыто, переподключаюсь…");
            }
            catch (OperationCanceledException) when (cts.IsCancellationRequested)
            {
                break;
            }
            catch (Exception ex)
            {
                Log($"Не удалось подключиться: {ex.Message}. Повтор через {delay.TotalSeconds:0} с");
                try { await Task.Delay(delay, cts.Token); }
                catch (OperationCanceledException) { break; }
                delay = TimeSpan.FromSeconds(Math.Min(60, delay.TotalSeconds * 2));
            }
        }

        stopWait?.Unregister(null);
        TrayIcon.Stop();
        IslandWindow.Stop();
        Log("Демон остановлен.");
        return 0;
    }

    /// <summary>UPDATE_TAKES_EFFECT: версия запущенного демона — по ней клиент понимает, что демон устарел.</summary>
    public static string VersionMarkerPath => Path.Combine(ProjectStore.ConfigDir, "daemon.version");

    /// <summary>TRAY_ICON: «Открыть Conexy» — поднять консоль клиента, если она есть, иначе визуальный десктоп.</summary>
    private static void OpenClientWindow(ServerClient server)
    {
        var console = ClientWindow.FindOwnWindow();
        if (console != IntPtr.Zero)
        {
            ClientWindow.Raise(console);
            return;
        }

        _ = VisualDesktop.OpenAsync(server);
    }

    /// <summary>TRAY_ICON: включить/выключить островок из меню значка, не останавливая демон.</summary>
    private static void ToggleIsland(ServerClient server, CancellationTokenSource cts)
    {
        var enabled = !ClientConfig.LoadIslandEnabled();
        ClientConfig.SaveIslandEnabled(enabled);
        if (enabled)
        {
            IslandWindow.Start(server, cts.Token, quit: () =>
            {
                try { cts.Cancel(); }
                catch (ObjectDisposedException) { }
            }, openDesktop: () => _ = VisualDesktop.OpenAsync(server),
            openArtifact: (chatId, artifactId) => OpenArtifact(server, chatId, artifactId));
        }
        else
        {
            IslandWindow.Stop();
        }

        TrayIcon.Refresh();
    }

    /// <summary>ISLAND_ARTIFACT: открывает визуальный десктоп на конкретном чате/артефакте
    /// (параметры читает фронт по ?chat=...&artifact=...).</summary>
    private static void OpenArtifact(ServerClient server, string chatId, string artifactId) =>
        _ = VisualDesktop.OpenAsync(server, extraQuery:
            "chat=" + Uri.EscapeDataString(chatId) + "&artifact=" + Uri.EscapeDataString(artifactId));

    private static void WriteVersionMarker()
    {
        try
        {
            Directory.CreateDirectory(ProjectStore.ConfigDir);
            File.WriteAllText(VersionMarkerPath, Ui.Version);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException) { }
    }

    /// <summary>
    /// UPDATE_TAKES_EFFECT: после `/update` файл на диске новый, а процесс демона — старый, поэтому новые
    /// возможности (круг, вход в Telegram, управление ПК) не работали до перезагрузки. Перезапускаем его.
    /// </summary>
    public static void RestartIfStale()
    {
        try
        {
            if (!IsRunning())
                return;
            // Маркера нет — демон запущен сборкой, которая его ещё не писала (старая версия).
            var running = File.Exists(VersionMarkerPath) ? File.ReadAllText(VersionMarkerPath).Trim() : string.Empty;
            if (running.Length > 0 && running == Ui.Version)
                return;
            var autostart = AutostartEnabled();
            Stop();
            if (autostart)
            {
                Install();
                Ui.Info($"Демон обновлён до v{Ui.Version} и запущен заново.");
            }
            else
            {
                Ui.Info($"Демон (v{running}) остановлен: он работал на старой версии. Включите заново: /daemon on");
            }
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or FormatException)
        {
            // Не повод мешать запуску.
        }
    }

    /// <summary>Останавливает запущенный демон и ждёт до 5 секунд. True — демона больше нет.</summary>
    public static bool Stop()
    {
        if (!IsRunning())
            return true;
        if (!OperatingSystem.IsWindows())
            return false;
        try
        {
            if (!EventWaitHandle.TryOpenExisting(StopEventName, out var stop))
                return false;
            using (stop)
                stop.Set();
        }
        catch (Exception ex) when (ex is UnauthorizedAccessException or IOException) { return false; }
        for (var i = 0; i < 50 && IsRunning(); i++)
            Thread.Sleep(100);
        return !IsRunning();
    }

    /// <summary>
    /// ISLAND_SURVIVE: поднимает фоновую часть приложения (демона), если её нет. Клиент вызывает это
    /// при старте, чтобы трей и островок принадлежали демону и пережили закрытие окна клиента.
    /// </summary>
    public static bool EnsureRunning()
    {
        if (IsRunning())
            return true;
        if (!OperatingSystem.IsWindows())
            return false;
        try
        {
            Process.Start(new ProcessStartInfo(Environment.ProcessPath!, "daemon --background")
            {
                UseShellExecute = false,
                CreateNoWindow = true,
            });
        }
        catch (Exception ex) when (ex is System.ComponentModel.Win32Exception or InvalidOperationException or IOException)
        {
            return false;
        }
        for (var attempt = 0; attempt < 100 && !IsRunning(); attempt++)
            Thread.Sleep(100);
        return IsRunning();
    }

    /// <summary>Включён ли автозапуск при входе в Windows.</summary>
    public static bool AutostartEnabled()
    {
        if (!OperatingSystem.IsWindows())
            return false;
        using var key = Microsoft.Win32.Registry.CurrentUser.OpenSubKey(RunKey);
        return key?.GetValue(RunValue) is string;
    }

    private static string StartCommand =>
        $"\"{Environment.ProcessPath}\" daemon --background";

    public static int Install()
    {
        if (!OperatingSystem.IsWindows())
        {
            PrintUnixInstructions();
            return 0;
        }
        using (var key = Microsoft.Win32.Registry.CurrentUser.CreateSubKey(RunKey))
            key.SetValue(RunValue, StartCommand);
        Console.WriteLine($"Автозапуск включён: демон стартует при входе в Windows.\n  {StartCommand}");
        if (!IsRunning())
        {
            Process.Start(new ProcessStartInfo(Environment.ProcessPath!, "daemon --background") { UseShellExecute = false, CreateNoWindow = true });
            Console.WriteLine("Демон запущен в фоне. Журнал: " + LogPath);
        }
        return 0;
    }

    public static int Uninstall()
    {
        if (!OperatingSystem.IsWindows())
        {
            Console.WriteLine("Отключите автозапуск: systemctl --user disable --now conexy (Linux) или launchctl unload ~/Library/LaunchAgents/ru.conexyai.daemon.plist (macOS).");
            return 0;
        }
        using (var key = Microsoft.Win32.Registry.CurrentUser.OpenSubKey(RunKey, writable: true))
            key?.DeleteValue(RunValue, throwOnMissingValue: false);
        Console.WriteLine("Автозапуск отключён." + (Stop() ? " Демон остановлен." : " Демон не ответил — завершите процесс conexy в диспетчере задач."));
        return 0;
    }

    private static void PrintUnixInstructions()
    {
        var exe = Environment.ProcessPath;
        if (OperatingSystem.IsMacOS())
        {
            Console.WriteLine($"""
                Автозапуск на macOS (launchd): создайте ~/Library/LaunchAgents/ru.conexyai.daemon.plist

                <?xml version="1.0" encoding="UTF-8"?>
                <!DOCTYPE plist PUBLIC "-//Apple//DTD PLIST 1.0//EN" "http://www.apple.com/DTDs/PropertyList-1.0.dtd">
                <plist version="1.0"><dict>
                  <key>Label</key><string>ru.conexyai.daemon</string>
                  <key>ProgramArguments</key><array><string>{exe}</string><string>daemon</string></array>
                  <key>RunAtLoad</key><true/>
                  <key>KeepAlive</key><true/>
                </dict></plist>

                и выполните: launchctl load ~/Library/LaunchAgents/ru.conexyai.daemon.plist
                """);
            return;
        }
        Console.WriteLine($"""
            Автозапуск на Linux (systemd, пользовательский сервис): создайте ~/.config/systemd/user/conexy.service

            [Unit]
            Description=ConexyAI daemon
            After=network-online.target

            [Service]
            ExecStart={exe} daemon
            Restart=always
            RestartSec=10

            [Install]
            WantedBy=default.target

            и выполните: systemctl --user daemon-reload && systemctl --user enable --now conexy
            """);
    }
}
