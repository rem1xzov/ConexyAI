using ConexyAI.Contract;
using ConexyAI.Extensions;
using ConexyAI.Repository;
using ConexyAI.Service;
using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.SignalR;
using Microsoft.Extensions.Logging;

namespace ConexyAI.Hub;

[Authorize]
public class ConexyHub : Microsoft.AspNetCore.SignalR.Hub
{
    private readonly IIdeTerminalService _terminalService;
    private readonly IConexyCancellationRegistry _cancellations;
    private readonly IPendingActionService _pendingActions;
    // CHAT_OWNERSHIP: добавлено 2026-09-24 — ревью C1: каждый метод хаба проверяет владельца.
    private readonly IChatAccessService _chatAccess;
    private readonly IConexyQueueGuard _queueGuard;
    private readonly ISupportRepository _support;
    private readonly ISandboxTerminalService _sandboxTerminal;
    private readonly ILogger<ConexyHub> _logger;
    // DESKTOP_AGENT: добавлено 2026-10-15
    private readonly ConexyAI.Service.Device.IDeviceToolBridge _devices;
    // WEB_DEVICE: добавлено 2026-10-18
    private readonly ConexyAI.Service.Device.IDeviceTaskQueue _deviceQueue;
    private readonly ConexyAI.Service.Device.IDeviceRemoteInteractionService _deviceRemote;
    // VISUAL_DESKTOP: исход диалога добавления рабочей области (опрос из веб-окна).
    private readonly ConexyAI.Service.Device.IDeviceWorkspaceResults _workspaceResults;
    // PHONE_AGENT: добавлено 2026-10-29
    private readonly ConexyAI.Service.Phone.IPhoneToolBridge _phones;
    private readonly ConexyAI.Service.Phone.IPhoneApprovalService _phoneApprovals;
    // USER_QUESTIONS: добавлено 2026-12-15 — вопросы серверных прогонов (чат/песочница) и переотправка при join.
    private readonly IUserQuestionService _userQuestions;
    private readonly ConexyHubConnections _connections;
    private readonly IServiceScopeFactory _scopeFactory;

    public ConexyHub(
        IIdeTerminalService terminalService,
        IConexyCancellationRegistry cancellations,
        IPendingActionService pendingActions,
        IChatAccessService chatAccess,
        IConexyQueueGuard queueGuard,
        ISupportRepository support,
        ISandboxTerminalService sandboxTerminal,
        ILogger<ConexyHub> logger,
        ConexyAI.Service.Device.IDeviceToolBridge devices,
        ConexyAI.Service.Device.IDeviceTaskQueue deviceQueue,
        ConexyAI.Service.Device.IDeviceRemoteInteractionService deviceRemote,
        ConexyAI.Service.Device.IDeviceWorkspaceResults workspaceResults,
        ConexyAI.Service.Phone.IPhoneToolBridge phones,
        ConexyAI.Service.Phone.IPhoneApprovalService phoneApprovals,
        IUserQuestionService userQuestions,
        ConexyHubConnections connections,
        IServiceScopeFactory scopeFactory)
    {
        _phones = phones;
        _phoneApprovals = phoneApprovals;
        _userQuestions = userQuestions;
        _devices = devices;
        _deviceQueue = deviceQueue;
        _deviceRemote = deviceRemote;
        _workspaceResults = workspaceResults;
        _terminalService = terminalService;
        _cancellations = cancellations;
        _pendingActions = pendingActions;
        _chatAccess = chatAccess;
        _queueGuard = queueGuard;
        _support = support;
        _sandboxTerminal = sandboxTerminal;
        _logger = logger;
        _connections = connections;
        _scopeFactory = scopeFactory;
    }

    // SIGNALR_LIVE_REVOCATION: the principal is checked again while the connection is open.
    // SIGNALR_RESILIENCE: добавлено 2026-09-22 — без этих строк невозможно понять, ПОЧЕМУ
    // оборвалось соединение: раньше хабу было нечего сказать про connect/disconnect, и причину
    // (idle-таймаут прокси, рестарт бэкенда, сеть клиента) приходилось угадывать.
    public override async Task OnConnectedAsync()
    {
        var userId = CallerIdOrDefault();
        Guid? deviceKeyId = Guid.TryParse(Context.User?.FindFirst(ConexyAI.Service.ITokenService.DeviceKeyIdClaim)?.Value, out var parsedKeyId)
            ? parsedKeyId
            : null;
        if (userId is { } owner)
            _connections.Register(Context.ConnectionId, owner, deviceKeyId, Context);
        MonitorRevocation();
        _logger.LogInformation(
            "SignalR connected: {ConnectionId} user={UserId} path={Path}",
            Context.ConnectionId, Context.UserIdentifier, Context.GetHttpContext()?.Request.Path.Value);
        await base.OnConnectedAsync();
    }

