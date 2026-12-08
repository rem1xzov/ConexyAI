using System.Runtime.InteropServices;
using System.Text;

namespace ConexyAI.Desktop;

/// <summary>
/// ISLAND: поиск и подъём окна клиента (консоль или визуальный десктоп). Раньше этим занимался
/// круглый пузырёк-сайдкар; теперь компаньон — островок в окне визуального десктопа, а оконные
/// helpers нужны клиенту для значков внимания, захвата окна и проверки «клиент на переднем плане».
/// </summary>
public static class ClientWindow
{
    /// <summary>Заголовок окна клиента: по нему клиент находит своё окно и поднимает его.</summary>
    public const string WindowTitle = "Conexy";

    private delegate bool EnumProc(IntPtr hwnd, IntPtr lParam);

    [DllImport("user32.dll")] private static extern bool EnumWindows(EnumProc callback, IntPtr lParam);
    [DllImport("user32.dll", CharSet = CharSet.Unicode, EntryPoint = "GetWindowTextW")]
    private static extern int GetWindowText(IntPtr hwnd, StringBuilder text, int maxCount);
    [DllImport("user32.dll")] private static extern bool IsWindowVisible(IntPtr hwnd);
    [DllImport("user32.dll")] private static extern bool IsIconic(IntPtr hwnd);
    [DllImport("user32.dll")] private static extern bool ShowWindow(IntPtr hwnd, int cmd);
    [DllImport("user32.dll")] private static extern bool SetForegroundWindow(IntPtr hwnd);
    [DllImport("user32.dll")] private static extern IntPtr GetForegroundWindow();
    [DllImport("user32.dll")] private static extern void keybd_event(byte vk, byte scan, uint flags, UIntPtr extra);

    /// <summary>Окно клиента по заголовку: в Windows Terminal GetConsoleWindow — невидимое окно.</summary>
    public static IntPtr FindOwnWindow()
    {
        // IsClientWindowForeground вызывается фоновым потоком Attention.Watch на любой ОС.
        // На macOS/Linux EnumWindows бросает DllNotFoundException — защита обязательна.
        if (!OperatingSystem.IsWindows())
            return IntPtr.Zero;

        var found = IntPtr.Zero;
        EnumWindows((hwnd, _) =>
        {
            if (!IsWindowVisible(hwnd))
                return true;
            var title = WindowText(hwnd);
            if (title.Length == 0)
                return true;
            if (title.Equals(WindowTitle, StringComparison.OrdinalIgnoreCase)
                || title.StartsWith(WindowTitle + " ", StringComparison.OrdinalIgnoreCase)
                || title.StartsWith(WindowTitle + " —", StringComparison.OrdinalIgnoreCase)
                // ISLAND_WINDOW: окно островка — тоже интерфейс клиента: когда оно на переднем плане,
                // «агент закончил» считается увиденным и значок внимания гаснет.
                || title.Equals(IslandWindow.WindowTitle, StringComparison.OrdinalIgnoreCase)
                || title.Contains(" — " + WindowTitle))
            {
                found = hwnd;
                return false;
            }
            return true;
        }, IntPtr.Zero);
        return found;
    }

    /// <summary>Окно клиента сейчас на переднем плане? По этому признаку прячем значок уведомления.</summary>
    public static bool IsClientWindowForeground()
    {
        var own = FindOwnWindow();
        return own != IntPtr.Zero && GetForegroundWindow() == own;
    }

    /// <summary>Поднимает окно клиента (островок/визуальный десктоп попросил показаться).</summary>
    public static void Raise(IntPtr hwnd)
    {
        if (IsIconic(hwnd)) ShowWindow(hwnd, 9);   // SW_RESTORE
        ShowWindow(hwnd, 5);                       // SW_SHOW
        // Windows не даёт фоновому процессу забрать фокус — нажатие Alt снимает этот запрет.
        keybd_event(0x12, 0, 0, UIntPtr.Zero);
        keybd_event(0x12, 0, 0x0002, UIntPtr.Zero);
        SetForegroundWindow(hwnd);
    }

    private static string WindowText(IntPtr hwnd)
    {
        var sb = new StringBuilder(512);
        GetWindowText(hwnd, sb, sb.Capacity);
        return sb.ToString();
    }
}