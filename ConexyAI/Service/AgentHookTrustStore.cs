using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using Microsoft.Extensions.Logging;

namespace ConexyAI.Service;

// HOOK_TRUST: добавлено 2026-11-29 — постоянное согласие пользователя на автоматические хуки проекта.
//
// Угроза: .conexy/hooks.json приходит из репозитория (его может написать кто угодно — автор шаблона,
// коллега, сгенерированный код), а команды из него раньше выполнялись в песочнице БЕЗ подтверждения:
// достаточно открыть чужой проект, чтобы его код запустился на сервере. Теперь «доверие» выдаётся
// явно пользователем на КОНКРЕТНОЕ содержимое файла и запоминается. Доверие привязано к:
//   • пользователю (один пользователь не «доверяет» за другого),
//   • воркспейсу (чату) — доверие к репозиторию не переносится на другой,
//   • SHA-256 содержимого hooks.json — любая правка файла требует нового согласия.
//
// Хранилище намеренно лежит ВНЕ папки воркспейса: внутри воркспейса файл мог бы переписать агент
// (или код, который агент запустил). Формат — один небольшой JSON, запись атомарная (temp + rename).
public sealed class AgentHookTrustStore
{
    private const int Version = 1;

    // Старые согласия чистим: файл не должен расти бесконечно, а «доверие», выданное полгода назад
    // для давно изменённого репозитория, ценности не имеет.
    private static readonly TimeSpan MaxAge = TimeSpan.FromDays(180);
    private const int MaxEntries = 5000;

    private readonly string _filePath;
    private readonly ILogger? _logger;
    private readonly SemaphoreSlim _gate = new(1, 1);
    private readonly Dictionary<string, DateTime> _entries = new(StringComparer.Ordinal);
    private bool _loaded;
    // Каталог может быть недоступен (права, только для чтения): тогда доверие не сохранится и хуки
    // будут требовать согласия каждый раз — это безопасный отказ, а не повод падать всему прогону.
    private readonly bool _storageAvailable;

    public AgentHookTrustStore(string directory, ILogger? logger = null)
    {
        _filePath = Path.Combine(directory, "hook-trust.json");
        _logger = logger;
        try
        {
            Directory.CreateDirectory(directory);
            _storageAvailable = true;
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or ArgumentException or NotSupportedException)
        {
            _logger?.LogError(ex, "Hook trust directory {Directory} is unavailable; hook consents will not persist.", directory);
        }
    }

    /// <summary>
    /// Ключ доверия: пользователь + нормализованный путь воркспейса + хэш содержимого hooks.json.
    /// Хэшируем, чтобы в файле не было путей и чтобы сравнение было постоянной длины.
    /// </summary>
    public static string TrustKey(Guid userId, string workspacePath, string contentHash)
    {
        var normalized = (workspacePath ?? string.Empty).Replace('\\', '/').TrimEnd('/');
        if (OperatingSystem.IsWindows())
            normalized = normalized.ToLowerInvariant();
        var material = $"{userId:N}\n{normalized}\n{contentHash}";
        return Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(material))).ToLowerInvariant();
    }

    /// <summary>True — это содержимое хуков уже подтверждено пользователем для этого воркспейса.</summary>
    public async Task<bool> IsTrustedAsync(string key, CancellationToken ct = default)
    {
        await _gate.WaitAsync(ct);
        try
        {
            await LoadOnceAsync(ct);
            if (!_entries.TryGetValue(key, out var approvedAt))
                return false;
            return DateTime.UtcNow - approvedAt <= MaxAge;
        }
        finally
        {
            _gate.Release();
        }
    }

    /// <summary>Запоминает согласие пользователя. Сбой записи не бросает: тогда спросим ещё раз.</summary>
    public async Task TrustAsync(string key, CancellationToken ct = default)
    {
        await _gate.WaitAsync(ct);
        try
        {
            await LoadOnceAsync(ct);
            _entries[key] = DateTime.UtcNow;
            Prune();
            await SaveAsync(ct);
        }
        finally
        {
            _gate.Release();
        }
    }

    private async Task LoadOnceAsync(CancellationToken ct)
    {
        if (_loaded)
            return;
        _loaded = true;

        try
        {
            if (!File.Exists(_filePath))
                return;

            await using var stream = File.OpenRead(_filePath);
            using var doc = await JsonDocument.ParseAsync(stream, cancellationToken: ct);
            if (doc.RootElement.ValueKind != JsonValueKind.Object
                || !doc.RootElement.TryGetProperty("entries", out var entries)
                || entries.ValueKind != JsonValueKind.Object)
                return;

            foreach (var entry in entries.EnumerateObject())
            {
                if (entry.Value.ValueKind != JsonValueKind.String)
                    continue;
                if (DateTime.TryParse(entry.Value.GetString(), null,
                        System.Globalization.DateTimeStyles.RoundtripKind, out var approvedAt))
                    _entries[entry.Name] = approvedAt;
            }

            Prune();
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or JsonException)
        {
            // Битый или недоступный файл — доверия нет ни к чему: спросим пользователя заново.
            _entries.Clear();
            _logger?.LogWarning(ex, "Hook trust store {Path} could not be read; hooks will require approval again.", _filePath);
        }
    }

    private async Task SaveAsync(CancellationToken ct)
    {
        if (!_storageAvailable)
            return;

        // Ошибка записи не должна отменять уже принятое решение пользователя в текущем прогоне:
        // согласие действует в памяти до перезапуска, просто в следующий раз спросим снова.
        try
        {
            var payload = new
            {
                version = Version,
                entries = _entries.ToDictionary(pair => pair.Key, pair => pair.Value.ToString("O"))
            };
            var json = JsonSerializer.Serialize(payload);
            var temp = _filePath + "." + Guid.NewGuid().ToString("N") + ".tmp";
            await File.WriteAllTextAsync(temp, json, ct);
            File.Move(temp, _filePath, overwrite: true);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            _logger?.LogWarning(ex, "Hook trust store {Path} could not be written; approval is not persisted.", _filePath);
        }
    }

    private void Prune()
    {
        var cutoff = DateTime.UtcNow - MaxAge;
        foreach (var key in _entries.Where(pair => pair.Value < cutoff).Select(pair => pair.Key).ToList())
            _entries.Remove(key);

        // Переполнение — удаляем самые старые согласия (обычно их единицы).
        if (_entries.Count > MaxEntries)
        {
            foreach (var key in _entries.OrderBy(pair => pair.Value).Take(_entries.Count - MaxEntries).Select(pair => pair.Key).ToList())
                _entries.Remove(key);
        }
    }
}
