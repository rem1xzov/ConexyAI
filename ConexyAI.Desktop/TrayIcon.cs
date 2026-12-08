using System.Diagnostics;
using System.Runtime.InteropServices;

namespace ConexyAI.Desktop;

// TRAY_ICON: значок ConexyAI в системном трее («скрытые значки») — как был у круглого пузырька.
// Через него можно открыть приложение, включить/выключить островок и ЗАКРЫТЬ клиент вместе с
// демоном (тогда островок гарантированно исчезает). Реализовано на Shell_NotifyIcon без WinForms:
// у проекта нет WindowsDesktop-TFM, а тащить его ради иконки нельзя.
internal static class TrayIcon
{
    private const string MutexName = @"Local\ConexyAI-Tray";
    private const string WindowClass = "ConexyTrayWindow";
    private const int WmTray = 0x8000 + 1;
    private const int WmClose = 0x0010;
    private const int WmDestroy = 0x0002;
    private const int WmNull = 0x0000;
    private const int WmContextMenu = 0x007B;
    private const int WmLeftButtonUp = 0x0202;
    private const int WmRightButtonUp = 0x0205;
    private const int NifMessage = 0x00000001;
    private const int NifIcon = 0x00000002;
    private const int NifTip = 0x00000004;
    private const int NimAdd = 0;
    private const int NimModify = 1;
    private const int NimDelete = 2;
    private const int NimSetVersion = 4;
    private const int NidVersion = 4;
    private const int MfString = 0x00000000;
    private const int MfSeparator = 0x00000800;
    private const int TpmReturnCmd = 0x0100;
    private const int TpmRightButton = 0x0002;
    private const int IdOpen = 1;
    private const int IdToggleIsland = 2;
    private const int IdQuit = 3;

    private static readonly object Sync = new();
    private static readonly object LogSync = new();
    private static Mutex? _mutex;
    private static Thread? _thread;
    private static IntPtr _hwnd;
    private static IntPtr _icon;
    private static IntPtr _largeIcon;
    private static WndProcDelegate? _wndProc;
    private static Action? _open;
    private static Action? _toggleIsland;
    private static Action? _quit;
    private static Func<bool>? _islandEnabled;
    private static Action<string>? _log;
    private static uint _taskbarCreatedMessage;

    /// <summary>
    /// Ставит значок в трей (один на сессию: второй клиент иконку не дублирует). Безопасно
    /// вызывать несколько раз — повторный вызов ничего не делает.
    /// </summary>
    /// <param name="open">«Открыть Conexy» (поднять приложение).</param>
    /// <param name="toggleIsland">Включить/выключить островок.</param>
    /// <param name="islandEnabled">Текущее состояние островка для текста меню.</param>
    /// <param name="quit">«Закрыть Conexy»: остановить клиент/демон (и островок вместе с ним).</param>
    internal static void Start(Action open, Action toggleIsland, Func<bool> islandEnabled, Action quit,
        Action<string>? log = null)
    {
        if (!OperatingSystem.IsWindows())
            return;

        lock (Sync)
        {
            if (_thread is { IsAlive: true })
                return;

            try
            {
                _mutex = new Mutex(initiallyOwned: false, MutexName);
                var owned = false;
                try
                {
                    owned = _mutex.WaitOne(0);
                }
                catch (AbandonedMutexException)
                {
                    owned = true;
                }

                if (!owned)
                {
                    _mutex.Dispose();
                    _mutex = null;
                    return; // значок уже поставил другой процесс клиента
                }
            }
            catch (Exception ex) when (ex is UnauthorizedAccessException or IOException or NotSupportedException)
            {
                // Без мьютекса значок всё равно поставим: хуже дубль, чем вообще ничего.
            }

            _open = open;
            _toggleIsland = toggleIsland;
            _quit = quit;
            _islandEnabled = islandEnabled;
            _log = log;
            _thread = new Thread(TrayLoop)
            {
                IsBackground = true,
                Name = "conexy-tray",
            };
            _thread.SetApartmentState(ApartmentState.STA);
            _thread.Start();
        }
    }

