using System.Collections.Concurrent;

namespace ConexyAI.Service;

/// <summary>
/// Синглтон-реестр живых команд: одна запись на прогон. Сам реестр потокобезопасен, а состояние
/// команды живёт на объекте <see cref="TeamExecution"/>, поэтому прогоны не видят чужих помощников,
/// токенов и доски, а завершённый прогон не оставляет после себя записей.
/// </summary>
public sealed class TeamExecutionRegistry : ITeamExecutionRegistry
{
    private readonly ConcurrentDictionary<Guid, TeamExecution> _executions = new();
    // GetOrCreate — редкая операция (запуск/повторный spawn команды), поэтому простая блокировка
    // вокруг проверки и замены записи: она дешевле и понятнее, чем CAS-цикл.
    private readonly object _gate = new();

    public TeamExecution GetOrCreate(Guid taskId, Func<CancellationTokenSource> ctsFactory)
    {
        ArgumentNullException.ThrowIfNull(ctsFactory);

        TeamExecution created;
        TeamExecution? stale;
        lock (_gate)
        {
            if (_executions.TryGetValue(taskId, out var existing)
                && !existing.IsDisposed
                && !existing.Cts.IsCancellationRequested)
            {
                // RE_SPAWN: живая команда продолжается — отчёты и доска не теряются.
                return existing;
            }

            created = new TeamExecution(taskId, ctsFactory());
            if (existing is not null)
            {
                // RE_SPAWN после отмены (например, упёрлись в жёсткий предел команды): это тот же
                // прогон, поэтому уже израсходованные помощниками токены продолжают учитываться —
                // иначе лимит бюджета можно было бы обойти повторным spawn_agents.
                created.AddTokens(existing.TokensSpent);
            }

            _executions[taskId] = created;
            stale = existing;
        }

        // Отменённую/освобождённую команду освобождаем, а не копим: старые помощники не должны
        // продолжить работу в новой команде и не должны оставить висящие токены. Dispose вынесен
        // из блокировки — Cancel синхронно вызывает зарегистрированные колбэки.
        stale?.Dispose();
        return created;
    }

    public TeamExecution? Find(Guid taskId) =>
        _executions.TryGetValue(taskId, out var execution) ? execution : null;

    public bool TryRemove(Guid taskId, out TeamExecution execution)
    {
        if (_executions.TryRemove(taskId, out var found))
        {
            execution = found;
            return true;
        }

        execution = null!;
        return false;
    }

    public bool Remove(Guid taskId)
    {
        if (!_executions.TryRemove(taskId, out var execution))
            return false;
        execution.Dispose();
        return true;
    }

    public int ActiveCount => _executions.Count;
}
