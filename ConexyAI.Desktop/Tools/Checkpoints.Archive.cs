using System.Security.Cryptography;
using System.Text;
using System.Text.Json;

namespace ConexyAI.Desktop.Tools;

public sealed partial class Checkpoints
{
    private sealed record SavedTurn(string Prompt, DateTime At, Dictionary<string, byte[]?> Originals,
        Dictionary<string, string?> Expected, string[] Untracked);
    private string? archive;
    private byte[]? entropy;
    private const int ArchiveBudget = 32 * 1024 * 1024;

    internal void OpenArchive(string directory)
    {
        if (!OperatingSystem.IsWindows() || _guard == null || _guard.IsInsideRoot(directory)) return;
        entropy = SHA256.HashData(Encoding.UTF8.GetBytes(_guard.Root));
        archive = Path.Combine(directory, Convert.ToHexString(entropy) + ".bin");
        try
        {
            if (!File.Exists(archive) || new FileInfo(archive).Length > ArchiveBudget * 2) return;
            var bytes = ProtectedData.Unprotect(File.ReadAllBytes(archive), entropy, DataProtectionScope.CurrentUser);
            var saved = JsonSerializer.Deserialize<SavedTurn[]>(bytes);
            if (saved == null) return;
            foreach (var item in saved.TakeLast(MaxTurns))
            {
                var turn = new Turn(item.Prompt) { At = item.At };
                foreach (var (file, before) in item.Originals)
                {
                    if (!item.Expected.TryGetValue(file, out var expected)) continue;
                    _guard.ResolveForWrite(file, false);
                    turn.Originals[file] = before;
                    turn.Expected[file] = expected;
                    turn.Bytes += before?.Length ?? 0;
                }
                turn.Untracked.UnionWith(item.Untracked);
                _turns.Add(turn);
            }
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or CryptographicException or JsonException or ToolException)
        {
            _turns.Clear();
            archive = null;
        }
    }

    internal void FinishTurn()
    {
        lock (_sync)
        {
            if (_current == null || _guard == null) return;
            foreach (var file in _current.Originals.Keys)
            {
                if (_current.Expected.ContainsKey(file)) continue;
                try
                {
                    _guard.ResolveForWrite(file, false);
                    _current.Expected[file] = Digest(file);
                }
                catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or ToolException)
                {
                    _current.Untracked.Add(file);
                    _current.Expected[file] = "unknown";
                }
            }
            _current = null;
            SaveArchive();
        }
    }

    private void SaveArchive()
    {
        if (!OperatingSystem.IsWindows() || archive == null) return;
        var tmp = archive + "." + Guid.NewGuid().ToString("N");
        try
        {
            var saved = new List<SavedTurn>();
            long bytes = 0;
            foreach (var turn in _turns.AsEnumerable().Reverse())
            {
                if (turn.Originals.Count == 0) continue;
                if ((bytes += turn.Bytes) > ArchiveBudget) break;
                saved.Add(new(turn.Prompt, turn.At, turn.Originals, turn.Expected, turn.Untracked.ToArray()));
            }
            saved.Reverse();
            var data = ProtectedData.Protect(JsonSerializer.SerializeToUtf8Bytes(saved), entropy, DataProtectionScope.CurrentUser);
            Directory.CreateDirectory(Path.GetDirectoryName(archive)!);
            File.WriteAllBytes(tmp, data);
            File.Move(tmp, archive, true);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or CryptographicException)
        {
            archive = null;
        }
    }
}