    /// <summary>Убирает значок и завершает поток трея.</summary>
    internal static void Stop()
    {
        Thread? thread;
        lock (Sync)
        {
            thread = _thread;
            _thread = null;
        }

        if (thread is { IsAlive: true })
        {
            var hwnd = _hwnd;
            if (hwnd != IntPtr.Zero)
                PostMessage(hwnd, WmClose, IntPtr.Zero, IntPtr.Zero);
            try { thread.Join(TimeSpan.FromSeconds(2)); }
            catch (ThreadStateException) { }
        }

        ReleaseMutex();
    }

    /// <summary>Обновляет подсказку/состояние меню после изменения состояния островка.</summary>
    internal static void Refresh()
    {
        var hwnd = _hwnd;
        if (hwnd == IntPtr.Zero)
            return;
        // NIM_MODIFY, а не фальшивое сообщение-клик: иначе Refresh «нажимал» бы значок и открывал окно.
        var data = CreateData();
        Shell_NotifyIconW(NimModify, ref data);
    }

    private static void TrayLoop()
    {
        try
        {
            _wndProc = WndProc;
            var instance = GetModuleHandleW(null);
            var wc = new WndClassEx
            {
                cbSize = (uint)Marshal.SizeOf<WndClassEx>(),
                lpfnWndProc = Marshal.GetFunctionPointerForDelegate(_wndProc),
                hInstance = instance,
                lpszClassName = WindowClass,
            };
            if (RegisterClassExW(ref wc) == 0)
            {
                Log("не удалось зарегистрировать класс трея: " + Marshal.GetLastWin32Error());
                return;
            }

            _hwnd = CreateWindowExW(0x00000080 /*WS_EX_TOOLWINDOW*/, WindowClass, "ConexyAI",
                unchecked((int)0x80000000) /*WS_POPUP*/, 0, 0, 0, 0, IntPtr.Zero, IntPtr.Zero, instance, IntPtr.Zero);
            if (_hwnd == IntPtr.Zero)
            {
                Log("не удалось создать окно трея: " + Marshal.GetLastWin32Error());
                return;
            }

            _taskbarCreatedMessage = RegisterWindowMessageW("TaskbarCreated");
            ExtractIcon(exePath: Environment.ProcessPath);
            AddIcon();
            Log("значок в трее добавлен");

            while (GetMessageW(out var message, IntPtr.Zero, 0, 0) > 0)
            {
                TranslateMessage(ref message);
                DispatchMessageW(ref message);
            }
        }
        catch (Exception ex)
        {
            Log("трей упал: " + ex.GetType().Name + ": " + ex.Message);
        }
        finally
        {
            RemoveIcon();
            if (_hwnd != IntPtr.Zero && IsWindow(_hwnd))
                DestroyWindow(_hwnd);
            _hwnd = IntPtr.Zero;
        }
    }

    private static IntPtr WndProc(IntPtr hwnd, uint message, IntPtr wParam, IntPtr lParam)
    {
        // Проводник перезапустился (Explorer.exe упал/обновился) — значок надо добавить заново.
        if (_taskbarCreatedMessage != 0 && message == _taskbarCreatedMessage)
        {
            AddIcon();
            return IntPtr.Zero;
        }

        switch (message)
        {
            case WmTray:
            {
                var mouse = lParam.ToInt32() & 0xFFFF;
                if (mouse is WmLeftButtonUp or 0x0400 /*NIN_SELECT*/ or 0x0401 /*NIN_KEYSELECT*/)
                    Invoke(_open);
                else if (mouse is WmRightButtonUp or WmContextMenu)
                    ShowMenu(hwnd);
                return IntPtr.Zero;
            }
            case WmClose:
                RemoveIcon();
                DestroyWindow(hwnd);
                return IntPtr.Zero;
            // NOTIFYICON_VERSION_4: контекстное меню приходит САМИМ сообщением WM_CONTEXTMENU
            // (а не через lParam коллбека), поэтому обрабатываем его отдельно.
            case WmContextMenu:
                ShowMenu(hwnd);
                return IntPtr.Zero;
            case WmDestroy:
                PostQuitMessage(0);
                return IntPtr.Zero;
        }

        return DefWindowProcW(hwnd, message, wParam, lParam);
    }

