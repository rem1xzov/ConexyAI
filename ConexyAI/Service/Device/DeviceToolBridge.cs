using ConexyAI.Contract;
using System.Collections.Concurrent;
using ConexyAI.Hub;
using Microsoft.AspNetCore.SignalR;

namespace ConexyAI.Service.Device;

// DESKTOP_AGENT: добавлено 2026-10-15 — исполнение инструментов агента на ПК пользователя.
// Сервер ведёт агентский цикл, а файлы и команды выполняет десктопный клиент: сюда приходит вызов,
// он уходит на подключённое устройство владельца, а результат возвращается через хаб.

/// <summary>Результат инструмента, выполненного на устройстве.</summary>
public sealed record DeviceToolOutcome(string Output, bool IsError);

/// <summary>Сведения о подключённом устройстве — для промпта агента.</summary>
/// <param name="HasGit">
/// LOCAL_GIT: на ПК установлен git — агент выполняет git-операции локальным git (с доступами ПК),
/// без Personal Access Token. <c>null</c> — клиент ещё не прислал проверку (старая версия): промпт
/// остаётся прежним, а не объявляет git отсутствующим.
/// </param>
public sealed record DeviceInfo(
    string Name,
    string Os,
    string Workspace,
    IReadOnlyList<DeviceProject>? Projects = null,
    bool FullControl = false,
    bool VisualDefault = false,
    bool? HasGit = null,
    string? GitVersion = null);

// WEB_DEVICE: добавлено 2026-10-18 — проект (папка) на ПК, который можно выбрать из веба.
public sealed record DeviceProject(string Id, string Name, string? Path);

public interface IDeviceToolBridge
{
    DeviceInfo? GetInfo(Guid userId);
    /// <summary>Подключено ли хотя бы одно устройство пользователя.</summary>
    bool IsOnline(Guid userId);

    // AGENT_CURSOR: добавлено 2026-11-19 — визуальное событие на ПК (курсоры агентов), ответа не ждём.
    // HUB_PROTOCOL: `name` is dynamic by design (one bridge for several device events); every caller must
    // pass a generated HubEvents constant — HubProtocolContractTests rejects raw protocol literals.
    /// <summary>Отправляет UI-событие активному устройству пользователя; без устройства — ничего не делает.</summary>
    Task SendEventAsync(Guid userId, string name, object payload, CancellationToken ct = default);

    /// <summary>Регистрирует подключение как устройство пользователя.</summary>
    void Register(Guid userId, string connectionId, string deviceName, string? os = null, string? workspace = null);

    /// <summary>
    /// Чем является подключение: <c>interactive</c> (окно клиента) или <c>daemon</c>. Интерактивное окно
    /// важнее фонового демона, иначе демон каждую минуту перехватывает задачи и выполняет их в своей папке.
    /// </summary>
    bool SetMode(Guid userId, string connectionId, string? mode);

    /// <summary>РС сообщает режим полного доступа к экрану и клавиатуре (PC_CONTROL /control on).</summary>
    bool SetFullControl(Guid userId, string connectionId, bool fullControl);

    /// <summary>VISUAL_DESKTOP: что пользователь выбрал открывать при обычном запуске клиента (окно/консоль).</summary>
    bool SetVisualDefault(Guid userId, string connectionId, bool visualDefault);

    /// <summary>LOCAL_GIT: на ПК установлен git (версия — как её печатает `git --version`).</summary>
    bool SetGit(Guid userId, string connectionId, bool hasGit, string? version);

    /// <summary>
    /// Снимает подключение при разрыве; ждущие вызовы этого подключения завершаются ошибкой.
    /// Вызовы, ждущие появления ПК, продолжают ждать переподключения (или отмены).
    /// </summary>
    void Unregister(string connectionId);

    // WEB_DEVICE: добавлено 2026-10-18
    /// <summary>Список проектов устройства (JSON-массив <c>[{id,name,path?}]</c>). False — подключение не устройство пользователя.</summary>
    bool RegisterProjects(Guid userId, string connectionId, string? projectsJson);