    public override async Task OnDisconnectedAsync(Exception? exception)
    {
        _connections.Remove(Context.ConnectionId);
        // WORKSPACE_ADD_DISCONNECT: добавлено 2026-11-29 — если оборвалось именно АКТИВНОЕ подключение
        // ПК, пока на нём открыт диалог «Добавить рабочее пространство», веб иначе остался бы в
        // состоянии «Добавляю…» навсегда (исхода не будет никогда). Фиксируем ошибку ДО Unregister:
        // после него уже не узнать, было ли это подключение активным устройством.
        Guid? disconnectedDeviceUser = null;
        var callerId = CallerIdOrDefault();
        if (callerId is { } user && _devices.ActiveConnectionId(user) == Context.ConnectionId)
            disconnectedDeviceUser = user;

        _devices.Unregister(Context.ConnectionId);
        _deviceRemote.DropConnection(Context.ConnectionId);
        _phones.Unregister(Context.ConnectionId);

        // Завершаем незавершённые запросы добавления рабочей области ЭТОГО пользователя. Успешный
        // исход, пришедший раньше (WorkspaceAddResult), не перетирается: FailPending трогает только
        // ещё ожидающие запросы. Возвращаются id — по каждому рассылаем событие с его requestId,
        // чтобы каждая вкладка закрыла именно свой запрос.
        if (disconnectedDeviceUser is { } failedUser)
        {
            var failedRequests = _workspaceResults.FailPending(
                failedUser, ConexyAI.Service.Device.DeviceWorkspaceResults.DisconnectedError);
            if (failedRequests.Count > 0)
            {
                _logger.LogWarning(
                    "Workspace add requests of user {UserId} failed: the active PC connection {ConnectionId} dropped ({Count}).",
                    failedUser, Context.ConnectionId, failedRequests.Count);

                // Дублируем событием: веб может ждать именно OnWorkspaceAddResult, а опрос — страховка.
                foreach (var requestId in failedRequests)
                {
                    try
                    {
                        await Clients.User(failedUser.ToString()).SendAsync(HubEvents.OnWorkspaceAddResult, new
                        {
                            requestId,
                            projectId = (string?)null,
                            projectName = (string?)null,
                            cancelled = false,
                            error = ConexyAI.Service.Device.DeviceWorkspaceResults.DisconnectedError,
                        }, CancellationToken.None);
                    }
                    catch (Exception ex)
                    {
                        _logger.LogDebug(
                            ex, "Could not broadcast the failed workspace add {RequestId} for user {UserId}.",
                            requestId, failedUser);
                    }
                }
            }
        }

        if (exception is null)
        {
            _logger.LogInformation("SignalR disconnected: {ConnectionId} (graceful).", Context.ConnectionId);
        }
        else
        {
            // The exception (or its absence) is the only clue to what killed a long-running stream.
            _logger.LogWarning(
                exception,
                "SignalR disconnected: {ConnectionId} with error: {Message}",
                Context.ConnectionId, exception.Message);
        }

        await base.OnDisconnectedAsync(exception);
    }

    private void MonitorRevocation()
    {
        if (_scopeFactory is null)
            return;
        _ = Task.Run(async () =>
        {
            var connectionId = Context.ConnectionId;
            var principal = Context.User;
            var aborted = Context.ConnectionAborted;
            try
            {
                while (!aborted.IsCancellationRequested)
                {
                    await Task.Delay(TimeSpan.FromSeconds(30), aborted);
                    bool valid;
                    try
                    {
                        await using var scope = _scopeFactory.CreateAsyncScope();
                        valid = await ConexyHubConnections.ValidateAsync(scope.ServiceProvider, principal!, aborted);
                    }
                    catch (OperationCanceledException)
                    {
                        return;
                    }
                    catch
                    {
                        // SEC_LIVE_REVOCATION: временный сбой БД/кэша не убивает живое соединение —
                        // ждём следующего тика. Протухшее соединение всё равно поймает per-call фильтр.
                        continue;
                    }

                    if (!valid)
                    {
                        _connections.Remove(connectionId);
                        Context.Abort();
                        return;
                    }
                }
            }
            catch (OperationCanceledException)
            {
                // Normal disconnect.
            }
        });
    }

