using System.Security.Cryptography;
using System.Text.Json;
using System.Text.RegularExpressions;

namespace ConexyAI.Shared;

public sealed class DiagnosticFiles(string prompt) : IDisposable
{
    const string Probe = @"(?:tmp[_-](?:check|probe|debug)|__probe|probe\.tmp)\d*\.(?:[cm]?js|py|ts|sh|ps1)";
    readonly Dictionary<string,string> files = new();
    readonly HashSet<string> directories = new();
    bool closed;

    public static string ProtectedNames(string text) =>
        text.Contains(".probe-tmp", StringComparison.OrdinalIgnoreCase) ? "*" :
        Regex.IsMatch(text, @"(?i)сохран\w* врем|остав\w* врем|не удаля|keep .*?(?:temp|debug)|do not delete")
            ? "*" : string.Join(" ", Regex.Matches(text, Probe + @"|(?:o|out|tmp|debug)\d+\.(?:txt|log|out)", RegexOptions.IgnoreCase).Select(m => m.Value).Distinct());

    public Action? Before(string? root, string tool, string args)
    {
        if (root == null || tool is not ("bash" or "terminal_exec" or "file_write" or "str_replace_editor")) return null;
        try
        {
            using var json = JsonDocument.Parse(args);
            string Read(string key) => json.RootElement.TryGetProperty(key, out var v) ? v.GetString() ?? "" : "";
            string name;
            string? expected = null;
            if (tool is "bash" or "terminal_exec")
            {
                var m = Regex.Match(Read("command"), @"^\s*(?:node|python3?|bash|pwsh)\s+(?:\./)?" + Probe +
                    @"\s*>\s*((?:o|out|tmp|debug)\d+\.(?:txt|log|out))(?:\s+2>&1)?\s*(?:$|;|&&)");
                if (!m.Success) return null;
                name = m.Groups[1].Value;
            }
            else
            {
                name = Read("path").Replace('\\','/');
                if (name.StartsWith(".probe-tmp/", StringComparison.Ordinal))
                {
                    if (prompt.Contains(".probe-tmp", StringComparison.OrdinalIgnoreCase) ||
                        !Regex.IsMatch(name, @"^\.probe-tmp/probe\d*\.(?:[cm]?js|ts|py)\z")) return null;
                }
                else if (!Regex.IsMatch(name, "^" + Probe + @"\z")) return null;
                var content = Read(tool == "file_write" ? "content" : "file_text");
                if (content.Length == 0) return null;
                expected = Convert.ToHexString(SHA256.HashData(System.Text.Encoding.UTF8.GetBytes(content)));
            }
            if (prompt == "*" || prompt.Contains(name, StringComparison.OrdinalIgnoreCase) ||
                Regex.IsMatch(prompt, @"(?i)сохран\w* врем|остав\w* врем|не удаля|keep .*?(?:temp|debug)|do not delete")) return null;
            var path = Path.Combine(root, name);
            lock (files)
            {
                if (closed || files.Count >= 64 || !Safe(root)) return null;
                var parent = Path.GetDirectoryName(path)!;
                if (!Safe(parent)) return null;
                if (name.StartsWith(".probe-tmp/", StringComparison.Ordinal) && !Directory.Exists(parent))
                    directories.Add(parent);
                if (Path.Exists(path) || new FileInfo(path).LinkTarget != null)
                    if (!files.TryGetValue(path, out var old) || Hash(path) != old) return null;
            }
            return () =>
            {
                lock (files)
                {
                    if (Hash(path) is not { } hash || expected != null && expected != hash) return;
                    files[path] = hash;
                    if (closed) Dispose();
                }
            };
        }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException or JsonException or InvalidOperationException or ArgumentException) { return null; }
    }

    static bool Safe(string root)
    {
        for (var dir = new DirectoryInfo(root); dir != null; dir = dir.Parent)
            if (dir.Exists && dir.Attributes.HasFlag(FileAttributes.ReparsePoint)) return false;
        return true;
    }

    static string? Hash(string path)
    {
        try
        {
            var f = new FileInfo(path);
            if (!Safe(f.DirectoryName!) || !f.Exists || f.Length > 1048576 || f.Attributes.HasFlag(FileAttributes.ReparsePoint)) return null;
            using var stream = f.OpenRead();
            return Convert.ToHexString(SHA256.HashData(stream));
        }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException) { return null; }
    }

    public void Dispose()
    {
        lock (files)
        {
            closed = true;
            foreach (var (path, hash) in files)
                try { if (Hash(path) == hash) File.Delete(path); }
                catch (Exception e) when (e is IOException or UnauthorizedAccessException) { }
            files.Clear();
            foreach (var dir in directories)
                try { if (Directory.Exists(dir) && Safe(dir)) Directory.Delete(dir, recursive: false); }
                catch (Exception e) when (e is IOException or UnauthorizedAccessException) { }
            directories.Clear();
        }
    }
}

// One registry per hub connection. The server closes a task before requesting its diff.
public sealed class RemoteDiagnostics
{
    private readonly System.Collections.Concurrent.ConcurrentDictionary<Guid, DiagnosticFiles> runs = new();

    public DiagnosticFiles? Find(Guid task) => runs.GetValueOrDefault(task);

    public void Update(Guid task, string? names)
    {
        if (names != null) runs.TryAdd(task, new(names));
        else if (runs.TryRemove(task, out var files)) files.Dispose();
    }

    public void Disconnect()
    {
        foreach (var task in runs.Keys) Update(task, null);
    }
}
