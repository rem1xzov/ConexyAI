using System.Collections.Concurrent;

namespace ConexyAI.Service.Device;

// VISUAL_DESKTOP: результат диалога «+ Добавить рабочее пространство…» на ПК. Диалог может быть
// открыт сколько угодно долго, поэтому веб не угадывает по таймауту, а опрашивает это состояние:
// пока диалог открыт — Pending, после выбора/отмены — готовый исход (проект/отмена/ошибка).
//
// WORKSPACE_ADD_DISCONNECT: добавлено 2026-11-29 — «ожидание» теперь явное состояние запроса, а не
// просто отсутствие результата. Раньше, если клиент на ПК умирал или терял соединение с открытым
// диалогом, исхода не приходило никогда: GET /api/device/workspace/result вечно отвечал pending, а
// окно навсегда оставалось в состоянии «Добавляю…» и не давало повторить. Теперь OnDisconnectedAsync
// хаба завершает незавершённый запрос ошибкой «связь с ПК потеряна» (FailPending), и опрос сразу
// получает готовый исход. Исход, пришедший раньше отключения, не перетирается.
public sealed record WorkspaceAddOutcome(
    bool Pending,
    string? ProjectId,
    string? ProjectName,
    bool Cancelled,
    string? Error,
    DateTime AtUtc);

public interface IDeviceWorkspaceResults
{
    /// <summary>
    /// Начинает новый запрос: прошлый исход забывается, опрос снова видит «ожидание». Возвращает
    /// идентификатор запроса — по нему отключение ПК завершает именно текущий запрос.
    /// </summary>
    long Begin(Guid userId);

    /// <summary>
    /// Клиент на ПК закрыл диалог и сообщил исход. Если запрос уже был завершён ошибкой отключения
    /// (<see cref="FailPending"/>), успешный исход всё равно принимается: он мог прийти раньше, чем
    /// сервер обработал разрыв, и не должен теряться.
    /// </summary>
    void Report(Guid userId, string? projectId, string? projectName, bool cancelled, string? error);

    /// <summary>
    /// ПК отключился: если запрос ещё ждёт исхода — завершает его ошибкой и возвращает true.
    /// Завершённый запрос (успех/отмена/ошибка) не трогает: исход, пришедший раньше, важнее.
    /// </summary>
    bool FailPending(Guid userId, string error);

    /// <summary>Последний исход (null — запрос ещё ждёт исхода, не было запроса или исход истёк).</summary>
    WorkspaceAddOutcome? Get(Guid userId);

    /// <summary>Сбрасывает прошлый исход и ожидание (совместимость со старым вызовом).</summary>
    void Clear(Guid userId);
}

public sealed class DeviceWorkspaceResults : IDeviceWorkspaceResults
{
    // WORKSPACE_ADD_DISCONNECT: один текст на оба места (хаб и контроллер), чтобы пользователь видел
    // внятную причину, а не бесконечное «Добавляю…».
    public const string DisconnectedError =
        "Связь с ПК потеряна: диалог выбора папки закрылся. Проверь клиент Conexy на ПК (он мог перезапуститься или потерять интернет) и попробуй снова.";

    // Исход живёт недолго: веб забирает его сразу после закрытия диалога. Ожидание под TTL не
    // попадает — диалог может быть открыт сколько угодно, а завершает его либо ПК, либо разрыв.
    private static readonly TimeSpan Ttl = TimeSpan.FromMinutes(10);

    private sealed class State
    {
        public readonly object Sync = new();
        public long Request;
        public bool Pending;
        public WorkspaceAddOutcome? Outcome;
    }

    private readonly ConcurrentDictionary<Guid, State> _states = new();

    public long Begin(Guid userId)
    {
        var state = _states.GetOrAdd(userId, _ => new State());
        lock (state.Sync)
        {
            state.Request++;
            state.Pending = true;
            state.Outcome = null;
            return state.Request;
        }
    }

    public void Report(Guid userId, string? projectId, string? projectName, bool cancelled, string? error)
    {
        var state = _states.GetOrAdd(userId, _ => new State());
        lock (state.Sync)
        {
            state.Pending = false;
            state.Outcome = new WorkspaceAddOutcome(false, projectId, projectName, cancelled, error, DateTime.UtcNow);
        }
        Prune();
    }

    public bool FailPending(Guid userId, string error)
    {
        if (!_states.TryGetValue(userId, out var state))
            return false;

        lock (state.Sync)
        {
            if (!state.Pending)
                return false;
            state.Pending = false;
            state.Outcome = new WorkspaceAddOutcome(false, null, null, false, error, DateTime.UtcNow);
            return true;
        }
    }

    public WorkspaceAddOutcome? Get(Guid userId)
    {
        if (!_states.TryGetValue(userId, out var state))
            return null;

        lock (state.Sync)
        {
            if (state.Pending)
                return null;
            if (state.Outcome is null)
                return null;
            if (DateTime.UtcNow - state.Outcome.AtUtc > Ttl)
            {
                state.Outcome = null;
                return null;
            }
            return state.Outcome;
        }
    }

    public void Clear(Guid userId)
    {
        if (!_states.TryGetValue(userId, out var state))
            return;
        lock (state.Sync)
        {
            state.Request++;
            state.Pending = false;
            state.Outcome = null;
        }
    }

    private void Prune()
    {
        var cutoff = DateTime.UtcNow - Ttl;
        foreach (var pair in _states)
        {
            lock (pair.Value.Sync)
            {
                // Ожидающие запросы не убираем: диалог может быть открыт долго, а завершит его ПК
                // или разрыв соединения. Чистим только давно истёкшие исходы.
                if (!pair.Value.Pending && pair.Value.Outcome is { } outcome && outcome.AtUtc < cutoff)
                    _states.TryRemove(pair.Key, out _);
            }
        }
    }
}