    /// <summary>Является ли подключение зарегистрированным устройством пользователя.</summary>
    bool IsDeviceConnection(Guid userId, string connectionId);

    // WORKSPACE_ADD_DISCONNECT: добавлено 2026-11-29 — нужно понять, оборвалось ли именно АКТИВНОЕ
    // подключение (то, которому уходят события). Диалог добавления папки открывается на нём; разрыв
    // неактивного (например, демона) не должен завершать запрос, открытый в окне.
    /// <summary>Идентификатор активного подключения устройства или null.</summary>
    string? ActiveConnectionId(Guid userId);

    // LOCAL_MCP: инструменты, которые предлагает ПК (Google, почта, локальные MCP) — агент с сайта должен их знать.
    /// <summary>Регистрирует локальные инструменты устройства (JSON-массив <c>[{name,description,inputSchema}]</c>).</summary>
    bool RegisterTools(Guid userId, string connectionId, string? toolsJson);

    /// <summary>Инструменты подключённого устройства или null.</summary>
    IReadOnlyList<DeviceToolSpec>? GetTools(Guid userId);

    /// <summary>
    /// Отправляет инструмент на устройство и ждёт результат. WEB_DEVICE: <paramref name="projectId"/> уходит
    /// событием <c>ToolProject</c>, <paramref name="remoteApprovals"/> — событием <c>ToolRemote</c> (оба ДО ExecuteTool).
    /// </summary>
    Task<DeviceToolOutcome> ExecuteAsync(Guid userId, Guid taskId, string tool, string argumentsJson, CancellationToken ct,
        string? projectId = null, bool remoteApprovals = false);

    /// <summary>Принимает результат от устройства. Чужое подключение результат принять не может.</summary>
    bool Complete(string connectionId, Guid callId, string output, bool isError);
}

public sealed class DeviceToolBridge : IDeviceToolBridge
{
    /// <summary>
    /// Сколько сервер ждёт ответ устройства (подтверждение команды человеком входит в это время).
    /// Должно быть больше максимального таймаута команды на ПК (60 мин) с запасом на подтверждение — иначе
    /// долгая сборка обрывалась сервером «устройство не ответило», хотя на ПК всё ещё шло.
    /// </summary>
    public static readonly TimeSpan CallTimeout = TimeSpan.FromMinutes(70);

    private const int MaxOutputChars = 200_000;

    /// <summary>Скриншот приходит base64-строкой с этим префиксом — его нельзя обрезать до обычного лимита.</summary>
    public const string ImagePrefix = "IMAGE_BASE64:";

    /// <summary>Байты файла (file_read_bytes) — base64 с этим префиксом, тоже без обрезки до обычного лимита.</summary>
    public const string FilePrefix = "FILE_BASE64:";

    private const int MaxImageChars = 12_000_000;

    private sealed record Device(string ConnectionId, string Name, string Os, string Workspace, long Seq = 0, string Mode = "")
    {
        public IReadOnlyList<DeviceProject> Projects { get; init; } = Array.Empty<DeviceProject>();
        public IReadOnlyList<DeviceToolSpec> Tools { get; init; } = Array.Empty<DeviceToolSpec>();
        public bool FullControl { get; init; }

        // VISUAL_DESKTOP: выбранный по умолчанию режим запуска (true — визуальное окно).
        public bool VisualDefault { get; init; }

        // LOCAL_GIT: git установлен на ПК — GitHub-операции идут локальным git, а не через токен.
        // null — клиент ещё не сообщал (старая версия): промпт остаётся прежним.
        public bool? HasGit { get; init; }
        public string? GitVersion { get; init; }
    }

    /// <summary>Все подключения пользователя: одно окно могло переподключиться, пока демон ещё жив.</summary>
    private sealed class DeviceSet
    {
        public readonly object Sync = new();
        public readonly Dictionary<string, Device> ByConnection = new(StringComparer.Ordinal);

        // DESKTOP_PRESENCE: добавлено 2026-11-29 — вызовы, ждущие появления ПК. Пробуждаются изменением
        // набора (Register/Unregister), а не опросом; список защищён Sync.
        public readonly List<TaskCompletionSource> Waiters = new();

