using System.ComponentModel;
using System.Diagnostics;
using System.Runtime.InteropServices;
using System.Security.Cryptography;
using System.Text;

namespace ConexyAI.Desktop.Tools;

// WRITE_RESTRICTED_SANDBOX: добавлено 2026-12-13 (идея DeepSeek Harness, dsh-sandbox-windows-acl).
// Процесс запускается под write-restricted токеном: писать можно ТОЛЬКО в рабочую папку и в выделенный
// приватный temp (на них вешаются разрешающие Write-ACE для ограничивающих SID). Чтение, сеть и
// видимость процессов не ограничиваются. Режим опциональный (ClientConfig.ShellSandbox) и с
// отказоустойчивостью: при любой ошибке Win32 возвращается null, и вызывающий запускает процесс
// обычным образом, поэтому песочница не может сломать обычную работу.
public sealed class RestrictedResult : IDisposable
{
    public required Process Process { get; init; }
    public required string OutputFile { get; init; }
    public required string ErrorFile { get; init; }

    public void Dispose() => Process.Dispose();
}

public static class RestrictedLaunch
{
    public static bool Available => OperatingSystem.IsWindows();

    private static readonly Lazy<string?> WorkspaceSid = new(BuildWorkspaceSid);
    private static readonly HashSet<string> SecuredRoots = new(StringComparer.OrdinalIgnoreCase);

    /// <summary>
    /// Запускает процесс под write-restricted токеном; stdout/stderr пишутся в файлы приватного temp.
    /// Возвращает null, если песочницу применить нельзя — вызывающий обязан вернуться к обычному запуску.
    /// </summary>
    public static RestrictedResult? Start(ProcessStartInfo psi, string workspaceRoot, string privateTempDir)
    {
        if (!Available || psi.UseShellExecute)
            return null;

        try
        {
            return StartWindows(psi, workspaceRoot, privateTempDir);
        }
        catch (Exception ex) when (ex is Win32Exception or DllNotFoundException or EntryPointNotFoundException or InvalidOperationException or IOException or UnauthorizedAccessException)
        {
            return null;
        }
    }

    private static RestrictedResult StartWindows(ProcessStartInfo psi, string workspaceRoot, string privateTempDir)
    {
        Directory.CreateDirectory(privateTempDir);
        var workspace = Path.TrimEndingDirectorySeparator(Path.GetFullPath(workspaceRoot));
        var tempSid = BuildTempSid();

        EnsureWriteAce(workspace, WorkspaceSid.Value);
        EnsureWriteAce(Path.TrimEndingDirectorySeparator(privateTempDir), tempSid);

        var restricted = CreateWriteRestrictedToken([WorkspaceSid.Value!, tempSid]);

        var outFile = Path.Combine(privateTempDir, "stdout-" + Guid.NewGuid().ToString("N") + ".log");
        var errFile = Path.Combine(privateTempDir, "stderr-" + Guid.NewGuid().ToString("N") + ".log");
        var hOut = CreateInheritableFile(outFile);
        var hErr = CreateInheritableFile(errFile);

        var commandLine = BuildCommandLine(psi);
        var startup = new STARTUPINFO
        {
            cb = Marshal.SizeOf<STARTUPINFO>(),
            dwFlags = STARTF_USESTDHANDLES | STARTF_USESHOWWINDOW,
            wShowWindow = 0, // SW_HIDE
            hStdOutput = hOut,
            hStdError = hErr,
            hStdInput = IntPtr.Zero,
        };
        var envBlock = BuildEnvironmentBlock(psi.Environment);

        try
        {
            if (!CreateProcessAsUser(
                    restricted, null, commandLine,
                    IntPtr.Zero, IntPtr.Zero, false,
                    CREATE_NO_WINDOW | CREATE_UNICODE_ENVIRONMENT,
                    envBlock,
                    psi.WorkingDirectory,
                    ref startup, out var pi))
                throw new Win32Exception(Marshal.GetLastWin32Error());

            try
            {
                CloseHandle(pi.hThread);
                return new RestrictedResult
                {
                    Process = Process.GetProcessById(pi.dwProcessId),
                    OutputFile = outFile,
                    ErrorFile = errFile,
                };
            }
            catch
            {
                CloseHandle(pi.hProcess);
                throw;
            }
        }
        finally
        {
            Marshal.FreeHGlobal(envBlock);
            CloseHandle(hOut);
            CloseHandle(hErr);
            CloseHandle(restricted);
        }
    }

    // ── SID и ACE ───────────────────────────────────────────────────────────

    private static string? BuildWorkspaceSid()
    {
        // SID детерминированный на профиль пользователя — ACE ставится один раз и переиспользуется сессиями.
        var bytes = SHA256.HashData(Encoding.UTF8.GetBytes(Environment.GetFolderPath(Environment.SpecialFolder.UserProfile)));
        var sub = new uint[4];
        for (var i = 0; i < 4; i++)
            sub[i] = BitConverter.ToUInt32(bytes, i * 4);
        return $"S-1-5-21-{sub[0]}-{sub[1]}-{sub[2]}-{sub[3]}";
    }

