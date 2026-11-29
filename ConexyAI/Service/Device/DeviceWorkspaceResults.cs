using System.Collections.Concurrent;

namespace ConexyAI.Service.Device;

// VISUAL_DESKTOP: результат диалога «+ Добавить рабочее пространство…» на ПК. Диалог может быть
// открыт сколько угодно долго, поэтому веб не угадывает по таймауту, а опрашивает это состояние:
// пока диалог открыт — Pending, после выбора/отмены — готовый исход (проект/отмена/ошибка).
//
// WORKSPACE_ADD_REQUEST: изменено 2026-11-29 — запрос стал адресным. Раньше на пользователя хранился
// один «последний» исход: две вкладки или повторный клик перетирали друг друга, POST не возвращал id,
// поэтому веб гонял setTimeout против события, а при потере события мог прочитать чужой/старый исход.
// Теперь у каждого запроса свой Guid: POST возвращает его браузеру, событие на ПК несёт его же, а
// Report/Get работают только с ним. «Ожидание» — явное состояние конкретного запроса, поэтому разрыв
// связи с ПК может завершить именно его (FailPending), и поздний ответ уже не перетирает исход.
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
    /// Создаёт новый запрос и возвращает его уникальный id. Прошлые запросы не трогает: у каждой
    /// вкладки/повторного клика свой id, поэтому их исходы не смешиваются.
    /// </summary>
    Guid Begin(Guid userId);

    /// <summary>
    /// Клиент на ПК закрыл диалог и сообщил исход. Принимается только для ещё ждущего запроса этого
    /// пользователя: поздний/повторный ответ (после разрыва или уже принятого исхода) возвращает false
    /// и ничего не меняет.
    /// </summary>
    bool Report(Guid userId, Guid requestId, string? projectId, string? projectName, bool cancelled, string? error);

    /// <summary>
    /// ПК отключился: завершает ошибкой ВСЕ ещё ждущие запросы пользователя (несколько вкладок) и
    /// возвращает их id, чтобы хаб разослал исход по каждому. Завершённые запросы не трогает.
    /// </summary>
    IReadOnlyList<Guid> FailPending(Guid userId, string error);

    /// <summary>
    /// Состояние конкретного запроса: Pending=true — ещё ждёт, Pending=false — готовый исход;
    /// null — чужой, неизвестный или уже истёкший id.
    /// </summary>
    WorkspaceAddOutcome? Get(Guid userId, Guid requestId);
}

public sealed class DeviceWorkspaceResults : IDeviceWorkspaceResults
{
    // WORKSPACE_ADD_DISCONNECT: один текст на оба места (хаб и контроллер), чтобы пользователь видел
    // внятную причину, а не бесконечное «Добавляю…».
    public const string DisconnectedError =
        "Связь с ПК потеряна: диалог выбора папки закрылся. Проверь клиент Conexy на ПК (он мог перезапуститься или потерять интернет) и попробуй снова.";

    // Исход живёт недолго: веб забирает его сразу после закрытия диалога и только по своему requestId.
    // Ожидание под TTL не попадает — диалог может быть открыт сколько угодно, а завершает его либо ПК,
    // либо разрыв соединения.
    public static readonly TimeSpan Ttl = TimeSpan.FromMinutes(10);

    private sealed class Request
    {
        public Request(Guid userId) => UserId = userId;

        // Поля ниже меняются только под Sync: так Report и FailPending соревнуются честно — побеждает
        // первый, а второй видит уже завершённый запрос и ничего не перетирает.
        public readonly object Sync = new();
        public Guid UserId { get; }
        public bool Pending;
        public WorkspaceAddOutcome? Outcome;
        public DateTime StartedAtUtc;
    }

    // Ожидания по пользователю нужны для FailPending: при разрыве активного подключения гасим все
    // незавершённые запросы (у пользователя может быть открыто несколько вкладок). Набор не удаляется
    // при опустошении намеренно: Begin мог получить ссылку на него и добавить запрос уже после проверки
    // «пусто», и такой запрос выпал бы из учёта, оставшись вечно ожидающим.
    private sealed class UserPending
    {
        public readonly object Sync = new();
        public readonly HashSet<Guid> Requests = new();
    }