        public string? ActiveId;

        /// <summary>Интерактивное окно важнее неизвестного клиента, а тот — важнее демона; из равных — последнее.</summary>
        public void RecomputeActive()
        {
            Device? best = null;
            var bestRank = -1;
            foreach (var device in ByConnection.Values)
            {
                var rank = device.Mode == "interactive" ? 2 : device.Mode == "daemon" ? 0 : 1;
                if (rank > bestRank || rank == bestRank && best is not null && device.Seq > best.Seq)
                {
                    best = device;
                    bestRank = rank;
                }
            }
            ActiveId = best?.ConnectionId;
        }
    }

    // WEB_DEVICE: пределы списка проектов — он попадает в промпт и в ответ /device/status.
    public const int MaxProjects = 50;
    private const int MaxProjectNameChars = 100;

    private sealed record Pending(string ConnectionId, TaskCompletionSource<DeviceToolOutcome> Completion);

    private readonly IHubContext<ConexyHub> _hub;
    private readonly ILogger<DeviceToolBridge> _logger;
    private readonly ConcurrentDictionary<Guid, DeviceSet> _devices = new();
    private long _sequence;
    private readonly ConcurrentDictionary<Guid, Pending> _pending = new();

    public DeviceToolBridge(IHubContext<ConexyHub> hub, ILogger<DeviceToolBridge> logger)
    {
        _hub = hub;
        _logger = logger;
    }

    public bool IsOnline(Guid userId) => Active(userId) is not null;

    // AGENT_CURSOR: добавлено 2026-11-19 — событие «где агент действует на экране» для оверлея на ПК.
    // Ответа не ждём: это визуальная подсказка, её потеря не должна ломать прогон.
    // HUB_PROTOCOL: the only dynamic wire name in the backend; callers pass HubEvents constants.
    public async Task SendEventAsync(Guid userId, string name, object payload, CancellationToken ct = default)
    {
        var device = Active(userId);
        if (device is null)
            return;

        try
        {
            await _hub.Clients.Client(device.ConnectionId).SendAsync(name, payload, ct);
        }
        catch (Exception ex)
        {
            _logger.LogDebug(ex, "Device UI event {Name} failed for user {UserId}", name, userId);
        }
    }

    public DeviceInfo? GetInfo(Guid userId) =>
        Active(userId) is { } d
            ? new DeviceInfo(d.Name, d.Os, d.Workspace, d.Projects, d.FullControl, d.VisualDefault, d.HasGit, d.GitVersion)
            : null;

    public bool IsDeviceConnection(Guid userId, string connectionId) =>
        _devices.TryGetValue(userId, out var set) && set.ByConnection.ContainsKey(connectionId);

    public string? ActiveConnectionId(Guid userId) => Active(userId)?.ConnectionId;

    /// <summary>Подключение, которому сейчас уходят задачи: интерактивное окно важнее демона.</summary>
    private Device? Active(Guid userId)
    {
        if (!_devices.TryGetValue(userId, out var set))
            return null;
        lock (set.Sync)
            return ActiveIn(set);
    }

    /// <summary>Активное подключение набора; вызывать под <see cref="DeviceSet.Sync"/>.</summary>
    private static Device? ActiveIn(DeviceSet set) =>
        set.ActiveId is { } id && set.ByConnection.TryGetValue(id, out var device) ? device : null;

    public bool RegisterProjects(Guid userId, string connectionId, string? projectsJson)
    {
        var projects = ParseProjects(projectsJson);
        if (!Update(userId, connectionId, d => d with { Projects = projects }))
            return false;
        _logger.LogInformation("Desktop device projects: user={UserId} count={Count}", userId, projects.Count);
        return true;
    }

    /// <summary>Обновляет данные конкретного подключения (не обязательно активного).</summary>
    private bool Update(Guid userId, string connectionId, Func<Device, Device> update)
    {
        if (!_devices.TryGetValue(userId, out var set))
            return false;
        lock (set.Sync)
        {
            if (!set.ByConnection.TryGetValue(connectionId, out var device))
                return false;
            set.ByConnection[connectionId] = update(device);
            set.RecomputeActive();
            return true;
        }
    }

