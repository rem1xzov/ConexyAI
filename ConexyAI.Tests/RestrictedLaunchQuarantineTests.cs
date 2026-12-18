using System.Diagnostics;
using System.Runtime.CompilerServices;
using System.Security.AccessControl;
using ConexyAI.Desktop.Tools;

internal static class RestrictedLaunchQuarantineTests
{
    [ModuleInitializer]
    internal static void Register() =>
        TestRegistry.Add("desktop sandbox: unavailable launcher cannot touch the workspace", Run);

    private static Task Run()
    {
        // Check before invoking Start so the historical, unsafe Windows path is never exercised.
        TestRegistry.Assert(!RestrictedLaunch.Available, "native restricted launch must remain quarantined");

        var root = Directory.CreateTempSubdirectory("conexy-sandbox-quarantine-");
        try
        {
            var marker = Path.Combine(root.FullName, "untouched.txt");
            var temp = Path.Combine(root.FullName, "would-be-private-temp");
            File.WriteAllText(marker, "untouched");
            var acl = OperatingSystem.IsWindows()
                ? root.GetAccessControl(AccessControlSections.Access).GetSecurityDescriptorBinaryForm()
                : null;
            var psi = new ProcessStartInfo(Path.Combine(root.FullName, "does-not-exist")) { UseShellExecute = false };

            using var result = RestrictedLaunch.Start(psi, root.FullName, temp);

            TestRegistry.Assert(result is null && !Directory.Exists(temp) && File.ReadAllText(marker) == "untouched"
                && root.EnumerateFileSystemInfos().Count() == 1, "quarantine must not create output or modify the workspace");
            if (OperatingSystem.IsWindows())
                TestRegistry.Assert(root.GetAccessControl(AccessControlSections.Access).GetSecurityDescriptorBinaryForm()
                    .SequenceEqual(acl!), "quarantine must not change the workspace DACL");
        }
        finally { root.Delete(true); }

        return Task.CompletedTask;
    }
}
