using System.Security.Cryptography;

namespace ConexyAI.Desktop.Tools;

public sealed partial class Checkpoints
{
    private static readonly StringComparer PathComparer = OperatingSystem.IsWindows()
        ? StringComparer.OrdinalIgnoreCase : StringComparer.Ordinal;
    private PathGuard? _guard;
    internal void Attach(PathGuard guard)
    {
        _guard = guard;
        if (Environment.GetEnvironmentVariable("CONEXY_DURABLE_REWIND") == "1")
            OpenArchive(Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), "ConexyAI", "rewind"));
    }

    private static string? Digest(string file)
    {
        if (!File.Exists(file)) return null;
        if (new FileInfo(file).Length > MaxFileBytes) throw new IOException("File too large");
        using var stream = File.OpenRead(file);
        return Convert.ToHexString(SHA256.HashData(stream));
    }

    private sealed class After(Action action) : IDisposable { public void Dispose() => action(); }

    internal IDisposable? Track(string tool)
    {
        if (_guard is not { } guard || _current is not { } turn) return null;
        var shell = tool is "bash" or "cmd_exec" or "terminal_exec" or "run_tests" or "get_diagnostics";
        if (!shell || Environment.GetEnvironmentVariable("CONEXY_SHELL_SNAPSHOTS") != "1") return null;
        var before = new Dictionary<string, byte[]>(PathComparer);
        var bytes = 0L;
        try
        {
            foreach (var file in Files(guard))
            {
                var size = new FileInfo(file).Length;
                if (size > MaxFileBytes || (bytes += size) > MaxTurnBytes || before.Count >= 5000)
                    throw new IOException("Snapshot limit");
                before[file] = File.ReadAllBytes(file);
            }
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            lock (_sync) turn.Untracked.Add("Shell snapshot unavailable");
            return null;
        }
        return new After(() =>
        {
            lock (_sync)
            {
                try
                {
                    foreach (var file in before.Keys.Union(Files(guard), PathComparer).Take(10001))
                    {
                        guard.ResolveForWrite(file, false);
                        var now = Digest(file);
                        before.TryGetValue(file, out var original);
                        var old = original == null ? null : Convert.ToHexString(SHA256.HashData(original));
                        if (old == now) continue;
                        if (turn.Expected.TryGetValue(file, out var previous) && previous != old)
                        {
                            turn.Untracked.Add(file);
                            continue;
                        }
                        if (!turn.Originals.ContainsKey(file))
                        {
                            if (turn.Bytes + (original?.Length ?? 0) > MaxTurnBytes) { turn.Untracked.Add(file); continue; }
                            turn.Originals[file] = original;
                            turn.Bytes += original?.Length ?? 0;
                        }
                        turn.Expected[file] = now;
                    }
                }
                catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or ToolException)
                {
                    turn.Untracked.Add("Shell snapshot incomplete");
                }
            }
        });
    }

    private static IEnumerable<string> Files(PathGuard guard)
    {
        var pending = new Stack<string>();
        pending.Push(guard.Root);
        while (pending.TryPop(out var dir))
        foreach (var entry in new DirectoryInfo(dir).EnumerateFileSystemInfos())
        {
            if ((entry.Attributes & FileAttributes.ReparsePoint) != 0 ||
                entry.Name is ".git" or "node_modules" or "bin" or "obj" or ".venv") continue;
            try { guard.ResolveForWrite(entry.FullName, false); } catch (ToolException) { continue; }
            if (entry is DirectoryInfo) pending.Push(entry.FullName);
            else yield return entry.FullName;
        }
    }
}