    private static string BuildTempSid()
    {
        var bytes = RandomNumberGenerator.GetBytes(16);
        var sub = new uint[4];
        for (var i = 0; i < 4; i++)
            sub[i] = BitConverter.ToUInt32(bytes, i * 4);
        return $"S-1-5-21-{sub[0]}-{sub[1]}-{sub[2]}-{sub[3]}";
    }

    private static void EnsureWriteAce(string target, string? sid)
    {
        if (string.IsNullOrEmpty(sid) || !Directory.Exists(target))
            return;
        lock (SecuredRoots)
        {
            if (SecuredRoots.Contains(target))
                return;
            SecuredRoots.Add(target);
        }

        var sidPtr = ConvertStringSidToSid(sid);
        if (sidPtr == IntPtr.Zero)
            return;

        var trustee = new TRUSTEE
        {
            TrusteeForm = TRUSTEE_IS_SID,
            TrusteeType = TRUSTEE_IS_UNKNOWN,
            ptstrName = sidPtr,
        };
        var ea = new EXPLICIT_ACCESS
        {
            grfAccessPermissions = GENERIC_WRITE,
            grfAccessMode = SET_ACCESS,
            grfInheritance = OBJECT_INHERIT_ACE | CONTAINER_INHERIT_ACE,
            Trustee = trustee,
        };

        try
        {
            SetEntriesInAcl(1, ref ea, IntPtr.Zero, out var newAcl);
            try
            {
                SetNamedSecurityInfo(target, SE_FILE_OBJECT, DACL_SECURITY_INFORMATION, IntPtr.Zero, IntPtr.Zero, newAcl, IntPtr.Zero);
            }
            finally
            {
                LocalFree(newAcl);
            }
        }
        finally
        {
            LocalFree(sidPtr);
        }
    }

    private static IntPtr CreateWriteRestrictedToken(string[] restrictedSids)
    {
        if (!OpenProcessToken(GetCurrentProcess(), TOKEN_DUPLICATE | TOKEN_QUERY | TOKEN_ASSIGN_PRIMARY, out var token))
            throw new Win32Exception(Marshal.GetLastWin32Error());

        try
        {
            var sids = new SID_AND_ATTRIBUTES[restrictedSids.Length];
            for (var i = 0; i < restrictedSids.Length; i++)
                sids[i] = new SID_AND_ATTRIBUTES { Sid = ConvertStringSidToSid(restrictedSids[i]), Attributes = 0 };

            try
            {
                if (!CreateRestrictedToken(token, WRITE_RESTRICTED, 0, null, 0, IntPtr.Zero, (uint)sids.Length, sids, out var restricted))
                    throw new Win32Exception(Marshal.GetLastWin32Error());
                return restricted;
            }
            finally
            {
                foreach (var s in sids)
                    if (s.Sid != IntPtr.Zero)
                        LocalFree(s.Sid);
            }
        }
        finally
        {
            CloseHandle(token);
        }
    }

    // ── Вспомогательное ─────────────────────────────────────────────────────

    private static IntPtr CreateInheritableFile(string path)
    {
        var sa = new SECURITY_ATTRIBUTES { nLength = Marshal.SizeOf<SECURITY_ATTRIBUTES>(), bInheritHandle = true };
        var h = CreateFile(path, GENERIC_WRITE, FILE_SHARE_READ | FILE_SHARE_WRITE | FILE_SHARE_DELETE,
            ref sa, CREATE_ALWAYS, FILE_ATTRIBUTE_NORMAL, IntPtr.Zero);
        if (h == INVALID_HANDLE_VALUE)
            throw new Win32Exception(Marshal.GetLastWin32Error());
        return h;
    }

    private static StringBuilder BuildCommandLine(ProcessStartInfo psi)
    {
        var sb = new StringBuilder();
        sb.Append(Quote(psi.FileName));
        foreach (var arg in psi.ArgumentList)
            sb.Append(' ').Append(Quote(arg));
        return sb;
    }

    private static string Quote(string arg)
    {
        if (arg.Length > 0 && arg.IndexOfAny([' ', '\t', '"']) < 0)
            return arg;
        return "\"" + arg.Replace("\\", "\\\\").Replace("\"", "\\\"") + "\"";
    }

    private static IntPtr BuildEnvironmentBlock(IDictionary<string, string?> environment)
    {
        // CreateProcessAsUser требует отсортированный блок "name=value\0…\0\0" в Unicode.
        var entries = environment
            .OrderBy(e => e.Key, StringComparer.OrdinalIgnoreCase)
            .Select(e => $"{e.Key}={e.Value ?? string.Empty}");
        var text = string.Join('\0', entries) + "\0\0";
        var bytes = Encoding.Unicode.GetBytes(text);
        var block = Marshal.AllocHGlobal(bytes.Length);
        Marshal.Copy(bytes, 0, block, bytes.Length);
        return block;
    }

    // ── Win32 ───────────────────────────────────────────────────────────────