    // WEB_DEVICE: добавлено 2026-10-18 — клиенту не доверяем: одна строка без управляющих символов, без дублей id.
    public static IReadOnlyList<DeviceProject> ParseProjects(string? json)
    {
        var result = new List<DeviceProject>();
        if (string.IsNullOrWhiteSpace(json))
            return result;
        try
        {
            using var doc = System.Text.Json.JsonDocument.Parse(json);
            if (doc.RootElement.ValueKind != System.Text.Json.JsonValueKind.Array)
                return result;
            foreach (var item in doc.RootElement.EnumerateArray())
            {
                if (result.Count >= MaxProjects)
                    break;
                if (item.ValueKind != System.Text.Json.JsonValueKind.Object)
                    continue;
                var id = Clean(Str(item, "id"), 100);
                if (id.Length == 0 || result.Any(p => p.Id == id))
                    continue;
                var name = Clean(Str(item, "name"), MaxProjectNameChars);
                var path = Clean(Str(item, "path"), 260);
                result.Add(new DeviceProject(id, name.Length == 0 ? id : name, path.Length == 0 ? null : path));
            }
        }
        catch (System.Text.Json.JsonException)
        {
            // Битый JSON — просто пустой список.
        }
        return result;

        static string? Str(System.Text.Json.JsonElement e, string name) =>
            e.TryGetProperty(name, out var v) && v.ValueKind == System.Text.Json.JsonValueKind.String ? v.GetString() : null;
    }

    private static string Clean(string? v, int max) =>
        new string((v ?? string.Empty).Where(c => !char.IsControl(c)).Take(max).ToArray()).Trim();

    public bool RegisterTools(Guid userId, string connectionId, string? toolsJson)
    {
        var tools = DeviceToolSanitizer.Clean(ParseTools(toolsJson)) ?? new List<DeviceToolSpec>();
        if (!Update(userId, connectionId, d => d with { Tools = tools }))
            return false;
        _logger.LogInformation("Desktop device tools: user={UserId} count={Count}", userId, tools.Count);
        return true;
    }

    public bool SetMode(Guid userId, string connectionId, string? mode)
    {
        var clean = mode is "interactive" or "daemon" ? mode : string.Empty;
        if (!Update(userId, connectionId, d => d with { Mode = clean }))
            return false;
        _logger.LogInformation("Desktop device mode: user={UserId} mode={Mode}", userId, clean.Length == 0 ? "unknown" : clean);
        return true;
    }

    public IReadOnlyList<DeviceToolSpec>? GetTools(Guid userId) =>
        Active(userId) is { Tools.Count: > 0 } d ? d.Tools : null;

    // PC_CONTROL: режим «полный доступ» решает модель промпта — без него она переспрашивает каждый шаг.
    public bool SetFullControl(Guid userId, string connectionId, bool fullControl)
    {
        if (!Update(userId, connectionId, d => d with { FullControl = fullControl }))
            return false;
        _logger.LogInformation("Desktop device full control: user={UserId} on={On}", userId, fullControl);
        return true;
    }
    // VISUAL_DESKTOP: клиент сообщает, что открывать при обычном запуске (окно или консоль).
    public bool SetVisualDefault(Guid userId, string connectionId, bool visualDefault)
    {
        if (!Update(userId, connectionId, d => d with { VisualDefault = visualDefault }))
            return false;
        _logger.LogInformation("Desktop default launch mode: user={UserId} visual={Visual}", userId, visualDefault);
        return true;
    }

    // LOCAL_GIT: без git на ПК агент не может выполнить clone/pull/push локально и обязан просить токен.
    // Версия — короткая строка из `git --version`; в промпт она приходит только как подсказка модели.
    public bool SetGit(Guid userId, string connectionId, bool hasGit, string? version)
    {
        var clean = Clean(version, 40);
        if (!Update(userId, connectionId, d => d with { HasGit = hasGit, GitVersion = clean.Length == 0 ? null : clean }))
            return false;
        _logger.LogInformation("Desktop device git: user={UserId} available={Available} version={Version}", userId, hasGit, clean);
        return true;
    }

