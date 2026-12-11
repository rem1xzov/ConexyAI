using System.Reflection;
using System.Runtime.CompilerServices;
using System.Security.Claims;
using System.Text.Json;
using ConexyAI.Contract;
using ConexyAI.Controller;
using ConexyAI.Desktop;
using ConexyAI.Hub;
using ConexyAI.Service.Device;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Mvc;
using Microsoft.Extensions.Logging.Abstractions;

// WORKSPACE_ADD_REQUEST: добавлено 2026-11-29 — «Добавить рабочее пространство» стало адресным
// запросом (requestId). Проверяем жизненный цикл: у каждого запроса свой id и свой исход, поздний
// ответ не перетирает завершённый, чужой id не раскрывается, разрыв ПК гасит все ожидающие запросы,
// POST возвращает id, GET опрашивает только его, а хаб и десктоп протаскивают тот же id обратно.
internal static class WorkspaceAddTests
{
    [ModuleInitializer]
    internal static void Register()
    {
        TestRegistry.Add("workspace add: every request has its own id and outcome (no stale result)", RequestScopedAsync);
        TestRegistry.Add("workspace add: a late or duplicate desktop report never overwrites a finished request", LateReportAsync);
        TestRegistry.Add("workspace add: the result is visible only to its owner, unknown ids have no state", OwnershipAsync);
        TestRegistry.Add("workspace add: a dropped PC connection fails every pending request of the user", FailPendingAsync);
        TestRegistry.Add("workspace add: outcomes expire by TTL, an open dialog does not", TtlAsync);
        TestRegistry.Add("workspace add: POST returns requestId and GET polls exactly that request", ControllerFlowAsync);
        TestRegistry.Add("workspace add: a PC lost during delivery fails the request instead of hanging", ControllerOfflineRaceAsync);
        TestRegistry.Add("workspace add: bad, missing and foreign requestId are 400/404", ControllerValidationAsync);
        TestRegistry.Add("workspace add: hub method and desktop echo carry the requestId", ProtocolAsync);
    }

    private static void Assert(bool condition, string message) => TestRegistry.Assert(condition, message);

    // ── DeviceWorkspaceResults ──────────────────────────────────────────────

    private static Task RequestScopedAsync()
    {
        var results = new DeviceWorkspaceResults(TimeProvider.System);
        var user = Guid.NewGuid();

        var first = results.Begin(user);
        Assert(first != Guid.Empty, "Begin returns a real request id");
        Assert(results.Get(user, first) is { Pending: true }, "a fresh request is pending, not finished");
        Assert(results.Report(user, first, "p1", "First", cancelled: false, error: null), "the first result is accepted");

        // Второй запрос (другая вкладка/повторный клик) не должен видеть исход первого.
        var second = results.Begin(user);
        Assert(second != first, "every request gets a distinct id");
        Assert(results.Get(user, second) is { Pending: true }, "a new request never inherits the previous outcome");
        Assert(results.Get(user, first) is { Pending: false, ProjectId: "p1" }, "the previous request keeps its own result");

        Assert(results.Report(user, second, "p2", "Second", cancelled: false, error: null), "the second result is accepted");
        Assert(results.Get(user, second) is { Pending: false, ProjectId: "p2" }, "each id resolves to its own project");
        return Task.CompletedTask;
    }

    private static Task LateReportAsync()
    {
        var results = new DeviceWorkspaceResults(TimeProvider.System);
        var user = Guid.NewGuid();

        // Разрыв ПК завершил запрос ошибкой; ответ диалога, пришедший после, его не перетирает.
        var failedId = results.Begin(user);
        var failed = results.FailPending(user, "ПК потерян");
        Assert(failed.Count == 1 && failed[0] == failedId, "the pending request is failed on disconnect");
        var failedOutcome = results.Get(user, failedId);
        Assert(failedOutcome is { Pending: false, Cancelled: false, ProjectId: null } && failedOutcome.Error == "ПК потерян",
            "the disconnect reason is visible to the poll");
        Assert(!results.Report(user, failedId, "late", "Late", cancelled: false, error: null),
            "a report after the failure is ignored");
        var afterLate = results.Get(user, failedId);
        Assert(afterLate is { ProjectId: null } && afterLate.Error == "ПК потерян",
            "a late report does not overwrite the failure");

        // Повторный ответ на уже принятый запрос тоже игнорируется.
        var duplicateId = results.Begin(user);
        Assert(results.Report(user, duplicateId, "p", "First", cancelled: false, error: null), "the first report wins");
        Assert(!results.Report(user, duplicateId, "other", "Other", cancelled: false, error: null),
            "a duplicate report is ignored");
        Assert(results.Get(user, duplicateId) is { ProjectId: "p" }, "the first outcome is kept");
        return Task.CompletedTask;
    }