    private static void ShowMenu(IntPtr hwnd)
    {
        var enabled = _islandEnabled?.Invoke() ?? false;
        var menu = CreatePopupMenu();
        if (menu == IntPtr.Zero)
            return;
        try
        {
            AppendMenuW(menu, MfString, (IntPtr)IdOpen, "Открыть Conexy");
            AppendMenuW(menu, MfString, (IntPtr)IdToggleIsland,
                enabled ? "Выключить островок" : "Включить островок");
            AppendMenuW(menu, MfSeparator, IntPtr.Zero, null!);
            AppendMenuW(menu, MfString, (IntPtr)IdQuit, "Закрыть Conexy");

            GetCursorPos(out var cursor);
            // Меню в трее закрывается по клику мимо, только если окно-владелец на переднем плане.
            SetForegroundWindow(hwnd);
            var command = TrackPopupMenu(menu,
                TpmReturnCmd | TpmRightButton, cursor.X, cursor.Y, 0, hwnd, IntPtr.Zero);
            PostMessage(hwnd, WmNull, IntPtr.Zero, IntPtr.Zero);

            switch (command)
            {
                case IdOpen:
                    Invoke(_open);
                    break;
                case IdToggleIsland:
                    Invoke(_toggleIsland);
                    break;
                case IdQuit:
                    Invoke(_quit);
                    break;
            }
        }
        finally
        {
            DestroyMenu(menu);
        }
    }

    private static void Invoke(Action? action)
    {
        if (action is null)
            return;
        try
        {
            action();
        }
        catch (Exception ex)
        {
            Log("действие из трея упало: " + ex.GetType().Name + ": " + ex.Message);
        }
    }

    private static void AddIcon()
    {
        if (_hwnd == IntPtr.Zero)
            return;
        var data = CreateData();
        Shell_NotifyIconW(NimAdd, ref data);
        var version = (uint)NidVersion;
        data.uTimeoutOrVersion = version;
        data.uFlags = 0;
        Shell_NotifyIconW(NimSetVersion, ref data);
    }

    private static void RemoveIcon()
    {
        if (_hwnd == IntPtr.Zero)
            return;
        var data = CreateData();
        Shell_NotifyIconW(NimDelete, ref data);
        DestroyIconHandles();
    }

    private static NotifyIconData CreateData()
    {
        var enabled = _islandEnabled?.Invoke() ?? false;
        return new NotifyIconData
        {
            cbSize = (uint)Marshal.SizeOf<NotifyIconData>(),
            hWnd = _hwnd,
            uID = 1,
            uFlags = NifMessage | NifIcon | NifTip,
            uCallbackMessage = WmTray,
            hIcon = _icon,
            szTip = "ConexyAI — агент на ПК" + (enabled ? " · островок включён" : " · островок выключен"),
        };
    }

    private static void ExtractIcon(string? exePath)
    {
        if (!string.IsNullOrEmpty(exePath) && File.Exists(exePath))
        {
            try
            {
                var count = ExtractIconExW(exePath, 0, out var large, out var small, 1);
                if (count > 0)
                {
                    _largeIcon = large;
                    _icon = small != IntPtr.Zero ? small : large;
                    return;
                }
            }
            catch (Exception ex) when (ex is DllNotFoundException or EntryPointNotFoundException)
            {
                // Возьмём стандартную иконку ниже.
            }
        }

        _icon = LoadIconW(IntPtr.Zero, (IntPtr)32512 /*IDI_APPLICATION*/);
    }

    private static void DestroyIconHandles()
    {
        if (_icon != IntPtr.Zero)
            DestroyIcon(_icon);
        if (_largeIcon != IntPtr.Zero && _largeIcon != _icon)
            DestroyIcon(_largeIcon);
        _icon = IntPtr.Zero;
        _largeIcon = IntPtr.Zero;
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
        catch (ApplicationException) { }
        finally { mutex.Dispose(); }
    }

    private static void Log(string message)
    {
        try
        {
            var log = _log;
            if (log is not null)
            {
                log(message);
                return;
            }

            lock (LogSync)
            {
                File.AppendAllText(Path.Combine(ProjectStore.ConfigDir, "tray.log"),
                    DateTime.Now.ToString("yyyy-MM-dd HH:mm:ss", System.Globalization.CultureInfo.InvariantCulture) +
                    " " + message + Environment.NewLine);
            }
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            // Журнал не является чем-то критичным.
        }
    }

    // ── Win32 ───────────────────────────────────────────────────────────────

    private delegate IntPtr WndProcDelegate(IntPtr hwnd, uint message, IntPtr wParam, IntPtr lParam);

