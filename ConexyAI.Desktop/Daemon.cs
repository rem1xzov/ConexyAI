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
        };

        using var server = new ServerClient(config.ServerUrl, key);
        var device = new DeviceTools(daemon: true, console: null, Log, server.GetGitHubTokenAsync);
        // LOCAL_MCP: Gmail, почта и локальные MCP — и в фоне: агент с сайта видит их, подтверждения идут на сайт.
        await using var local = new Mcp.LocalTools(device.Approver);
        foreach (var line in await local.StartAsync(cts.Token))
            Log(line);
        device.Local = local;
        Log($"Локальные инструменты: {local.WantedToolCount} (Google: {(local.Google.Connected ? "подключён" : "нет")}, почта: {(local.Mail.Connected ? "подключена" : "нет")})");
        Log($"Демон запущен (v{Ui.Version}), сервер {server.BaseUrl}, проектов: {device.Projects.Projects.Count}. Журнал: {LogPath}");
        // FLOAT_BUBBLE: чёрный круг с логотипом поверх всех окон — открыть Conexy и бросить файлы.
        if (ClientConfig.LoadBubbleEnabled())
            Bubble.Show();
        // CURSOR_REMOVED: кастомные курсоры агентов отключены; Start лишь возвращает системный курсор,
        // если прошлая версия клиента оставила его скрытым.
        CursorOverlay.Start();
        AppDomain.CurrentDomain.ProcessExit += (_, _) => Bubble.Hide();
        // BUBBLE_KEEPALIVE: круг закрывается вместе с окном клиента — у демона он должен вернуться сам,
        // а не через минуту при следующей регистрации.
        _ = Task.Run(async () =>
        {
            while (!cts.IsCancellationRequested)
            {
                if (ClientConfig.LoadBubbleEnabled())
                    Bubble.Show();
                try { await Task.Delay(TimeSpan.FromSeconds(10), cts.Token); }
                catch (OperationCanceledException) { break; }
            }
        });
        // TRAY_QUIT: «Закрыть Conexy» в трее останавливает и демон, иначе он снова вернёт круг.
        Bubble.ListenForQuit(() =>
        {
            try { cts.Cancel(); }
            catch (ObjectDisposedException) { }
        });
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
                    await Task.WhenAny(session.Closed, Task.Delay(TimeSpan.FromSeconds(60), cts.Token));
                    if (cts.IsCancellationRequested || session.Closed.IsCompleted)
                        break;
                    try { await session.RegisterAsync(); }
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
        Log("Демон остановлен.");
        return 0;
    }

    /// <summary>UPDATE_TAKES_EFFECT: версия запущенного демона — по ней клиент понимает, что демон устарел.</summary>
    public static string VersionMarkerPath => Path.Combine(ProjectStore.ConfigDir, "daemon.version");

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