    // WORKSPACE_ADD_DISCONNECT: в OnDisconnectedAsync контекст ещё может отдавать пользователя
    // (claims или UserIdentifier) — берём оба варианта, чтобы не зависеть от версии SignalR.
    private Guid? CallerIdOrDefault()
    {
        if (Context.User?.TryGetUserId(out var fromClaims) == true)
            return fromClaims;
        return Guid.TryParse(Context.UserIdentifier, out var fromIdentifier) ? fromIdentifier : null;
    }

    /// <summary>
    /// Joins the live stream of a turn (<c>task_{taskId}</c>) or of a chat workspace (<c>task_{chatId}</c>).
    /// CHAT_OWNERSHIP: ревью C1 — чужой поток (вывод команд, содержимое файлов, карточки подтверждения)
    /// больше не читается по одному известному id.
    /// </summary>
    public async Task JoinTask(string taskId)
    {
        if (!Guid.TryParse(taskId, out var id))
            throw new HubException("forbidden: invalid id");

        var userId = CallerId();
        if (!await _chatAccess.CanJoinScopeAsync(userId, id, Context.ConnectionAborted))
        {
            _logger.LogWarning("JoinTask refused: connection {ConnectionId} (user {UserId}) asked for {Id}.", Context.ConnectionId, userId, id);
            throw new HubException("forbidden");
        }

        _logger.LogInformation("JoinTask: connection {ConnectionId} joining task_{TaskId}", Context.ConnectionId, id);
        await Groups.AddToGroupAsync(Context.ConnectionId, $"task_{id}");

        // USER_QUESTIONS: перезагрузка/ reconnect не должны терять карточку вопроса: переотправляем
        // неотвеченные вопросы этого хода только что вошедшему соединению (и устройства, и сервера).
        foreach (var pending in _deviceRemote.PendingFor(id).Concat(_userQuestions.PendingFor(id)))
        {
            if (pending.UserId != userId)
                continue;
            await Clients.Caller.SendAsync(HubEvents.OnDeviceQuestion, new
            {
                requestId = pending.RequestId,
                taskId = pending.TaskId,
                question = pending.Question,
                options = pending.Options,
            }, id.ToString());
        }
    }

    public async Task LeaveTask(string taskId)
    {
        if (!Guid.TryParse(taskId, out var id))
            return;
        await Groups.RemoveFromGroupAsync(Context.ConnectionId, $"task_{id}");
    }

    // SUPPORT: добавлено 2026-09-19
    /// <summary>Joins the real-time group for a support ticket (the ticket's owner or an admin).</summary>
    public async Task JoinSupportTicket(Guid ticketId)
    {
        // CHAT_OWNERSHIP: ревью C1 — раньше любой пользователь мог слушать чужой тикет поддержки.
        var ticket = await _support.GetTicketAsync(ticketId, Context.ConnectionAborted);
        if (ticket is null || (ticket.UserId != CallerId() && Context.User?.IsAdmin() != true))
            throw new HubException("forbidden");

        await Groups.AddToGroupAsync(Context.ConnectionId, $"support_{ticketId}");
    }

    /// <summary>Leaves a support ticket's real-time group.</summary>
    public async Task LeaveSupportTicket(Guid ticketId)
    {
        await Groups.RemoveFromGroupAsync(Context.ConnectionId, $"support_{ticketId}");
    }

    /// <summary>
    /// Cancels the in-flight generation for the given task id. The background worker's
    /// per-task <see cref="CancellationToken"/> is cancelled, which aborts the upstream
    /// HTTP request (and any running agent tool) and emits an <c>OnStopped</c> event.
    /// STOP_CONFIRM: изменено 2026-09-24 — ревью M17: возвращает, что произошло на самом деле
    /// ("stopping" | "cancelled" | "not_found"), и отменяет задачу, которая ещё стоит в очереди.
    /// </summary>
    public async Task<string> StopGeneration(Guid taskId)
    {
        if (!await _chatAccess.IsTaskOwnerAsync(CallerId(), taskId, Context.ConnectionAborted))
            return "not_found";

        // APPROVAL_CANCEL: ожидание подтверждения не прерывается токеном генерации (его ждут с
        // CancellationToken.None), поэтому «стоп» должен снять его явно — иначе у ПК до таймаута
        // остаётся незакрытая область ApprovalBadge.Enter(), а на круге горит значок.
        var approvalsCancelled = _pendingActions.CancelTask(taskId);
        if (approvalsCancelled > 0)
            _logger.LogInformation("StopGeneration task {TaskId}: {Count} pending confirmation(s) cancelled.", taskId, approvalsCancelled);

        // WEB_DEVICE: задача, ждущая ПК, ещё не в рабочей очереди — её отменяет сама очередь устройства.
        if (await _deviceQueue.CancelAsync(CallerId(), taskId))
            return "cancelled";

        return _cancellations.Stop(taskId, _queueGuard.IsInFlight(taskId)) switch
        {
            StopOutcome.Stopping => "stopping",
            StopOutcome.Cancelled => "cancelled",
            _ => "not_found",
        };
    }

