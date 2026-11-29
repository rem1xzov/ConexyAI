using System.Collections.Concurrent;

namespace ConexyAI.Service.Device;

// VISUAL_DESKTOP: результат диалога «+ Добавить рабочее пространство…» на ПК. Диалог может быть
// открыт сколько угодно долго, поэтому веб не угадывает по таймауту, а опрашивает это состояние:
// пока диалог открыт — Pending, после выбора/отмены — готовый исход (проект/отмена/ошибка).
public sealed record WorkspaceAddOutcome(
    bool Pending,
    string? ProjectId,
    string? ProjectName,
    bool Cancelled,
    string? Error,
    DateTime AtUtc);

public interface IDeviceWorkspaceResults
{
    /// <summary>Клиент на ПК закрыл диалог и сообщил исход.</summary>
    void Report(Guid userId, string? projectId, string? projectName, bool cancelled, string? error);

    /// <summary>Последний исход (null — ещё не было или истёк); Pending в результате не бывает.</summary>
    WorkspaceAddOutcome? Get(Guid userId);

    /// <summary>Сбрасывает прошлый исход перед новым запросом, чтобы опрос не получил старый.</summary>
    void Clear(Guid userId);
}

public sealed class DeviceWorkspaceResults : IDeviceWorkspaceResults
{
    // Исход живёт недолго: веб забирает его сразу после закрытия диалога.
    private static readonly TimeSpan Ttl = TimeSpan.FromMinutes(10);
    private readonly ConcurrentDictionary<Guid, WorkspaceAddOutcome> _outcomes = new();

    public void Report(Guid userId, string? projectId, string? projectName, bool cancelled, string? error)
    {
        _outcomes[userId] = new WorkspaceAddOutcome(false, projectId, projectName, cancelled, error, DateTime.UtcNow);
        Prune();
    }

    public WorkspaceAddOutcome? Get(Guid userId)
    {
        if (!_outcomes.TryGetValue(userId, out var outcome))
            return null;
        if (DateTime.UtcNow - outcome.AtUtc > Ttl)
        {
            _outcomes.TryRemove(userId, out _);
            return null;
        }
        return outcome;
    }

    public void Clear(Guid userId) => _outcomes.TryRemove(userId, out _);

    private void Prune()
    {
        var cutoff = DateTime.UtcNow - Ttl;
        foreach (var pair in _outcomes)
        {
            if (pair.Value.AtUtc < cutoff)
                _outcomes.TryRemove(pair.Key, out _);
        }
    }
}
