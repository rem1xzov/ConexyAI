using System.Management;
using System.Runtime.InteropServices;
using NAudio.CoreAudioApi;

namespace ConexyAI.Desktop;

/// <summary>
/// SYSTEM_CONTROL: real PC volume (NAudio / Core Audio) and screen brightness for the island "Пульт".
/// Brightness is resolved through a fallback chain, in order:
///   1. WMI WmiMonitorBrightness / WmiMonitorBrightnessMethods — internal laptop panels;
///   2. DDC/CI via dxva2.dll (Monitor Configuration API) — most external monitors;
///   3. GDI gamma ramp (SetDeviceGammaRamp) — always-available dimming overlay, last value cached.
/// Nothing here throws: unavailable hardware yields -1 / false. Safe to call from a background thread.
/// </summary>
public static class SystemControl
{
    private const uint MonitorDefaultToPrimary = 1;
    private const int GammaRampSize = 256;

    private static readonly TimeSpan WmiTimeout = TimeSpan.FromSeconds(3);

    // Last brightness applied through the gamma-ramp fallback (-1 = gamma fallback never took over).
    // WMI/DDC cannot report a gamma overlay, so GetBrightness() replays this cached value.
    private static volatile int _gammaPercent = -1;

    /// <summary>Volume 0..100, or -1 if unavailable.</summary>
    public static int GetVolume()
    {
        try
        {
            if (!OperatingSystem.IsWindows())
                return -1;

            using var enumerator = new MMDeviceEnumerator();
            using var device = enumerator.GetDefaultAudioEndpoint(DataFlow.Render, Role.Multimedia);
            var scalar = device.AudioEndpointVolume.MasterVolumeLevelScalar;
            return Math.Clamp((int)Math.Round(scalar * 100f), 0, 100);
        }
        catch
        {
            return -1;
        }
    }

    /// <summary>Set volume 0..100. Returns true on success.</summary>
    public static bool SetVolume(int percent)
    {
        try
        {
            if (!OperatingSystem.IsWindows())
                return false;

            var scalar = Math.Clamp(percent, 0, 100) / 100f;
            using var enumerator = new MMDeviceEnumerator();
            using var device = enumerator.GetDefaultAudioEndpoint(DataFlow.Render, Role.Multimedia);
            device.AudioEndpointVolume.MasterVolumeLevelScalar = scalar;
            return true;
        }
        catch
        {
            return false;
        }
    }

    /// <summary>Brightness 0..100, or -1 if unavailable (desktop monitors usually do not expose WMI brightness).</summary>
    public static int GetBrightness()
    {
        try
        {
            if (!OperatingSystem.IsWindows())
                return -1;

            var wmi = TryGetWmiBrightness();
            if (wmi >= 0)
                return wmi;

            var ddc = TryGetDdcBrightness();
            if (ddc >= 0)
                return ddc;

            // Gamma dimming is invisible to WMI/DDC — report the value we applied.
            return _gammaPercent;
        }
        catch
        {
            return -1;
        }
    }

    /// <summary>Set brightness 0..100. Returns true on success.</summary>
    public static bool SetBrightness(int percent)
    {
        try
        {
            if (!OperatingSystem.IsWindows())
                return false;

            var value = Math.Clamp(percent, 0, 100);

            if (TrySetWmiBrightness(value))
                return true;

            if (TrySetDdcBrightness(value))
                return true;

            if (!TrySetGammaBrightness(value))
                return false;

            _gammaPercent = value;
            return true;
        }
        catch
        {
            return false;
        }
    }

    // ---------------------------------------------------------------- WMI (internal panels)

    private static int TryGetWmiBrightness()
    {
        try
        {
            if (!OperatingSystem.IsWindows())
                return -1;

            using var searcher = new ManagementObjectSearcher("root\\WMI", "SELECT * FROM WmiMonitorBrightness",
                new System.Management.EnumerationOptions { Timeout = WmiTimeout });
            using var results = searcher.Get();
            foreach (ManagementObject instance in results)
            {
                using (instance)
                {
                    if (instance["CurrentBrightness"] is { } value)
                        return Math.Clamp(Convert.ToInt32(value), 0, 100);
                }
            }
        }
        catch
        {
            // No WMI brightness on this panel — fall through to DDC/CI.
        }

        return -1;
    }