    private static Task OwnershipAsync()
    {
        var results = new DeviceWorkspaceResults(TimeProvider.System);
        var owner = Guid.NewGuid();
        var stranger = Guid.NewGuid();

        var requestId = results.Begin(owner);
        Assert(results.Get(stranger, requestId) is null, "a foreign id is invisible");
        Assert(!results.Report(stranger, requestId, "stolen", "Stolen", cancelled: false, error: null),
            "a stranger cannot complete somebody else's request");
        Assert(results.Get(owner, requestId) is { Pending: true }, "the owner still sees it pending");
        Assert(results.Get(owner, Guid.NewGuid()) is null, "an unknown id has no state");
        Assert(results.FailPending(stranger, "not my PC").Count == 0, "a stranger's disconnect fails nothing");
        Assert(results.Report(owner, requestId, "p", "P", cancelled: false, error: null), "the owner can complete it");
        return Task.CompletedTask;
    }

    private static Task FailPendingAsync()
    {
        var results = new DeviceWorkspaceResults(TimeProvider.System);
        var user = Guid.NewGuid();
        var other = Guid.NewGuid();

        var first = results.Begin(user);
        var second = results.Begin(user);
        var foreign = results.Begin(other);

        var failed = results.FailPending(user, "Связь с ПК потеряна");
        Assert(failed.Count == 2 && failed.Contains(first) && failed.Contains(second),
            "every pending request of the user is failed");
        Assert(results.Get(user, first) is { Pending: false } && results.Get(user, second) is { Pending: false },
            "both requests are finished");
        Assert(results.Get(other, foreign) is { Pending: true }, "another user's pending request is untouched");
        Assert(results.FailPending(user, "again").Count == 0, "nothing is left to fail");
        return Task.CompletedTask;
    }

    private static Task TtlAsync()
    {
        var clock = new FakeTimeProvider();
        var results = new DeviceWorkspaceResults(clock);
        var user = Guid.NewGuid();

        var pendingId = results.Begin(user);
        var doneId = results.Begin(user);
        Assert(results.Report(user, doneId, "p", "P", cancelled: false, error: null), "reported");

        // Диалог может быть открыт дольше TTL: ожидание не истекает, иначе исход потерялся бы.
        clock.Advance(DeviceWorkspaceResults.Ttl + TimeSpan.FromMinutes(1));
        Assert(results.Get(user, pendingId) is { Pending: true }, "an open dialog outlives the outcome TTL");
        Assert(results.Get(user, doneId) is null, "a finished outcome is cleaned up after its TTL");
        return Task.CompletedTask;
    }

    // ── DeviceController ────────────────────────────────────────────────────

    private static async Task ControllerFlowAsync()
    {
        var bridge = new FakeDeviceBridge { Online = true };
        var results = new DeviceWorkspaceResults(TimeProvider.System);
        var user = Guid.NewGuid();
        var controller = CreateController(user, bridge, results);

        var posted = await controller.AddWorkspace(CancellationToken.None);
        Assert(posted is OkObjectResult, "POST succeeds while the PC is online");
        var postedJson = AsJson(posted);
        var requestId = postedJson.GetProperty("requestId").GetGuid();
        Assert(requestId != Guid.Empty, "POST returns the request id to the browser");
        Assert(bridge.Events.Count == 1 && bridge.Events[0].Name == HubEvents.AddWorkspace, "the PC receives AddWorkspace");
        Assert(RequestIdFromEvent(bridge.Events[0].Payload) == requestId, "the event carries the same requestId");

        var pending = AsJson(controller.WorkspaceResult(requestId.ToString()));
        Assert(pending.GetProperty("pending").GetBoolean(), "the browser polls this request as pending");
        Assert(pending.GetProperty("requestId").GetGuid() == requestId, "the poll echoes the request id");

        Assert(results.Report(user, requestId, "proj", "Project", cancelled: false, error: null), "the PC's result is accepted");
        var finished = AsJson(controller.WorkspaceResult(requestId.ToString()));
        Assert(!finished.GetProperty("pending").GetBoolean(), "the outcome is visible by its id");
        Assert(finished.GetProperty("projectId").GetString() == "proj", "the outcome carries the project");
    }