    [StructLayout(LayoutKind.Sequential, CharSet = CharSet.Unicode)]
    private struct WndClassEx
    {
        public uint cbSize;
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
        public IntPtr hIconSm;
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct Msg
    {
        public IntPtr hwnd;
        public uint message;
        public IntPtr wParam;
        public IntPtr lParam;
        public uint time;
        public int ptX;
        public int ptY;
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct Point
    {
        public int X;
        public int Y;
    }

    [StructLayout(LayoutKind.Sequential, CharSet = CharSet.Unicode)]
    private struct NotifyIconData
    {
        public uint cbSize;
        public IntPtr hWnd;
        public uint uID;
        public uint uFlags;
        public int uCallbackMessage;
        public IntPtr hIcon;
        [MarshalAs(UnmanagedType.ByValTStr, SizeConst = 128)]
        public string szTip;
        public uint dwState;
        public uint dwStateMask;
        [MarshalAs(UnmanagedType.ByValTStr, SizeConst = 256)]
        public string szInfo;
        public uint uTimeoutOrVersion;
        [MarshalAs(UnmanagedType.ByValTStr, SizeConst = 64)]
        public string szInfoTitle;
        public uint dwInfoFlags;
        public Guid guidItem;
        public IntPtr hBalloonIcon;
    }

    [DllImport("user32.dll", CharSet = CharSet.Unicode, SetLastError = true)]
    private static extern ushort RegisterClassExW(ref WndClassEx wc);

    [DllImport("user32.dll", CharSet = CharSet.Unicode, SetLastError = true)]
    private static extern IntPtr CreateWindowExW(int exStyle, string className, string windowName, int style,
        int x, int y, int width, int height, IntPtr parent, IntPtr menu, IntPtr instance, IntPtr param);

    [DllImport("user32.dll", SetLastError = true)]
    private static extern bool DestroyWindow(IntPtr hwnd);

    [DllImport("user32.dll")]
    private static extern bool IsWindow(IntPtr hwnd);

    [DllImport("user32.dll")]
    private static extern IntPtr DefWindowProcW(IntPtr hwnd, uint message, IntPtr wParam, IntPtr lParam);

    [DllImport("user32.dll")]
    private static extern int GetMessageW(out Msg message, IntPtr hwnd, uint filterMin, uint filterMax);

    [DllImport("user32.dll")]
    private static extern bool TranslateMessage(ref Msg message);

    [DllImport("user32.dll")]
    private static extern IntPtr DispatchMessageW(ref Msg message);

    [DllImport("user32.dll")]
    private static extern void PostQuitMessage(int code);

    [DllImport("user32.dll", EntryPoint = "PostMessageW")]
    private static extern bool PostMessage(IntPtr hwnd, int message, IntPtr wParam, IntPtr lParam);

    [DllImport("user32.dll")]
    private static extern bool SetForegroundWindow(IntPtr hwnd);

    [DllImport("user32.dll")]
    private static extern bool GetCursorPos(out Point point);

    [DllImport("user32.dll", CharSet = CharSet.Unicode)]
    private static extern uint RegisterWindowMessageW(string name);

    [DllImport("kernel32.dll", CharSet = CharSet.Unicode)]
    private static extern IntPtr GetModuleHandleW(string? name);

    [DllImport("shell32.dll", CharSet = CharSet.Unicode)]
    private static extern bool Shell_NotifyIconW(int message, ref NotifyIconData data);

    [DllImport("shell32.dll", CharSet = CharSet.Unicode)]
    private static extern uint ExtractIconExW(string file, int index, out IntPtr large, out IntPtr small, uint count);

    [DllImport("user32.dll")]
    private static extern IntPtr LoadIconW(IntPtr instance, IntPtr name);

    [DllImport("user32.dll")]
    private static extern bool DestroyIcon(IntPtr icon);

    [DllImport("user32.dll")]
    private static extern IntPtr CreatePopupMenu();

    [DllImport("user32.dll", CharSet = CharSet.Unicode)]
    private static extern bool AppendMenuW(IntPtr menu, int flags, IntPtr id, string? text);

    [DllImport("user32.dll")]
    private static extern int TrackPopupMenu(IntPtr menu, int flags, int x, int y, int reserved, IntPtr hwnd,
        IntPtr rect);

    [DllImport("user32.dll")]
    private static extern bool DestroyMenu(IntPtr menu);
}