    // COMMAND_CONFIRM: расширено 2026-09-20 — подтверждение требуется для любой bash-команды.
    /// <summary>
    /// Resolves a paused <c>bash</c> command. Pass <paramref name="approveAll"/> with an approval
    /// to let every later command of the same task run without asking again.
    /// CHAT_OWNERSHIP: ревью C1 — решение принимает только владелец задачи.
    /// </summary>
    public async Task<bool> ConfirmAction(Guid actionId, bool approved, bool approveAll)
    {
        _logger.LogInformation(
            "ConfirmAction {ActionId} approved={Approved} approveAll={ApproveAll} by connection {ConnectionId}",
            actionId, approved, approveAll, Context.ConnectionId);
        return await _pendingActions.ConfirmActionAsync(actionId, CallerId(), approved, approveAll, Context.ConnectionAborted);
    }

    /// <summary>Turns "allow all commands for this task" on or off while the task is running.</summary>
    public async Task SetTaskAutoApproval(Guid taskId, bool enabled)
    {
        if (!await _chatAccess.IsTaskOwnerAsync(CallerId(), taskId, Context.ConnectionAborted))
            throw new HubException("forbidden");

        _logger.LogInformation("SetTaskAutoApproval task {TaskId} enabled={Enabled}", taskId, enabled);
        _pendingActions.SetTaskAutoApproval(taskId, enabled);
    }

    // ---- Interactive terminal (pty) ----

    /// <summary>Creates (or reuses) the session's interactive shell for one terminal.</summary>
    public async Task StartTerminal(Guid sessionId, string? terminalId)
    {
        await EnsureChatOwnerAsync(sessionId);
        await _terminalService.StartAsync(sessionId, terminalId);
    }

    /// <summary>Forwards keystrokes to the terminal's stdin.</summary>
    public async Task SendInput(Guid sessionId, string data, string? terminalId)
    {
        await EnsureChatOwnerAsync(sessionId);
        await _terminalService.SendInputAsync(sessionId, terminalId, data);
    }

    /// <summary>Updates the terminal window size.</summary>
    public async Task ResizeTerminal(Guid sessionId, int cols, int rows, string? terminalId)
    {
        await EnsureChatOwnerAsync(sessionId);
        await _terminalService.ResizeAsync(sessionId, terminalId, cols, rows);
    }

    /// <summary>Explicitly closes one terminal shell.</summary>
    public async Task StopTerminal(Guid sessionId, string? terminalId)
    {
        await EnsureChatOwnerAsync(sessionId);
        await _terminalService.StopAsync(sessionId, terminalId);
    }

    // ---- Sandbox terminal (line mode) ----
    // SANDBOX_TERMINAL: добавлено 2026-09-24 — ТЗ 2, §6.

    /// <summary>"pty" | "sandbox" | "unavailable".</summary>
    public Task<string> GetTerminalMode() => _sandboxTerminal.GetModeAsync(Context.ConnectionAborted);

    /// <summary>Runs one user command in the chat's sandbox; output streams as TerminalOutput.</summary>
    public async Task<SandboxCommandResult> RunSandboxCommand(Guid chatId, string command, string? terminalId)
    {
        await EnsureChatWritableAsync(chatId);
        return await _sandboxTerminal.RunAsync(chatId, terminalId, command, Context.ConnectionAborted);
    }

    /// <summary>Cancels the terminal's running user command.</summary>
    public async Task<bool> CancelSandboxCommand(Guid chatId, string? terminalId)
    {
        await EnsureChatOwnerAsync(chatId);
        return _sandboxTerminal.Cancel(chatId, terminalId);
    }

    // ---- Desktop agent (устройство пользователя) ----
    // DESKTOP_AGENT: добавлено 2026-10-15

