using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using ConexyAI.Configuration;
using ConexyAI.Contract;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Options;

namespace ConexyAI.Service;

// AGENT_HOOKS: добавлено 2026-10-04 — хуки проекта. Пользователь кладёт в корень рабочей области
// .conexy/hooks.json, и его команды запускаются на события агента (before_task, after_file_change,
// on_error, after_task). Это НЕ git-хуки: git-хуки в песочнице намеренно выключены (защита), а здесь
// команды пользователя выполняются в изолированной песочнице как автоматизация.
//
// HOOK_TRUST: добавлено 2026-11-29 — файл приходит из репозитория, то есть его содержимое недоверенное
// по умолчанию. Теперь вместе с разобранными командами хранится SHA-256 содержимого файла
// (ContentHash), а выполнение требует сохранённого согласия пользователя для пары
// «воркспейс + хэш» (см. IAgentHooksService.IsTrustedAsync и AgentHookTrustStore).
public sealed record AgentHooks(IReadOnlyDictionary<string, IReadOnlyList<string>> Events, string ContentHash);

public interface IAgentHooksService
{
    /// <summary>Loads <c>.conexy/hooks.json</c> for the chat workspace, or <c>null</c> when there are no hooks.</summary>
    Task<AgentHooks?> LoadAsync(Guid chatId, CancellationToken ct = default);

    /// <summary>Разбирает содержимое hooks.json (например, присланное десктопом); null — хуков нет.</summary>
    AgentHooks? Parse(string? content);

    IReadOnlyList<string> CommandsFor(AgentHooks hooks, string eventName);

    /// <summary>Replaces <c>{name}</c> placeholders with shell-quoted values.</summary>
    string Substitute(string command, IReadOnlyDictionary<string, string> values);

    // HOOK_TRUST: добавлено 2026-11-29 — согласие пользователя на автоматические хуки проекта.
    /// <summary>
    /// Подтверждено ли пользователем содержимое хуков для рабочей области этого чата (постоянно).
    /// False — команды из репозитория запускать нельзя, пока пользователь явно не разрешит.
    /// </summary>
    Task<bool> IsTrustedAsync(Guid userId, Guid chatId, AgentHooks hooks, CancellationToken ct = default);

    /// <summary>Запоминает явное согласие пользователя на это содержимое хуков этого воркспейса.</summary>
    Task MarkTrustedAsync(Guid userId, Guid chatId, AgentHooks hooks, CancellationToken ct = default);
}

public class ConexyAgentHooksService : IAgentHooksService
{
    public const string HooksFile = ".conexy/hooks.json";
    public static readonly string[] KnownEvents = { "before_task", "after_file_change", "on_error", "after_task" };
    public const int MaxHooksPerEvent = 10;
    public const int MaxCommandLength = 2000;

    private readonly IConexyWorkspaceService _workspace;
    private readonly AgentHookTrustStore _trust;

    // Параметры со значениями по умолчанию: DI подставляет опции и логгер, а существующие тесты,
    // создающие сервис одним аргументом, продолжают компилироваться и получают хранилище по умолчанию
    // (подкаталог корня воркспейсов — тот же, что и в бою).
    public ConexyAgentHooksService(
        IConexyWorkspaceService workspace,
        IOptions<WorkspaceOptions>? options = null,
        ILogger<ConexyAgentHooksService>? logger = null)
    {
        _workspace = workspace;
        var configured = options?.Value.HookTrustPath;
        var trustDir = string.IsNullOrWhiteSpace(configured)
            ? Path.Combine(workspace.WorkspacesRoot, ".agent-hook-trust")
            : Path.GetFullPath(configured);
        _trust = new AgentHookTrustStore(trustDir, logger);
    }

