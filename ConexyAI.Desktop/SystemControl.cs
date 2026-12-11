using System.Management;
using NAudio.CoreAudioApi;

namespace ConexyAI.Desktop;

/// <summary>
/// SYSTEM_CONTROL: real PC volume (NAudio / Core Audio) and screen brightness (WMI) for the island "Пульт".
/// Nothing here throws: unavailable hardware yields -1 / false. Safe to call from a background thread.
/// </summary>
public static class SystemControl
{
    private static readonly TimeSpan WmiTimeout = TimeSpan.FromSeconds(3);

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

    /// <summary>Brightness 0..100, or -1 if unavailable (desktop monitors usually do not expose it).</summary>
    public static int GetBrightness()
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

            return -1;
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

            var brightness = (byte)Math.Clamp(percent, 0, 100);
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

            return false;
        }
        catch
        {
            return false;
        }
    }
}