    private const uint WRITE_RESTRICTED = 0x8;
    private const uint SET_ACCESS = 2;
    private const uint GENERIC_WRITE = 0x40000000;
    private const uint DACL_SECURITY_INFORMATION = 0x4;
    private const uint SE_FILE_OBJECT = 1;
    private const uint OBJECT_INHERIT_ACE = 0x1;
    private const uint CONTAINER_INHERIT_ACE = 0x2;
    private const int TRUSTEE_IS_SID = 0;
    private const int TRUSTEE_IS_UNKNOWN = 0;
    private const uint TOKEN_DUPLICATE = 0x0002;
    private const uint TOKEN_QUERY = 0x0008;
    private const uint TOKEN_ASSIGN_PRIMARY = 0x0001;
    private const uint STARTF_USESTDHANDLES = 0x100;
    private const uint STARTF_USESHOWWINDOW = 0x1;
    private const uint CREATE_NO_WINDOW = 0x08000000;
    private const uint CREATE_UNICODE_ENVIRONMENT = 0x00000400;
    private const uint FILE_SHARE_READ = 0x1;
    private const uint FILE_SHARE_WRITE = 0x2;
    private const uint FILE_SHARE_DELETE = 0x4;
    private const uint CREATE_ALWAYS = 2;
    private const uint FILE_ATTRIBUTE_NORMAL = 0x80;
    private static readonly IntPtr INVALID_HANDLE_VALUE = new(-1);

    [StructLayout(LayoutKind.Sequential)]
    private struct SECURITY_ATTRIBUTES
    {
        public int nLength;
        public IntPtr lpSecurityDescriptor;
        public bool bInheritHandle;
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct TRUSTEE
    {
        public IntPtr pMultipleTrustee;
        public int MultipleTrusteeOperation;
        public int TrusteeForm;
        public int TrusteeType;
        public IntPtr ptstrName;
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct EXPLICIT_ACCESS
    {
        public uint grfAccessPermissions;
        public uint grfAccessMode;
        public uint grfInheritance;
        public TRUSTEE Trustee;
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct SID_AND_ATTRIBUTES
    {
        public IntPtr Sid;
        public uint Attributes;
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct STARTUPINFO
    {
        public int cb;
        public IntPtr lpReserved;
        public IntPtr lpDesktop;
        public IntPtr lpTitle;
        public int dwX, dwY, dwXSize, dwYSize, dwXCountChars, dwYCountChars, dwFillAttribute;
        public uint dwFlags;
        public short wShowWindow, cbReserved2;
        public IntPtr lpReserved2;
        public IntPtr hStdInput, hStdOutput, hStdError;
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct PROCESS_INFORMATION
    {
        public IntPtr hProcess, hThread;
        public int dwProcessId, dwThreadId;
    }

    [DllImport("advapi32.dll", SetLastError = true)]
    private static extern bool OpenProcessToken(IntPtr processHandle, uint desiredAccess, out IntPtr tokenHandle);

    [DllImport("advapi32.dll", SetLastError = true)]
    private static extern bool CreateRestrictedToken(
        IntPtr existingTokenHandle, uint flags,
        uint disableSidCount, SID_AND_ATTRIBUTES[]? sidsToDisable,
        uint deletePrivilegeCount, IntPtr privilegesToDelete,
        uint restrictedSidCount, SID_AND_ATTRIBUTES[]? sidsToRestrict,
        out IntPtr newTokenHandle);

    [DllImport("advapi32.dll", SetLastError = true, CharSet = CharSet.Unicode)]
    private static extern IntPtr ConvertStringSidToSid(string stringSid);

    [DllImport("advapi32.dll", SetLastError = true)]
    private static extern uint SetEntriesInAcl(uint count, ref EXPLICIT_ACCESS pListOfExplicitEntries, IntPtr oldAcl, out IntPtr newAcl);

    [DllImport("advapi32.dll", SetLastError = true, CharSet = CharSet.Unicode)]
    private static extern uint SetNamedSecurityInfo(string objectName, uint objectType, uint securityInfo,
        IntPtr owner, IntPtr group, IntPtr dacl, IntPtr sacl);

    [DllImport("advapi32.dll", SetLastError = true, CharSet = CharSet.Unicode)]
    private static extern bool CreateProcessAsUser(
        IntPtr token, string? applicationName, StringBuilder commandLine,
        IntPtr processAttributes, IntPtr threadAttributes, bool inheritHandles,
        uint creationFlags, IntPtr environment, string? currentDirectory,
        ref STARTUPINFO startupInfo, out PROCESS_INFORMATION processInformation);

    [DllImport("kernel32.dll", SetLastError = true, CharSet = CharSet.Unicode)]
    private static extern IntPtr CreateFile(string fileName, uint desiredAccess, uint shareMode,
        ref SECURITY_ATTRIBUTES securityAttributes, uint creationDisposition, uint flagsAndAttributes, IntPtr templateFile);

    [DllImport("kernel32.dll", SetLastError = true)]
    private static extern bool CloseHandle(IntPtr handle);

    [DllImport("kernel32.dll", SetLastError = true)]
    private static extern IntPtr LocalFree(IntPtr mem);

    [DllImport("kernel32.dll")]
    private static extern IntPtr GetCurrentProcess();
}