    /// <summary>JSON с клиента — только для чтения: имя, описание и схема (чистит DeviceToolSanitizer).</summary>
    private static List<DeviceToolSpec> ParseTools(string? json)
    {
        var result = new List<DeviceToolSpec>();
        if (string.IsNullOrWhiteSpace(json))
            return result;
        try
        {
            using var doc = System.Text.Json.JsonDocument.Parse(json);
            if (doc.RootElement.ValueKind != System.Text.Json.JsonValueKind.Array)
                return result;
            foreach (var item in doc.RootElement.EnumerateArray())
            {
                if (item.ValueKind != System.Text.Json.JsonValueKind.Object)
                    continue;
                result.Add(new DeviceToolSpec
                {
                    Name = item.TryGetProperty("name", out var n) && n.ValueKind == System.Text.Json.JsonValueKind.String ? n.GetString() : null,
                    Description = item.TryGetProperty("description", out var d) && d.ValueKind == System.Text.Json.JsonValueKind.String ? d.GetString() : null,
                    InputSchema = item.TryGetProperty("inputSchema", out var s) && s.ValueKind == System.Text.Json.JsonValueKind.Object ? s.Clone() : null,
                });
            }
        }
        catch (System.Text.Json.JsonException)
        {
            // Битый JSON — инструментов нет.
        }
        return result;
    }

    public void Register(Guid userId, string connectionId, string deviceName, string? os = null, string? workspace = null)
    {
        var name = string.IsNullOrWhiteSpace(deviceName) ? "device" : deviceName.Trim();
        var seq = Interlocked.Increment(ref _sequence);
        while (true)
        {
            var set = _devices.GetOrAdd(userId, static _ => new DeviceSet());
            lock (set.Sync)
            {
                // Набор без подключений убирается сразу после обрыва (см. Unregister). Если он исчез
                // между GetOrAdd и блокировкой, регистрация ушла бы в отвязанный набор, которого не видит
                // реестр, и ожидавшие присутствия её бы не дождались. Тогда берём/создаём набор заново.
                if (!_devices.TryGetValue(userId, out var current) || !ReferenceEquals(current, set))
                    continue;

                // Повторная регистрация того же подключения сохраняет проекты, инструменты и режим.
                if (set.ByConnection.TryGetValue(connectionId, out var previous))
                {
                    set.ByConnection[connectionId] = previous with
                    {
                        Name = Clean(name, 100),
                        Os = Clean(os, 80),
                        Workspace = Clean(workspace, 260),
                        Seq = seq,
                    };
                }
                else
                {
                    // ОС и путь попадают в промпт, поэтому чистим: одна строка без управляющих символов, ограниченная длина.
                    set.ByConnection[connectionId] = new Device(connectionId, Clean(name, 100), Clean(os, 80), Clean(workspace, 260), seq);
                }
                set.RecomputeActive();
                // ПК на связи: будим вызовы, ждавшие его присутствия, — они возьмут актуальное подключение.
                WakeWaiters(set);
                break;
            }
        }
        _logger.LogInformation("Desktop device registered: user={UserId} connection={ConnectionId} name={Name}", userId, connectionId, name);
    }

    public void Unregister(string connectionId)
    {
        // Одно подключение могло умереть, пока другие (демон или другое окно) живы: терять ПК нельзя.
        foreach (var (userId, set) in _devices)
        {
            lock (set.Sync)
            {
                if (!set.ByConnection.Remove(connectionId))
                    continue;
                set.RecomputeActive();
                // Присутствие изменилось: будим ожидающих, чтобы они перечитали набор под тем же lock.
                // Активным мог стать другой живой коннект (окно → демон), либо ПК действительно ушёл —
                // тогда ожидание продолжит ждать переподключения (дедлайна нет, выход только по отмене).
                WakeWaiters(set);
                // Пустой набор без ожидающих не нужен: следующий Register создаст его заново.
                DropSetIfEmpty(userId, set);
            }
        }

        foreach (var (callId, pending) in _pending)
        {
            if (pending.ConnectionId == connectionId && _pending.TryRemove(callId, out _))
                pending.Completion.TrySetResult(new DeviceToolOutcome(
                    "Связь с ПК оборвалась до завершения инструмента. НЕ повторяй вызов — сообщи пользователю и остановись.", true));
        }
    }