    private static bool TrySetWmiBrightness(int percent)
    {
        try
        {
            if (!OperatingSystem.IsWindows())
                return false;

            var brightness = (byte)percent;
            using var searcher = new ManagementObjectSearcher("root\\WMI", "SELECT * FROM WmiMonitorBrightnessMethods",
                new System.Management.EnumerationOptions { Timeout = WmiTimeout });
            using var results = searcher.Get();
            foreach (ManagementObject instance in results)
            {
                using (instance)
                {
                    // WmiSetBrightness(Timeout: uint, Brightness: byte)
                    instance.InvokeMethod("WmiSetBrightness", new object[] { (uint)1, brightness });
                    return true;
                }
            }
        }
        catch
        {
            // Fall through to DDC/CI.
        }

        return false;
    }

    // ---------------------------------------------------------------- DDC/CI (external monitors)

    private static int TryGetDdcBrightness()
    {
        var monitors = TryGetPrimaryPhysicalMonitors();
        try
        {
            foreach (var monitor in monitors)
            {
                if (monitor.Handle == IntPtr.Zero)
                    continue;
                if (!GetMonitorBrightness(monitor.Handle, out var min, out var current, out var max))
                    continue;
                if (max <= min)
                    continue;

                var percent = ((long)current - min) * 100.0 / ((long)max - min);
                return Math.Clamp((int)Math.Round(percent), 0, 100);
            }
        }
        catch
        {
            // dxva2/DDC unavailable on this monitor — fall through to gamma.
        }
        finally
        {
            DestroyPhysicalMonitors(monitors);
        }

        return -1;
    }

    private static bool TrySetDdcBrightness(int percent)
    {
        var monitors = TryGetPrimaryPhysicalMonitors();
        try
        {
            var changed = false;
            foreach (var monitor in monitors)
            {
                if (monitor.Handle == IntPtr.Zero)
                    continue;
                if (!GetMonitorBrightness(monitor.Handle, out var min, out _, out var max) || max <= min)
                    continue;

                var value = (uint)Math.Round(min + ((long)max - min) * (percent / 100.0));
                if (SetMonitorBrightness(monitor.Handle, value))
                    changed = true;
            }

            return changed;
        }
        catch
        {
            return false;
        }
        finally
        {
            DestroyPhysicalMonitors(monitors);
        }
    }

    private static PhysicalMonitor[] TryGetPrimaryPhysicalMonitors()
    {
        try
        {
            // dxva2 sometimes returns a zero physical-monitor handle on its very first call in a
            // process (the next call succeeds), so retry once before giving up on DDC/CI.
            for (var attempt = 0; attempt < 2; attempt++)
            {
                var hmonitor = MonitorFromWindow(IntPtr.Zero, MonitorDefaultToPrimary);
                if (hmonitor == IntPtr.Zero)
                    return Array.Empty<PhysicalMonitor>();

                if (!GetNumberOfPhysicalMonitorsFromHMONITOR(hmonitor, out var count) || count == 0)
                    return Array.Empty<PhysicalMonitor>();

                var monitors = new PhysicalMonitor[count];
                if (!GetPhysicalMonitorsFromHMONITOR(hmonitor, count, monitors))
                    return Array.Empty<PhysicalMonitor>();

                if (Array.Exists(monitors, monitor => monitor.Handle != IntPtr.Zero))
                    return monitors;

                DestroyPhysicalMonitors(monitors);
            }
        }
        catch
        {
            // dxva2 unavailable — callers fall through to the gamma fallback.
        }

        return Array.Empty<PhysicalMonitor>();
    }

    private static void DestroyPhysicalMonitors(PhysicalMonitor[] monitors)
    {
        foreach (var monitor in monitors)
        {
            if (monitor.Handle == IntPtr.Zero)
                continue;
            try
            {
                DestroyPhysicalMonitor(monitor.Handle);
            }
            catch
            {
                // Nothing to do — handle is released with the process at worst.
            }
        }
    }

    // ---------------------------------------------------------------- Gamma ramp (always available)

