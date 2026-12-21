using ConexyAI.Desktop.Tools;
using System.Diagnostics;
using System.Collections.Concurrent;

namespace ConexyAI.Desktop;

// Local interactive sessions only. Retain the checkout until reviewed, even after cancellation.
internal sealed class WorkerTrees(string? baseDirectory = null)
{
    private readonly ConcurrentDictionary<(string, Guid, string), Lazy<Task<string>>> trees = new();

    public Task<string> GetAsync(string root, Guid task, string agent, ICommandApprover approver, CancellationToken ct)
        => trees.GetOrAdd((root, task, agent), _ => new Lazy<Task<string>>(() => CreateAsync(root, approver, ct))).Value.WaitAsync(ct);

    private async Task<string> CreateAsync(string root, ICommandApprover approver, CancellationToken ct)
    {
        if (!Directory.Exists(Path.Combine(root, ".git")))
            throw new ToolException("Isolation requires a Git project root.");
        var path = Path.Combine(baseDirectory ?? Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData),
            "ConexyAI", "worker-trees"), Guid.NewGuid().ToString("N"));
        if (!await approver.ApproveAsync("Git worktree для помощника",
            $"git worktree add --detach {path} HEAD\nТолько чистый проект. Изменения останутся в отдельной копии до ручного переноса.", root, ct))
            throw new ToolException("USER_REJECTED: git worktree");
        if (!string.IsNullOrWhiteSpace(await Git(root, ct, "status", "--porcelain")))
            throw new ToolException("Cannot isolate a dirty project. No changes were made.");
        await Git(root, ct, "worktree", "add", "--detach", path, "HEAD");
        return path;
    }
    private static async Task<string> Git(string root, CancellationToken ct, params string[] args)
    {
        var start = new ProcessStartInfo("git") { WorkingDirectory = root, CreateNoWindow = true,
            UseShellExecute = false, RedirectStandardOutput = true, StandardOutputEncoding = System.Text.Encoding.UTF8, RedirectStandardError = true };
        foreach (var arg in args) start.ArgumentList.Add(arg);
        using var proc = Process.Start(start) ?? throw new ToolException("Unable to start git");
        using var timeout = CancellationTokenSource.CreateLinkedTokenSource(ct);
        timeout.CancelAfter(TimeSpan.FromSeconds(90));
        try
        {
            var stdout = proc.StandardOutput.ReadToEndAsync(timeout.Token);
            var stderr = proc.StandardError.ReadToEndAsync(timeout.Token);
            await proc.WaitForExitAsync(timeout.Token);
            if (proc.ExitCode != 0) throw new ToolException(SecretMask.Mask(await stderr));
            return await stdout;
        }
        finally { if (!proc.HasExited) proc.Kill(true); }
    }

    // Only merge non-overlapping UTF-8 edits. Retain the main checkout's line endings.
    internal static byte[]? MergeText(string ancestor, byte[] ours, byte[] theirs)
    {
        if (ancestor.Contains('\0') || ancestor.Contains('\uFFFD') || ours.Contains((byte)0) || theirs.Contains((byte)0)) return null;
        var utf8 = new System.Text.UTF8Encoding(false, true);
        string current, other;
        try { current = utf8.GetString(ours); other = utf8.GetString(theirs); }
        catch (System.Text.DecoderFallbackException) { return null; }
        if (current.StartsWith('\uFEFF') || other.StartsWith('\uFEFF')) return null;
        var ending = current.Contains("\r\n") ? "\r\n" : "\n";
        if (current.Replace(ending, "").Contains('\n')) return null;
        static string[] Lines(string s) => s.Replace("\r\n", "\n").Split('\n');
        var original = Lines(ancestor);
        (int Start, int End, string[] Replacement) Change(string text)
        {
            var lines = Lines(text);
            var first = 0;
            while (first < original.Length && first < lines.Length && original[first] == lines[first]) first++;
            var tail = 0;
            while (tail < original.Length - first && tail < lines.Length - first && original[^(tail+1)] == lines[^(tail+1)]) tail++;
            return (first, original.Length - tail, lines[first..(lines.Length-tail)]);
        }
        var a = Change(current);
        var b = Change(other);
        if (a.Start > b.Start) (a,b) = (b,a);
        if (a.End > b.Start || a.Start == b.Start) return null;
        var merged = original[..a.Start].Concat(a.Replacement).Concat(original[a.End..b.Start])
            .Concat(b.Replacement).Concat(original[b.End..]);
        return utf8.GetBytes(string.Join(ending, merged));
    }

    internal async Task<ToolResult> ImportAsync(PathGuard guard, Guid task, ToolArgs args, ICommandApprover approval, CancellationToken ct)
    {
        var id = args.Required("agent_id", "import_worker_file");
        if (!trees.TryGetValue((guard.Root, task, id), out var lazy) || !lazy.IsValueCreated || !lazy.Value.IsCompletedSuccessfully)
            return ToolResult.Fail("No isolated checkout for this task and worker.");
        var tree = await lazy.Value;
        var path = args.Required("path", "import_worker_file");
        if (Path.IsPathRooted(path)) return ToolResult.Fail("Use a relative path.");
        var dest = guard.ResolveForWrite(path, false);
        var source = new PathGuard(tree).ResolveForWrite(path, false);
        if (!File.Exists(source) || new FileInfo(source).Length > 4_000_000 ||
            (File.GetAttributes(source) & FileAttributes.ReparsePoint) != 0)
            return ToolResult.Fail("Only regular files up to 4 MB can be imported. Review deletions separately.");
        var relative = Path.GetRelativePath(guard.Root, dest).Replace('\\', '/');
        if (!await approval.ApproveAsync("Перенос правки помощника", $"Из {tree} в {dest}. Проверить Git и перенести файл при отсутствии конфликта?", guard.Root, ct))
            return ToolResult.Fail("USER_REJECTED: import");
        var revision = (await Git(tree, ct, "rev-parse", "HEAD")).Trim();
        if (revision != (await Git(guard.Root, ct, "rev-parse", "HEAD")).Trim())
            return ToolResult.Fail("HEAD changed. Review the worker diff manually.");
        var bytes = await File.ReadAllBytesAsync(source, ct);
        var exists = File.Exists(dest);
        if (exists && (new FileInfo(dest).Length > 4_000_000 || (File.GetAttributes(dest) & FileAttributes.ReparsePoint) != 0))
            return ToolResult.Fail("Destination is too large or a link.");
        var original = exists ? await File.ReadAllBytesAsync(dest, ct) : null;
        if (original != null && bytes.AsSpan().SequenceEqual(original)) return ToolResult.Ok("Already identical.");
        var status = await Git(guard.Root, ct, "--literal-pathspecs", "status", "--porcelain", "--ignored", "--", relative);
        if (status.Length > 0)
        {
            if (original == null || !status.StartsWith(" M ", StringComparison.Ordinal))
                return ToolResult.Fail("Conflict: staged, missing or untracked file. Review both copies.");
            var ancestor = await Git(guard.Root, ct, "show", "HEAD:" + relative);
            var merged = MergeText(ancestor, original, bytes);
            if (merged == null) return ToolResult.Fail("Overlapping edits or binary file. Both versions preserved.");
            bytes = merged;
        }
        if (exists && string.IsNullOrWhiteSpace(await Git(guard.Root, ct, "--literal-pathspecs", "ls-files", "--", relative)))
            return ToolResult.Fail("Untracked destination. Review manually.");
        if (!exists && !string.IsNullOrWhiteSpace(await Git(tree, ct, "--literal-pathspecs", "ls-files", "--others", "--ignored", "--exclude-standard", "--", relative)))
            return ToolResult.Fail("Ignored source file.");
        guard.ResolveForWrite(path);
        Directory.CreateDirectory(Path.GetDirectoryName(dest)!);
        using var stream = new FileStream(dest, exists ? FileMode.Open : FileMode.CreateNew, FileAccess.ReadWrite, FileShare.None);
        if (original != null)
        {
            if (stream.Length != original.Length) return ToolResult.Fail("Destination changed.");
            var current = new byte[original.Length];
            stream.ReadExactly(current);
            if (!current.AsSpan().SequenceEqual(original)) return ToolResult.Fail("Destination changed.");
            stream.Position = 0;
        }
        stream.Write(bytes);
        stream.SetLength(bytes.Length);
        return ToolResult.Ok($"Imported {relative}. Run project checks in the main checkout.");
    }
}
