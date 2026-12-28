using System.Text.RegularExpressions;

namespace ConexyAI.Service;

// Per run. Only restore a single tracked source file, never a project tree.
internal sealed class RepairRecovery
{
    private string? _command, _path, _greenCommand;
    private byte[]? _last, _best;
    private bool _dirty, _unsafe;
    private int _score = int.MaxValue, _stale, _attempts;
    private readonly Queue<string> _states = new();
    public bool Diagnose { get; private set; }
    public bool Exhausted { get; private set; }

    private static byte[]? Snapshot(string path)
    {
        var info = new FileInfo(path);
        if (!info.Exists || info.Length > 512 * 1024 || info.Attributes.HasFlag(FileAttributes.ReparsePoint))
            return null;
        var bytes = File.ReadAllBytes(path);
        return WorkspaceFileSafety.IsBinary(bytes) ? null : bytes;
    }

    public void BeforeEdit(string? root, string? target)
    {
        if (_unsafe) return;
        if (root == null || target == null) { _unsafe = true; return; }
        try
        {
            var path = WorkspaceJail.Resolve(root, target);
            if (_path != null && (_path != path || _last == null || Snapshot(path)?.SequenceEqual(_last) != true))
                _unsafe = true;
            _path = path;
        }
        catch (Exception) { _unsafe = true; }
    }

    public string? Edited()
    {
        _dirty = true;
        if (_unsafe || _path == null) return null;
        try { _last = Snapshot(_path); }
        catch (Exception) { _unsafe = true; return null; }
        if (_last == null) { _unsafe = true; return null; }
        if (_command == null) return null;

        // Detect A/B/A/B oscillation between failed checks, even across tool aliases.
        _states.Enqueue(Convert.ToHexString(System.Security.Cryptography.SHA256.HashData(_last)));
        if (_states.Count < 4) return null;
        var states = _states.ToArray();
        _states.Dequeue();
        if (states[0] != states[2] || states[1] != states[3]) return null;
        _states.Clear();
        Exhausted = ++_attempts >= 2;
        Diagnose = !Exhausted;
        return "Repeated file states after a failed check. Stop toggling edits. Read the source, trace a counterexample and change the algorithm.";
    }

    private bool Restore(string? root)
    {
        if (_unsafe || root == null || _path == null || _best == null || _last == null ||
            _last.SequenceEqual(_best)) return false;
        try
        {
            if (WorkspaceJail.Resolve(root, Path.GetRelativePath(root, _path)) != _path) return false;
            using var stream = new FileStream(_path, FileMode.Open, FileAccess.ReadWrite, FileShare.None);
            if (stream.Length != _last.Length) return false;
            var current = new byte[_last.Length];
            stream.ReadExactly(current);
            if (!current.SequenceEqual(_last)) return false;
            var temp = _path + "." + Guid.NewGuid().ToString("N") + ".repair";
            try
            {
                using (var staged = new FileStream(temp, FileMode.CreateNew, FileAccess.Write, FileShare.None))
                {
                    if (!OperatingSystem.IsWindows())
                        File.SetUnixFileMode(temp, File.GetUnixFileMode(_path));
                    staged.Write(_best);
                }
                stream.Dispose();
                if (Snapshot(_path)?.SequenceEqual(_last) != true) return false;
                File.Replace(temp, _path, null);
            }
            finally { File.Delete(temp); }
            _last = _best;
            return true;
        }
        catch (IOException) { return false; }
        catch (UnauthorizedAccessException) { return false; }
        catch (ArgumentException) { return false; }
        catch (InvalidOperationException) { return false; }
    }

    public void Inspected() => Diagnose = false;

    public string? Check(string? root, string command, bool passed, string output, long tokens = 0)
    {
        if (_command != null && _command != command) return null;
        if (passed)
        {
            _states.Clear();
            _command = null;
            _greenCommand = command;
            _best = _last;
            _score = 0;
            _stale = _attempts = 0;
            _dirty = Diagnose = Exhausted = false;
            return null;
        }
        if (!_dirty) return null;
        _dirty = false;
        if (_command == null && command != _greenCommand)
        {
            _score = int.MaxValue;
            _best = null;
        }
        _command = command;
        var count = Regex.Match(output, @"(?im)\bfail(?:ed)?\s*[:=]?\s*(\d+)\b");
        var score = int.TryParse(count.Groups[1].Value, out var n) && n > 0 ? n : int.MaxValue - 1;
        if (output.Contains("SyntaxError", StringComparison.OrdinalIgnoreCase)) score = int.MaxValue;
        if (score < _score)
        {
            _states.Clear();
            _best = _last;
            _score = score;
            _stale = 0;
        }
        else _stale++;
        // A second regression after rollback can consume many turns on a large context.
        // Stop only on a fresh failed verification without measurable progress.
        var expensiveRetry = _attempts > 0 && _stale > 0 && tokens >= 80000;
        if (_stale < 2 && !expensiveRetry) return null;
        _stale = 0;
        Exhausted = ++_attempts >= 2;
        Diagnose = !Exhausted;
        var state = Restore(root) ? "Restored the best tested snapshot. Discard stale line numbers." : "No files restored.";
        return state + (Exhausted ? " Repair limit reached." :
            " Stop patching the same lines. Read the current source first, trace a minimal failing input, then use a different algorithm or replace the faulty function and rerun the same check.");
    }
}