    private static bool TrySetGammaBrightness(int percent)
    {
        if (TryApplyGammaRamp(BuildGammaRamp(percent)))
            return true;

        // Windows 11 rejects gamma ramps that dim the display by more than ~50% (max entry < 128/255).
        // Retry with the darkest ramp the OS accepts, so gamma still visibly dims at low percentages.
        const int osSafePercent = 25;
        return percent < osSafePercent && TryApplyGammaRamp(BuildGammaRamp(osSafePercent));
    }

    private static bool TryApplyGammaRamp(ushort[] ramp)
    {
        try
        {
            var hdc = GetDC(IntPtr.Zero);
            if (hdc != IntPtr.Zero)
            {
                try
                {
                    if (SetDeviceGammaRamp(hdc, ramp))
                        return true;
                }
                finally
                {
                    ReleaseDC(IntPtr.Zero, hdc);
                }
            }
        }
        catch
        {
            // Some drivers reject a screen DC — try a DISPLAY device DC below.
        }

        try
        {
            var hdc = CreateDC("DISPLAY", null, null, IntPtr.Zero);
            if (hdc == IntPtr.Zero)
                return false;
            try
            {
                return SetDeviceGammaRamp(hdc, ramp);
            }
            finally
            {
                DeleteDC(hdc);
            }
        }
        catch
        {
            return false;
        }
    }

    private static ushort[] BuildGammaRamp(int percent)
    {
        // 100% → identity ramp (normal gamma); 0% → dimmed to 35% so the screen never goes fully black.
        var factor = 0.35 + 0.65 * Math.Clamp(percent, 0, 100) / 100.0;
        var max = Math.Min(255, (int)Math.Round(factor * 255.0));

        var ramp = new ushort[3 * GammaRampSize];
        for (var i = 0; i < GammaRampSize; i++)
        {
            var value = (ushort)(i * max / 255 * 257);
            ramp[i] = value;
            ramp[GammaRampSize + i] = value;
            ramp[2 * GammaRampSize + i] = value;
        }

        return ramp;
    }

    // ---------------------------------------------------------------- Win32 interop

    [StructLayout(LayoutKind.Sequential, CharSet = CharSet.Unicode)]
    private struct PhysicalMonitor
    {
        public IntPtr Handle;

        [MarshalAs(UnmanagedType.ByValTStr, SizeConst = 128)]
        public string? Description;
    }

    [DllImport("user32.dll")]
    private static extern IntPtr MonitorFromWindow(IntPtr hwnd, uint dwFlags);

    [DllImport("dxva2.dll", SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool GetNumberOfPhysicalMonitorsFromHMONITOR(IntPtr hMonitor,
        out uint pdwNumberOfPhysicalMonitors);

    [DllImport("dxva2.dll", SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool GetPhysicalMonitorsFromHMONITOR(IntPtr hMonitor, uint dwPhysicalMonitorArraySize,
        [Out] PhysicalMonitor[] pPhysicalMonitorArray);

    [DllImport("dxva2.dll", SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool GetMonitorBrightness(IntPtr hMonitor, out uint pdwMinimumBrightness,
        out uint pdwCurrentBrightness, out uint pdwMaximumBrightness);

    [DllImport("dxva2.dll", SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool SetMonitorBrightness(IntPtr hMonitor, uint dwNewBrightness);

    [DllImport("dxva2.dll", SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool DestroyPhysicalMonitor(IntPtr hMonitor);

    [DllImport("user32.dll")]
    private static extern IntPtr GetDC(IntPtr hWnd);

    [DllImport("user32.dll")]
    private static extern int ReleaseDC(IntPtr hWnd, IntPtr hDC);

    [DllImport("gdi32.dll")]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool SetDeviceGammaRamp(IntPtr hdc, [In] ushort[] lpRamp);

    [DllImport("gdi32.dll", CharSet = CharSet.Unicode, SetLastError = true)]
    private static extern IntPtr CreateDC(string? lpszDriver, string? lpszDevice, string? lpszOutput,
        IntPtr lpInitData);

    [DllImport("gdi32.dll", SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool DeleteDC(IntPtr hdc);
}