    // DESKTOP_PRESENCE: заменено 2026-11-29. Раньше ExecuteAsync опрашивал реестр каждые 250 мс и сдавался
    // через 5 секунд. Это и был костыль: переподключение, занявшее больше 5 секунд (а десктоп переподключается
    // бесконечно — ForeverRetryPolicy), роняло задачу, хотя ПК возвращался; опрос добавлял до 250 мс задержки
    // на каждый вызов и зависел от того, в какой момент выборки цикла попала регистрация.
    // Теперь ожидание событийное: Register/Unregister будят ожидающих через набор пользователя, а единственный
    // выход из ожидания — CancellationToken вызывающего (стоп задачи, таймаут HTTP-ручки, остановка сервера).

    /// <summary>
    /// Ждёт появления активного устройства. Ожидание привязано к набору пользователя и будится изменениями
    /// набора (регистрация/обрыв), а не таймером: фиксированного дедлайна нет, поэтому переподключение любой
    /// длительности не роняет вызов. Проснувшись, ожидание под тем же lock перечитывает активное подключение —
    /// поэтому оно всегда актуально на момент регистрации, а не то, что было видно при входе в ожидание.
    /// </summary>
    private async Task<Device> WaitForDeviceAsync(Guid userId, CancellationToken ct)
    {
        // Быстрый путь: ПК на связи, ожидать нечего и не нужно заводить ожидание.
        if (Active(userId) is { } online)
            return online;

        while (true)
        {
            var set = _devices.GetOrAdd(userId, static _ => new DeviceSet());
            var wake = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
            lock (set.Sync)
            {
                // Набор могли убрать, пока мы шли к блокировке (он пуст, ожидающих не было). Регистрация
                // тогда уйдёт в новый набор, и наше ожидание в старом никто не разбудит — начинаем заново.
                if (!_devices.TryGetValue(userId, out var current) || !ReferenceEquals(current, set))
                    continue;

                // Проверка и подписка — под одним lock с Register: регистрация не может «проскочить»
                // между «устройства нет» и «я в списке ожидающих», поэтому пробуждение не теряется.
                if (ActiveIn(set) is { } device)
                    return device;

                set.Waiters.Add(wake);
            }

            try
            {
                await wake.Task.WaitAsync(ct);
            }
            finally
            {
                // Снимаем ожидание при любом исходе (пробуждение/отмена): иначе отменённый вызов остался бы
                // в списке набора навсегда — утечка и лишние пробуждения. Пустой набор тоже отпускаем.
                lock (set.Sync)
                {
                    set.Waiters.Remove(wake);
                    DropSetIfEmpty(userId, set);
                }
            }
        }
    }

    /// <summary>Будит вызовы, ждущие присутствия ПК. Вызывать под <see cref="DeviceSet.Sync"/>.</summary>
    /// <remarks>
    /// TrySetResult у ожиданий создан с RunContinuationsAsynchronously, поэтому чужие продолжения не
    /// выполняются внутри lock — будить можно на месте, без промежуточного списка и без дедлока.
    /// Ожидающие снимаются из списка сами в finally.
    /// </remarks>
    private static void WakeWaiters(DeviceSet set)
    {
        foreach (var waiter in set.Waiters)
            waiter.TrySetResult();
    }

    /// <summary>Убирает набор без подключений и без ожидающих. Вызывать под <see cref="DeviceSet.Sync"/>.</summary>
    /// <remarks>
    /// Удаление идёт под тем же lock, под которым Register и ожидание перепроверяют, что набор всё ещё
    /// в реестре: иначе регистрация/ожидание могли бы остаться при отвязанном наборе и потеряться.
    /// </remarks>
    private void DropSetIfEmpty(Guid userId, DeviceSet set)
    {
        if (set.ByConnection.Count == 0 && set.Waiters.Count == 0)
            _devices.TryRemove(new KeyValuePair<Guid, DeviceSet>(userId, set));
    }

