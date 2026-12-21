using ConexyAI.Entity;
using Microsoft.AspNetCore.DataProtection;
using System.Security.Cryptography;

namespace ConexyAI.Service;

// A replaceable cache. The database remains authoritative on regenerate, edit and restart.
public sealed class DialogueArchive(IDataProtectionProvider provider, ILogger<DialogueArchive> logger)
{
    internal string DirectoryPath { get; init; } = Path.Combine(
        Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), "ConexyAI", "dialogue-cache");

    private string FileName(Guid user, Guid chat) => Path.Combine(DirectoryPath, $"{user:N}-{chat:N}.bin");

    internal async Task<string> GetAsync(Guid user, Guid chat, IReadOnlyList<ConexyChatMessageEntity> history,
        int count, CancellationToken ct)
    {
        var path = FileName(user, chat);
        var protector = provider.CreateProtector($"Conexy.Dialogue.v1.{user:N}.{chat:N}");
        // Include content, since a regenerated response can retain its original row ID.
        using var hash = IncrementalHash.CreateHash(HashAlgorithmName.SHA256);
        foreach (var row in history.Take(count))
        {
            hash.AppendData(row.Id.ToByteArray());
            hash.AppendData(System.Text.Encoding.UTF8.GetBytes(row.Role + "\n" + row.Content));
        }
        var key = Convert.ToHexString(hash.GetHashAndReset()) + "\n";
        try
        {
            if (File.Exists(path) && new FileInfo(path).Length < 100_000)
            {
                var cached = protector.Unprotect(await File.ReadAllTextAsync(path, ct));
                if (cached.StartsWith(key, StringComparison.Ordinal)) return cached[key.Length..];
            }
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or CryptographicException or FormatException)
        {
            logger.LogDebug(ex, "Rebuilding dialogue cache");
        }
        var text = DialogueDigest.Build(history, count);
        var tmp = path + "." + Guid.NewGuid().ToString("N");
        try
        {
            Directory.CreateDirectory(DirectoryPath);
            await File.WriteAllTextAsync(tmp, protector.Protect(key + text), ct);
            File.Move(tmp, path, true);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or CryptographicException)
        {
            logger.LogDebug(ex, "Dialogue cache unavailable");
        }
        finally { Drop(tmp); }
        return text;
    }

    internal void Remove(Guid user, Guid chat) => Drop(FileName(user, chat));

    private void Drop(string path)
    {
        try { File.Delete(path); }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            logger.LogWarning(ex, "Could not remove dialogue cache");
        }
    }
}