    /// <summary>The desktop client announces itself; the server then runs the agent's tools on this PC.</summary>
    public Task RegisterDevice(string deviceName, string? os, string? workspace)
    {
        var userId = CallerId();
        _devices.Register(userId, Context.ConnectionId, deviceName, os, workspace);
        // WEB_DEVICE: добавлено 2026-10-18 — ПК подключился: задачи, ждавшие его, уходят в работу. Не ждём здесь:
        // агент сразу шлёт устройству инструменты, а его вызовы хаба идут по одному.
        _ = Task.Run(async () =>
        {
            try { await _deviceQueue.DispatchAsync(userId); }
            catch (Exception ex) { _logger.LogError(ex, "Dispatching queued device tasks failed for user {UserId}.", userId); }
        });
        return Task.CompletedTask;
    }

    // WEB_DEVICE: интерактивное окно важнее фонового демона — иначе демон раз в минуту перехватывает
    // задачи и выполняет их в своей папке. Старые клиенты этот метод не зовут: они считаются неизвестными.
    /// <summary>Чем является подключение: <c>interactive</c> (окно) или <c>daemon</c> (фон).</summary>
    public Task<bool> RegisterDeviceMode(string? mode) =>
        Task.FromResult(_devices.SetMode(CallerId(), Context.ConnectionId, mode));

    // PC_CONTROL: ПК сообщает, включён ли у него полный доступ (/control on).
    /// <summary>Включён ли на этом ПК режим полного доступа к экрану и клавиатуре.</summary>
    public Task<bool> RegisterDeviceControl(bool fullControl) =>
        Task.FromResult(_devices.SetFullControl(CallerId(), Context.ConnectionId, fullControl));

    // LOCAL_GIT: от наличия git на ПК зависит, пойдут ли GitHub-операции локальным git (без токена)
    // или через `github_api` с Personal Access Token. Клиент проверяет `git --version` при подключении.
    /// <summary>Установлен ли на ПК git и какой версии.</summary>
    public Task<bool> RegisterDeviceGit(bool available, string? version) =>
        Task.FromResult(_devices.SetGit(CallerId(), Context.ConnectionId, available, version));

    // VISUAL_DESKTOP: выбранный режим запуска клиента по умолчанию (true — визуальное окно).
    public Task<bool> RegisterDesktopDefault(bool visualDefault) =>
        Task.FromResult(_devices.SetVisualDefault(CallerId(), Context.ConnectionId, visualDefault));
    // VISUAL_DESKTOP: клиент на ПК сообщает результат «+ Добавить рабочее пространство…» —
    // добавлено, отменено в диалоге или ошибка. requestId пришёл в событии AddWorkspace и
    // возвращается сюда же: исход относится ровно к этому запросу, а не к «последнему» на пользователя.
    // WORKSPACE_ADD_REQUEST: поздний/повторный ответ (например, после уже зафиксированного разрыва)
    // не меняет состояние и не рассылается — иначе веб закрыл бы запрос успехом, хотя сервер записал ошибку.
    /// <summary>Результат добавления рабочей области для конкретного запроса.</summary>
    public Task WorkspaceAddResult(Guid requestId, string? projectId, string? projectName, bool cancelled, string? error)
    {
        var userId = CallerId();
        // Сохраняем исход для HTTP-опроса: он работает, даже если broadcast до веб-соединения не дошёл.
        if (!_workspaceResults.Report(userId, requestId, projectId, projectName, cancelled, error))
        {
            _logger.LogInformation(
                "Workspace add result ignored: request {RequestId} of user {UserId} is unknown, foreign or already finished.",
                requestId, userId);
            return Task.CompletedTask;
        }

        return Clients.User(userId.ToString()).SendAsync(
            HubEvents.OnWorkspaceAddResult,
            new { requestId, projectId, projectName, cancelled, error },
            Context.ConnectionAborted);
    }

    // ---- WEB_DEVICE: добавлено 2026-10-18 — запуск из веба «на моём ПК» ----

    /// <summary>Десктоп сообщает список своих проектов: JSON <c>[{ "id", "name", "path"? }]</c>.</summary>
    public Task<bool> RegisterDeviceProjects(string projectsJson) =>
        Task.FromResult(_devices.RegisterProjects(CallerId(), Context.ConnectionId, projectsJson));