    private static async Task ControllerOfflineRaceAsync()
    {
        var bridge = new FakeDeviceBridge { Online = true };
        // ПК пропадает ровно между проверкой IsOnline и доставкой события — вторая проверка обязана
        // погасить запрос, иначе браузер ждал бы исход, которого уже не будет.
        bridge.OnSend = () => bridge.Online = false;
        var results = new DeviceWorkspaceResults(TimeProvider.System);
        var user = Guid.NewGuid();
        var controller = CreateController(user, bridge, results);

        var action = await controller.AddWorkspace(CancellationToken.None);
        Assert(action is NotFoundObjectResult, "POST reports DESKTOP_OFFLINE when delivery became impossible");
        Assert(AsJson(action).GetProperty("error").GetString() == "DESKTOP_OFFLINE", "the browser gets DESKTOP_OFFLINE");

        var requestId = RequestIdFromEvent(bridge.Events.Single().Payload);
        var outcome = results.Get(user, requestId);
        Assert(outcome is { Pending: false, ProjectId: null } && outcome.Error == DeviceWorkspaceResults.DisconnectedError,
            "the request is failed, not left pending forever");

        // Офлайн до Begin: запрос вообще не создаётся.
        var offlineBridge = new FakeDeviceBridge { Online = false };
        var offlineController = CreateController(user, offlineBridge, results);
        var refused = await offlineController.AddWorkspace(CancellationToken.None);
        Assert(refused is NotFoundObjectResult, "an offline PC is refused up front");
        Assert(offlineBridge.Events.Count == 0, "no dialog event is sent to an offline PC");
    }

    private static async Task ControllerValidationAsync()
    {
        var bridge = new FakeDeviceBridge { Online = true };
        var results = new DeviceWorkspaceResults(TimeProvider.System);
        var owner = Guid.NewGuid();
        var stranger = Guid.NewGuid();
        var controller = CreateController(owner, bridge, results);

        await controller.AddWorkspace(CancellationToken.None);
        var requestId = RequestIdFromEvent(bridge.Events.Single().Payload);

        Assert(controller.WorkspaceResult("not-a-guid") is BadRequestObjectResult, "a malformed id is 400");
        Assert(controller.WorkspaceResult(null) is BadRequestObjectResult, "a missing id is 400");
        Assert(controller.WorkspaceResult(Guid.NewGuid().ToString()) is NotFoundObjectResult, "an unknown id is 404");

        var strangerController = CreateController(stranger, new FakeDeviceBridge { Online = false }, results);
        Assert(strangerController.WorkspaceResult(requestId.ToString()) is NotFoundObjectResult,
            "somebody else's id is 404, not a leaked pending state");
    }

    // ── Протокол: хаб и десктоп ─────────────────────────────────────────────

    private static Task ProtocolAsync()
    {
        // Сервер: WorkspaceAddResult(requestId, projectId, projectName, cancelled, error).
        var hubMethod = typeof(ConexyHub).GetMethod(HubMethods.WorkspaceAddResult, BindingFlags.Public | BindingFlags.Instance);
        Assert(hubMethod is not null, "the hub exposes WorkspaceAddResult");
        var hubParams = hubMethod!.GetParameters();
        Assert(hubParams.Length == 5, $"the hub method takes 5 parameters, got {hubParams.Length}");
        Assert(hubParams[0].ParameterType == typeof(Guid) && hubParams[0].Name == "requestId",
            "the first hub parameter is the requestId");
        Assert(hubParams.Skip(1).Select(p => p.ParameterType)
                .SequenceEqual(new[] { typeof(string), typeof(string), typeof(bool), typeof(string) }),
            "the existing fields keep their order: projectId, projectName, cancelled, error");

        // Десктоп: id проходит через диалог и возвращается вместе с исходом.
        var session = typeof(AgentSession);
        var dialog = session.GetMethod("AddWorkspaceFromDialogAsync", BindingFlags.NonPublic | BindingFlags.Instance);
        Assert(dialog is not null, "the desktop keeps a single entry point for the dialog");
        var dialogParams = dialog!.GetParameters();
        Assert(dialogParams.Length == 1 && dialogParams[0].ParameterType == typeof(Guid),
            "the desktop dialog receives the requestId and passes it through");

        var report = session.GetMethod("ReportWorkspaceAddAsync", BindingFlags.NonPublic | BindingFlags.Instance);
        Assert(report is not null, "the desktop reports the dialog outcome");
        var reportParams = report!.GetParameters();
        Assert(reportParams.Length == 5 && reportParams[0].ParameterType == typeof(Guid),
            "the desktop echoes the requestId with the outcome");
        return Task.CompletedTask;
    }

