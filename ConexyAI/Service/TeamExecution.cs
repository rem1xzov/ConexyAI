using System.Collections.Concurrent;

namespace ConexyAI.Service;

// ORCHESTRA_STATE: состояние одной команды помощников. Раньше эти данные лежали в статических
// ConcurrentDictionary на ConexyAgentRunner и переживали прогон; теперь они живут на объекте
// прогона и исчезают вместе с ним. Никакого общего для процесса изменяемого состояния у команды нет.

/// <summary>
/// Состояние одной команды помощников — принадлежит прогону, а не процессу. Создаётся
/// <see cref="ITeamExecutionRegistry"/> при запуске команды и освобождается при её завершении.
/// </summary>
public sealed class TeamExecution : IDisposable
{
    private long _tokensSpent;
    private int _disposed;

    public TeamExecution(Guid taskId, CancellationTokenSource cts)
    {
        TaskId = taskId;
        Cts = cts ?? throw new ArgumentNullException(nameof(cts));
    }

    public Guid TaskId { get; }

    /// <summary>Токен всей команды: отменяет фоновых помощников при завершении/перерасходе лимита.</summary>
    public CancellationTokenSource Cts { get; }

    /// <summary>Помощники этой команды — по ним ведущий видит статусы и отчёты.</summary>
    public List<TeamWorker> Workers { get; } = new();

    /// <summary>TEAM_SUPERVISION: сообщения/алерты помощников, которые ведущий обязан увидеть.</summary>
    public ConcurrentQueue<string> LeadInbox { get; } = new();

    /// <summary>ORCHESTRA: общая доска сообщений команды. Живёт ровно столько же, сколько прогон.</summary>
    public ConcurrentQueue<TeamMessage> Board { get; } = new();

    /// <summary>ORCHESTRA_WATCH: активность помощников: agentId -> последнее действие.</summary>
    public ConcurrentDictionary<string, DateTime> WorkerActivity { get; } = new(StringComparer.Ordinal);

    /// <summary>ORCHESTRA_WATCH: чем помощник занимался в последний раз (agentId -> метка).</summary>
    public ConcurrentDictionary<string, string> WorkerLabels { get; } = new(StringComparer.Ordinal);

    public DateTime StartedAt { get; } = DateTime.UtcNow;

    /// <summary>RE_SPAWN: время последнего запуска партии — от него считается жёсткий предел.</summary>
    public DateTime LastSpawnAt { get; private set; } = DateTime.UtcNow;

    /// <summary>Сторож уже запущен — второй раз не поднимаем.</summary>
    public bool WatchdogStarted { get; set; }

    /// <summary>SUBAGENT_AUTONOMY: сколько токенов израсходовала команда.</summary>
    public long TokensSpent => Interlocked.Read(ref _tokensSpent);

    /// <summary>Команда уже снята/освобождена.</summary>
    public bool IsDisposed => Volatile.Read(ref _disposed) != 0;

    public void MarkSpawn() => LastSpawnAt = DateTime.UtcNow;

    public void AddTokens(long billed)
    {
        if (billed > 0)
            Interlocked.Add(ref _tokensSpent, billed);
    }

    /// <summary>Отмечает прогресс помощника. Нет живого прогона — некуда писать, и утечки нет.</summary>
    public void TouchWorker(string agentId, string? label = null)
    {
        WorkerActivity[agentId] = DateTime.UtcNow;
        if (label is { Length: > 0 })
            WorkerLabels[agentId] = label;
    }

    /// <summary>Последняя активность помощника или <c>null</c>, если он ещё ничего не делал.</summary>
    public DateTime? LastWorkerActivity(string agentId) =>
        WorkerActivity.TryGetValue(agentId, out var seen) ? seen : null;

    /// <summary>Метка последнего действия помощника или <c>null</c>.</summary>
    public string? WorkerLabel(string agentId) =>
        WorkerLabels.TryGetValue(agentId, out var label) ? label : null;

    /// <summary>
    /// Освобождает всё состояние прогона: отменяет и освобождает токены команды и помощников.
    /// Идемпотентно — вызывается и после дренажа, и на аварийных путях (отмена/исключение).
    /// </summary>
    public void Dispose()
    {
        if (Interlocked.Exchange(ref _disposed, 1) != 0)
            return;

        try { Cts.Cancel(); } catch (ObjectDisposedException) { }
        foreach (var worker in Workers.ToArray())
        {
            try { worker.Cts?.Cancel(); } catch (ObjectDisposedException) { }
        }

        Cts.Dispose();

        foreach (var worker in Workers.ToArray())
        {
            var cts = worker.Cts;
            if (cts is null)
                continue;
            if (worker.Job is null || worker.Job.IsCompleted)
            {
                cts.Dispose();
                continue;
            }
            // Помощник ещё дорабатывает отмену — освобождаем его токен, когда он действительно закончит.
            worker.Job.ContinueWith(
                _ => cts.Dispose(),
                CancellationToken.None,
                TaskContinuationOptions.ExecuteSynchronously,
                TaskScheduler.Default);
        }
    }
}

/// <summary>ORCHESTRA: помощник одной команды и его состояние.</summary>
public sealed class TeamWorker(string id, string role)
{
    public string Id { get; } = id;
    public string Role { get; } = role;

    // TEAM_FOLLOW_UP: задание и область нужны, чтобы продолжить работу помощника без пересборки команды.
    public string Brief { get; set; } = string.Empty;
    public IReadOnlyList<string> Scope { get; set; } = [];
    public Task? Job { get; set; }
    public string? Report { get; set; }
    public bool Failed { get; set; }
    public bool Cancelled { get; set; }

    // TEAM_SUPERVISION: журнал всех действий, счётчик циклов и живой inbox команд от ведущего.
    public TeamMonitor Monitor { get; } = new();
    public ConcurrentQueue<string> Inbox { get; } = new();
    public bool LoopSuspected { get; set; }

    /// <summary>ORCHESTRA_WATCH: последняя активность помощника — по ней видно зависание.</summary>
    public DateTime LastActivityUtc { get; set; } = DateTime.UtcNow;

    /// <summary>ORCHESTRA_WATCH: чем он занимался в последний раз — это видит ведущий.</summary>
    public string? LastLabel { get; set; }

    /// <summary>ORCHESTRA_WATCH: отдельная отмена, чтобы убить только застрявшего.</summary>
    public CancellationTokenSource? Cts { get; set; }

    /// <summary>Начало работы — чтобы в отчёте была длительность, а не только «работает».</summary>
    public DateTime StartedAt { get; set; } = DateTime.UtcNow;
}

/// <summary>ORCHESTRA: сообщение на общую доску команды.</summary>
public sealed record TeamMessage(string From, string To, string Text);