    // LOCAL_MCP: инструменты Google/почты/MCP, которые предлагает ПК: агент с сайта должен их видеть.
    /// <summary>Десктоп сообщает свои локальные инструменты: JSON <c>[{ "name", "description", "inputSchema" }]</c>.</summary>
    public Task<bool> RegisterDeviceTools(string toolsJson) =>
        Task.FromResult(_devices.RegisterTools(CallerId(), Context.ConnectionId, toolsJson));

    /// <summary>Устройство просит подтвердить действие через веб; решение придёт событием <c>DeviceApprovalResult</c>.</summary>
    public Task<bool> RequestDeviceApproval(Guid requestId, Guid taskId, string title, string details, string where, bool sensitive) =>
        RequestDeviceApprovalWithDescription(requestId, taskId, title, details, where, sensitive, null);

    // SIGNALR_NO_OVERLOADS: SignalR не поддерживает перегрузки методов хаба — имя метода должно быть
    // уникальным. Вторая перегрузка RequestDeviceApproval с описанием ломала разрешение методов хаба,
    // поэтому описание идёт отдельным именем, а шестиаргументный вызов остаётся для старых клиентов.
    /// <summary>То же, но с человеческим описанием команды (показывается в карточке подтверждения).</summary>
    public Task<bool> RequestDeviceApprovalWithDescription(Guid requestId, Guid taskId, string title, string details, string where, bool sensitive, string? description) =>
        _deviceRemote.RequestApprovalAsync(CallerId(), Context.ConnectionId, requestId, taskId, title, details, where, sensitive, Context.ConnectionAborted, description);

    /// <summary>Устройство задаёт вопрос ask_user через веб; ответ придёт событием <c>DeviceQuestionAnswer</c>.</summary>
    public Task<bool> RequestDeviceQuestion(Guid requestId, Guid taskId, string question, string[] options) =>
        _deviceRemote.RequestQuestionAsync(CallerId(), Context.ConnectionId, requestId, taskId, question, options, Context.ConnectionAborted);

    /// <summary>Веб отвечает на вопрос устройства (null — без ответа).</summary>
    public async Task<bool> AnswerDeviceQuestion(Guid requestId, string? answer) =>
        await _deviceRemote.AnswerQuestionAsync(CallerId(), requestId, answer)
        // USER_QUESTIONS: вопрос мог прийти от серверного прогона (чат/песочница) или телефона —
        // телефон делегирует в общий стор, поэтому достаточно одной проверки после устройства.
        || _userQuestions.Answer(CallerId(), requestId, answer);

    /// <summary>The desktop client returns the result of a tool the server asked it to run.</summary>
    public Task<bool> ToolResult(Guid callId, string output, bool isError) =>
        Task.FromResult(_devices.Complete(Context.ConnectionId, callId, output ?? string.Empty, isError));

    // ---- Phone agent (телефон пользователя) ----
    // PHONE_AGENT: добавлено 2026-10-29 — контракт в frontend/PHONE_AGENT.md

    /// <summary>The app announces the phone (after every (re)connect and permission change); phone_* tools run there.</summary>
    public Task<bool> RegisterPhone(string infoJson) =>
        Task.FromResult(_phones.Register(CallerId(), Context.ConnectionId, infoJson));

    /// <summary>The app is on screen (true) or in the background (false): decides whether push is needed.</summary>
    public Task SetPhoneForeground(bool foreground)
    {
        _phones.SetForeground(CallerId(), Context.ConnectionId, foreground);
        return Task.CompletedTask;
    }

    /// <summary>The phone returns the result of a phone_* tool (<c>callId</c> comes from the PhoneTool event).</summary>
    public Task<bool> PhoneToolResult(string callId, string output, bool isError) =>
        Task.FromResult(Guid.TryParse(callId, out var id)
            && _phones.Complete(Context.ConnectionId, id, output ?? string.Empty, isError));

    private Guid CallerId() =>
        Context.User?.TryGetUserId(out var userId) == true
            ? userId
            : throw new HubException("forbidden: no user id");

    private async Task EnsureChatOwnerAsync(Guid chatId)
    {
        if (await _chatAccess.GetAccessAsync(CallerId(), chatId, Context.ConnectionAborted) != ChatAccessKind.Owner)
            throw new HubException("forbidden");
    }

    private async Task EnsureChatWritableAsync(Guid chatId)
    {
        try
        {
            await _chatAccess.EnsureWritableAsync(CallerId(), chatId, ct: Context.ConnectionAborted);
        }
        catch (ChatAccessDeniedException)
        {
            throw new HubException("forbidden");
        }
    }
}
