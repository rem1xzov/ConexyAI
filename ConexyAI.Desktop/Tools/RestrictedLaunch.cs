using System.Diagnostics;

namespace ConexyAI.Desktop.Tools;

public sealed class RestrictedResult : IDisposable
{
    public required Process Process { get; init; }
    public required string OutputFile { get; init; }
    public required string ErrorFile { get; init; }

    public void Dispose() => Process.Dispose();
}

public static class RestrictedLaunch
{
    public const string UnavailableMessage =
        "Команда не запущена: включена песочница записи, но изолированный запуск временно недоступен. " +
        "Команды без изоляции автоматически не выполняются.";

    // Quarantined on all platforms. Do not equate "Windows" with a verified sandbox.
    // Restore only after Windows tests cover preservation of existing directory ACLs,
    // a child handle allow-list, process-handle ownership and failure before launch.
    public static bool Available => false;

    /// <summary>No directory changes or process creation. Null MUST NOT trigger an unrestricted fallback.</summary>
    public static RestrictedResult? Start(ProcessStartInfo psi, string workspaceRoot, string privateTempDir) => null;
}