    public async Task<AgentHooks?> LoadAsync(Guid chatId, CancellationToken ct = default)
    {
        // No workspace yet means no hooks file (and reading would create an empty directory).
        if (_workspace.GetTaskWorkspacePathIfExists(chatId) is null)
            return null;

        FileReadResult read;
        try
        {
            read = await _workspace.ReadFileAsync(chatId, HooksFile, ct);
        }
        catch (OperationCanceledException) when (ct.IsCancellationRequested)
        {
            throw;
        }
        catch
        {
            return null;
        }

        return read.Success ? Parse(read.Content) : null;
    }

    public AgentHooks? Parse(string? content)
    {
        if (string.IsNullOrWhiteSpace(content))
            return null;

        try
        {
            using var doc = JsonDocument.Parse(content);
            var root = doc.RootElement;
            if (root.ValueKind != JsonValueKind.Object)
                return null;

            // Accept both { "before_task": [...] } and { "hooks": { "before_task": [...] } }.
            if (root.TryGetProperty("hooks", out var nested) && nested.ValueKind == JsonValueKind.Object)
                root = nested;

            var events = new Dictionary<string, IReadOnlyList<string>>(StringComparer.OrdinalIgnoreCase);
            foreach (var property in root.EnumerateObject())
            {
                if (!KnownEvents.Contains(property.Name, StringComparer.OrdinalIgnoreCase))
                    continue;

                var commands = ReadCommands(property.Value);
                if (commands.Count > 0)
                    events[property.Name] = commands;
            }

            return events.Count == 0 ? null : new AgentHooks(events, ContentHash(content));
        }
        catch (JsonException)
        {
            return null;
        }
    }

    public IReadOnlyList<string> CommandsFor(AgentHooks hooks, string eventName) =>
        hooks.Events.TryGetValue(eventName, out var commands) ? commands : Array.Empty<string>();

    public string Substitute(string command, IReadOnlyDictionary<string, string> values)
    {
        var result = command;
        foreach (var (key, value) in values)
            result = result.Replace("{" + key + "}", ShellQuote(value), StringComparison.Ordinal);
        return result;
    }

    public Task<bool> IsTrustedAsync(Guid userId, Guid chatId, AgentHooks hooks, CancellationToken ct = default) =>
        _trust.IsTrustedAsync(TrustKey(userId, chatId, hooks.ContentHash), ct);

    public Task MarkTrustedAsync(Guid userId, Guid chatId, AgentHooks hooks, CancellationToken ct = default) =>
        _trust.TrustAsync(TrustKey(userId, chatId, hooks.ContentHash), ct);

    private string TrustKey(Guid userId, Guid chatId, string contentHash)
    {
        // Воркспейс — папка чата. Если её ещё нет (например, хуки пришли с ПК), доверие всё равно
        // привязываем к чату, чтобы оно не «переехало» в чужой воркспейс.
        var workspace = _workspace.GetTaskWorkspacePathIfExists(chatId) ?? "chat:" + chatId.ToString("N");
        return AgentHookTrustStore.TrustKey(userId, workspace, contentHash);
    }

    private static string ContentHash(string content) =>
        Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(content))).ToLowerInvariant();

    private static IReadOnlyList<string> ReadCommands(JsonElement element)
    {
        var list = new List<string>();

        if (element.ValueKind == JsonValueKind.String)
        {
            var single = element.GetString();
            if (!string.IsNullOrWhiteSpace(single) && single.Length <= MaxCommandLength)
                list.Add(single.Trim());
        }
        else if (element.ValueKind == JsonValueKind.Array)
        {
            foreach (var item in element.EnumerateArray())
            {
                if (item.ValueKind != JsonValueKind.String) continue;
                var command = item.GetString();
                if (string.IsNullOrWhiteSpace(command) || command.Length > MaxCommandLength) continue;
                list.Add(command.Trim());
                if (list.Count >= MaxHooksPerEvent) break;
            }
        }

        return list;
    }

    // Single-quote the value so a path with spaces is one argument; embedded quotes are escaped.
    private static string ShellQuote(string value) => "'" + (value ?? string.Empty).Replace("'", "'\\''") + "'";
}