    private readonly ConcurrentDictionary<Guid, Request> _requests = new();
    private readonly ConcurrentDictionary<Guid, UserPending> _pendingByUser = new();
    private readonly TimeProvider _time;

    public DeviceWorkspaceResults(TimeProvider time) => _time = time;

    private DateTime UtcNow => _time.GetUtcNow().UtcDateTime;

    public Guid Begin(Guid userId)
    {
        var requestId = Guid.NewGuid();
        _requests[requestId] = new Request(userId) { Pending = true, StartedAtUtc = UtcNow };
        var pending = _pendingByUser.GetOrAdd(userId, static _ => new UserPending());
        lock (pending.Sync)
            pending.Requests.Add(requestId);
        Prune();
        return requestId;
    }

    public bool Report(Guid userId, Guid requestId, string? projectId, string? projectName, bool cancelled, string? error)
    {
        if (!_requests.TryGetValue(requestId, out var request))
            return false;

        lock (request.Sync)
        {
            // Чужой или уже завершённый запрос не трогаем: поздний/повторный ответ не перетирает исход.
            if (!request.Pending || request.UserId != userId)
                return false;

            request.Pending = false;
            request.Outcome = new WorkspaceAddOutcome(false, projectId, projectName, cancelled, error, UtcNow);
        }

        // Запись из набора ожиданий — уже без блокировки Request, чтобы не было обратного порядка
        // захвата (FailPending держит набор и заходит в Request).
        ForgetPending(userId, requestId);
        Prune();
        return true;
    }

    public IReadOnlyList<Guid> FailPending(Guid userId, string error)
    {
        if (!_pendingByUser.TryGetValue(userId, out var pending))
            return Array.Empty<Guid>();

        var failed = new List<Guid>();
        lock (pending.Sync)
        {
            foreach (var requestId in pending.Requests.ToArray())
            {
                if (!_requests.TryGetValue(requestId, out var request))
                {
                    pending.Requests.Remove(requestId);
                    continue;
                }

                lock (request.Sync)
                {
                    if (!request.Pending)
                    {
                        // Исход пришёл раньше разрыва — он важнее, ошибку не подставляем.
                        pending.Requests.Remove(requestId);
                        continue;
                    }

                    request.Pending = false;
                    request.Outcome = new WorkspaceAddOutcome(false, null, null, false, error, UtcNow);
                    failed.Add(requestId);
                }

                pending.Requests.Remove(requestId);
            }
        }

        if (failed.Count > 0)
            Prune();
        return failed;
    }

    public WorkspaceAddOutcome? Get(Guid userId, Guid requestId)
    {
        if (!_requests.TryGetValue(requestId, out var request))
            return null;

        WorkspaceAddOutcome? result;
        lock (request.Sync)
        {
            // Чужой id неотличим от неизвестного: сервер не подтверждает существование чужих запросов.
            if (request.UserId != userId)
                return null;

            if (request.Pending)
                return new WorkspaceAddOutcome(true, null, null, false, null, request.StartedAtUtc);

            if (request.Outcome is not { } outcome)
                return null;

            if (UtcNow - outcome.AtUtc > Ttl)
            {
                request.Outcome = null;
                result = null;
            }
            else
            {
                result = outcome;
            }
        }

        if (result is null)
            _requests.TryRemove(requestId, out _);
        return result;
    }

    private void ForgetPending(Guid userId, Guid requestId)
    {
        if (!_pendingByUser.TryGetValue(userId, out var pending))
            return;

        lock (pending.Sync)
            pending.Requests.Remove(requestId);
    }

    private void Prune()
    {
        var cutoff = UtcNow - Ttl;
        foreach (var pair in _requests)
        {
            lock (pair.Value.Sync)
            {
                // Ожидающие запросы не убираем: диалог может быть открыт долго, а завершит его ПК или
                // разрыв соединения. Чистим только давно истёкшие исходы.
                if (pair.Value.Pending || pair.Value.Outcome is not { } outcome || outcome.AtUtc >= cutoff)
                    continue;

                pair.Value.Outcome = null;
                _requests.TryRemove(pair.Key, out _);
            }
        }
    }
}