    /// <summary>TEST: сколько вызовов сейчас ждут присутствия ПК (ожидания не должны протекать).</summary>
    internal int PresenceWaitersForTests(Guid userId)
    {
        if (!_devices.TryGetValue(userId, out var set))
            return 0;
        lock (set.Sync)
            return set.Waiters.Count;
    }

    public async Task<DeviceToolOutcome> ExecuteAsync(
        Guid userId, Guid taskId, string tool, string argumentsJson, CancellationToken ct,
        string? projectId = null, bool remoteApprovals = false)
    {
        // ПК мог переподключиться после обрыва — ждём его присутствия событием (см. WaitForDeviceAsync).
        // Выход из ожидания — только ct: переподключение дольше старых 5 секунд теперь не роняет задачу.
        var device = await WaitForDeviceAsync(userId, ct);

        var callId = Guid.NewGuid();
        var completion = new TaskCompletionSource<DeviceToolOutcome>(TaskCreationOptions.RunContinuationsAsynchronously);
        _pending[callId] = new Pending(device.ConnectionId, completion);

        try
        {
            // ORCHESTRA: чей это вызов (помощника) — отдельным событием ДО ExecuteTool (порядок в одном подключении
            // сохраняется), а не пятым аргументом: старые клиенты с 4-аргументным обработчиком не сломаются.
            if (AgentExecutionContext.Current is { } agent && agent.Id != AgentIdentity.Lead.Id)
                await _hub.Clients.Client(device.ConnectionId).SendAsync(HubEvents.ToolAgent, callId, agent.Id, agent.Role, ct);
            // WEB_DEVICE: добавлено 2026-10-18 — тем же приёмом: в каком проекте ПК выполнять и что подтверждения
            // этого вызова идут через веб.
            if (!string.IsNullOrWhiteSpace(projectId))
                await _hub.Clients.Client(device.ConnectionId).SendAsync(HubEvents.ToolProject, callId, projectId, ct);
            if (remoteApprovals)
                await _hub.Clients.Client(device.ConnectionId).SendAsync(HubEvents.ToolRemote, callId, ct);
            await _hub.Clients.Client(device.ConnectionId).SendAsync(HubEvents.ExecuteTool, callId, taskId, tool, argumentsJson, ct);

            using var timeout = CancellationTokenSource.CreateLinkedTokenSource(ct);
            timeout.CancelAfter(CallTimeout);
            await using var registration = timeout.Token.Register(() => completion.TrySetCanceled(timeout.Token));
            return await completion.Task;
        }
        catch (OperationCanceledException) when (!ct.IsCancellationRequested)
        {
            return new DeviceToolOutcome($"Устройство не ответило за {CallTimeout.TotalMinutes:0} мин.", true);
        }
        finally
        {
            _pending.TryRemove(callId, out _);
        }
    }

    public bool Complete(string connectionId, Guid callId, string output, bool isError)
    {
        if (!_pending.TryGetValue(callId, out var pending) || pending.ConnectionId != connectionId)
            return false;

        if (output.StartsWith(ImagePrefix, StringComparison.Ordinal))
        {
            if (output.Length > MaxImageChars)
                output = "Скриншот слишком большой. Уменьши размер окна (width/height).";
        }
        // LOCAL_MCP: байты документа для read_document_file — обрезать нельзя, иначе файл не разберётся.
        else if (output.StartsWith(FilePrefix, StringComparison.Ordinal))
        {
            if (output.Length > MaxImageChars + FilePrefix.Length + 2_000_000)
                output = "Файл слишком большой для чтения (макс. 10 МБ).";
        }
        else if (output.Length > MaxOutputChars)
            output = output[..MaxOutputChars] + "\n[... вывод обрезан сервером ...]";

        return pending.Completion.TrySetResult(new DeviceToolOutcome(output, isError));
    }
}
