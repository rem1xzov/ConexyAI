using System.Security.Cryptography;
using System.Text.Json;

namespace ConexyAI.Desktop.Mcp;

/// <summary>
/// MCP_TRUST: проектный <c>mcp.json</c> — это конфиг из репозитория, то есть чужой код и чужие адреса.
/// Локальная запись запускает команду на ПК, удалённая получает чат и его данные. Поэтому серверы из
/// проектного файла подключаются только после явного подтверждения — как хуки проекта
/// (<c>HookTrust</c>): папка доверяется один раз, хеш файла запоминается. Изменился mcp.json —
/// доверие сбрасывается и подтверждение спрашивается снова.
/// </summary>
public static class McpTrust
{
    private static readonly object Sync = new();
    private static readonly JsonSerializerOptions Json = new() { WriteIndented = true };

    /// <summary>CONEXY_MCP_TRUST_FILE — свой файл доверия (тесты, изолированные профили).</summary>
    internal static string FilePath =>
        Environment.GetEnvironmentVariable("CONEXY_MCP_TRUST_FILE") is { Length: > 0 } custom
            ? custom
            : Path.Combine(ProjectStore.ConfigDir, "trusted-mcp.json");

    public static string Hash(string path)
    {
        try
        {
            using var stream = File.OpenRead(path);
            return Convert.ToHexString(SHA256.HashData(stream)).ToLowerInvariant();
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            return string.Empty;
        }
    }

    public static bool IsTrusted(string? root, string hash)
    {
        // CONEXY_TRUST_MCP=1 — для selftest и CI, где подтвердить некому.
        if (Environment.GetEnvironmentVariable("CONEXY_TRUST_MCP") == "1")
            return true;
        if (hash.Length == 0 || string.IsNullOrWhiteSpace(root))
            return false;
        try
        {
            lock (Sync)
            {
                return Load().TryGetValue(Normalize(root), out var stored)
                       && stored.Equals(hash, StringComparison.OrdinalIgnoreCase);
            }
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or JsonException)
        {
            return false;
        }
    }

    public static void Trust(string root, string hash)
    {
        if (hash.Length == 0)
            return;
        lock (Sync)
        {
            var map = Load();
            map[Normalize(root)] = hash;
            Write(map);
        }
    }

    public static bool Forget(string root)
    {
        lock (Sync)
        {
            var map = Load();
            if (!map.Remove(Normalize(root)))
                return false;
            Write(map);
            return true;
        }
    }

    private static Dictionary<string, string> Load()
    {
        try
        {
            return File.Exists(FilePath)
                ? JsonSerializer.Deserialize<Dictionary<string, string>>(File.ReadAllText(FilePath)) ?? []
                : [];
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or JsonException)
        {
            return [];
        }
    }

    private static void Write(Dictionary<string, string> map)
    {
        Directory.CreateDirectory(Path.GetDirectoryName(FilePath)!);
        ClientConfig.WriteOwnerOnly(FilePath, JsonSerializer.Serialize(map, Json));
    }

    private static string Normalize(string root) =>
        Path.TrimEndingDirectorySeparator(Path.GetFullPath(root))
            .Replace('\\', '/')
            .ToLowerInvariant();
}