    // ── Хелперы ─────────────────────────────────────────────────────────────

    private static DeviceController CreateController(Guid userId, IDeviceToolBridge bridge, IDeviceWorkspaceResults results)
    {
        // Действия под тестом используют только мост и состояние запросов; остальные зависимости
        // контроллера (ключи, интеграции, очередь, HTTP-клиент) не нужны.
        var controller = new DeviceController(
            null!, null!, NullLogger<DeviceController>.Instance, null!, null!, bridge, null!, results, null!);
        var identity = new ClaimsIdentity(new[] { new Claim(ClaimTypes.NameIdentifier, userId.ToString()) }, "test");
        controller.ControllerContext = new ControllerContext
        {
            HttpContext = new DefaultHttpContext { User = new ClaimsPrincipal(identity) },
        };
        return controller;
    }

    private static JsonElement AsJson(IActionResult action)
    {
        Assert(action is ObjectResult, "expected an object result, got " + action.GetType().Name);
        var value = ((ObjectResult)action).Value;
        Assert(value is not null, "the result carries a body");
        return JsonSerializer.SerializeToElement(value);
    }

    private static Guid RequestIdFromEvent(object payload) =>
        Guid.Parse(JsonSerializer.SerializeToElement(payload).GetProperty("requestId").GetString()!);

    private sealed class FakeTimeProvider : TimeProvider
    {
        private DateTimeOffset _now = new(2026, 11, 29, 12, 0, 0, TimeSpan.Zero);

        public override DateTimeOffset GetUtcNow() => _now;

        public void Advance(TimeSpan by) => _now += by;
    }

    // Мост устройства без SignalR: запоминает события и позволяет «уронить» ПК прямо во время отправки.
    private sealed class FakeDeviceBridge : IDeviceToolBridge
    {
        public bool Online { get; set; }
        public Action? OnSend { get; set; }
        public List<(string Name, object Payload)> Events { get; } = new();

        public bool IsOnline(Guid userId) => Online;

        public Task SendEventAsync(Guid userId, string name, object payload, CancellationToken ct = default)
        {
            Events.Add((name, payload));
            OnSend?.Invoke();
            return Task.CompletedTask;
        }

        public string? ActiveConnectionId(Guid userId) => Online ? "pc-1" : null;

        public DeviceInfo? GetInfo(Guid userId) => null;
        public void Register(Guid userId, string connectionId, string deviceName, string? os = null, string? workspace = null) { }
        public bool SetMode(Guid userId, string connectionId, string? mode) => false;
        public bool SetFullControl(Guid userId, string connectionId, bool fullControl) => false;
        public bool SetVisualDefault(Guid userId, string connectionId, bool visualDefault) => false;
        // LOCAL_GIT: git на этом устройстве не проверяется — тест про добавление рабочей области.
        public bool SetGit(Guid userId, string connectionId, bool hasGit, string? version) => false;
        public void Unregister(string connectionId) { }
        public bool RegisterProjects(Guid userId, string connectionId, string? projectsJson) => false;
        public bool IsDeviceConnection(Guid userId, string connectionId) => false;
        public bool RegisterTools(Guid userId, string connectionId, string? toolsJson) => false;
        public IReadOnlyList<DeviceToolSpec>? GetTools(Guid userId) => null;

        public Task<DeviceToolOutcome> ExecuteAsync(
            Guid userId, Guid taskId, string tool, string argumentsJson, CancellationToken ct,
            string? projectId = null, bool remoteApprovals = false) => throw new NotSupportedException();

        public bool Complete(string connectionId, Guid callId, string output, bool isError) => false;
    }
}
