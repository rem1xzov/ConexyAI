using System.Text.Json;
using ConexyAI.Desktop.Tools;
using Microsoft.AspNetCore.SignalR.Client;

namespace ConexyAI.Desktop;

/// <summary>
/// Живое соединение с сервером: регистрирует этот ПК как устройство, выполняет присланные
/// инструменты локально и стримит ответ агента в консоль.
/// </summary>
public sealed class AgentSession : IAsyncDisposable
{
    private readonly ServerClient _server;
    // WEB_DEVICE: добавлено 2026-10-18 — в режиме демона нет ни своего ToolRunner, ни чата.
    private readonly ToolRunner? _tools;
    private readonly Guid? _chatId;
    private HubConnection _hub;
    private readonly DeviceTools _device;
    private readonly CancellationTokenSource _lifetime = new();
    private readonly TaskCompletionSource _closed = new(TaskCreationOptions.RunContinuationsAsynchronously);

    // DESKTOP_SESSION_STATE: режимы, вложения и лента курсоров принадлежат ЭТОМУ сеансу. Статические
    // помощники Ui/Attachments/CursorFeed читают его через ambient-скоуп (см. DesktopSessionScope);
    // два сеанса в одном процессе (демон + интерактивный, параллельные тесты) больше не делят состояние.
    private readonly DesktopSessionState _state = new();

    /// <summary>Состояние этого сеанса (режимы, вложения композера, курсоры, тариф, приписка к сообщению).</summary>
    public DesktopSessionState State => _state;

    // WEB_DEVICE: сервер до ExecuteTool сообщает проект вызова (ToolProject) и что он с сайта (ToolRemote).
    private readonly System.Collections.Concurrent.ConcurrentDictionary<Guid, string> _callProjects = new();
    private readonly System.Collections.Concurrent.ConcurrentDictionary<Guid, bool> _callRemote = new();
    private readonly System.Collections.Concurrent.ConcurrentDictionary<Guid, bool> _announcedTasks = new();

    /// <summary>Завершается, когда соединение закрыто окончательно (переподключение сдалось).</summary>
    public Task Closed => _closed.Task;

    // ORCHESTRA: сервер сообщает (событием ToolAgent перед ExecuteTool), какому субагенту принадлежит вызов.
    private readonly System.Collections.Concurrent.ConcurrentDictionary<Guid, (string Id, string Role)> _callAgents = new();

    private TaskCompletionSource<string?>? _turn;
    // TURN_ACTIVE: события сервера (токены, статусы, лог) обрабатываем только внутри хода. После
    // остановки они ещё летят — и рисовались поверх рамки ввода, ломая её.
    private volatile bool _inTurn;
    private CancellationTokenSource? _turnCts;
    private bool _streamedAnything;
    private volatile bool _needBullet;

    /// <summary>Оркестр агентов (субагенты): сервер сам решает, разрешён ли он на тарифе.</summary>
    public bool Orchestra
    {
        get => _state.TeamMode;
        set => _state.TeamMode = value;
    }

    /// <summary>Агент чата: "coder" (код, терминал) или "cowork" (исследования, документы, почта).</summary>
    public string Mode
    {
        get => _state.AgentMode;
        set => _state.AgentMode = value;
    }

    /// <summary>Инструменты ПК сверх файлов: Google и локальные MCP-серверы.</summary>
    public Mcp.LocalTools? Local { get; set; }

    /// <summary>Журнал фонового демона: что зарегистрировано на сервере (в интерактивном сеансе — null).</summary>
    public Action<string>? Log { get; set; }

    /// <summary>Фоновый демон: сервер должен предпочитать окно клиента, а демон — только когда окон нет.</summary>
    public bool DaemonMode { get; set; }

    /// <summary>Текст ответа агента за последний ход (для /compact и режима плана).</summary>
    public string LastAnswer => _answer.ToString();

    /// <summary>HEADLESS: id последней задачи на сервере (для JSON-результата и остановки).</summary>
    public Guid? LastTaskId { get; private set; }

    /// <summary>HEADLESS: не рисуем TUI, а отдаём события наружу.</summary>
    public bool Headless { get; set; }

    /// <summary>HEADLESS: события хода для --output-format stream-json.</summary>
    public Action<AgentEvent>? Event { get; set; }

    /// <summary>--max-turns: размер окна вызовов инструментов; каждое следующее окно автоматически продлевается (0 — без счётчика).</summary>
    public int MaxToolCalls { get; set; }

    /// <summary>--effort: low | medium | high — сколько «думает» модель на каждом шаге.</summary>
    public string Effort { get; set; } = Environment.GetEnvironmentVariable("CONEXY_EFFORT") ?? "high";

    private int _toolCalls;
    // STEP_BUDGET_RENEW: --max-turns — это размер окна, а не жёсткий потолок. Каждое окно
    // автоматически продлевается: длинная задача (игра, миграция) не должна умирать на лимите.
    private int _toolBudgetWindows = 1;
    // FINAL_REPORT_TAIL: серверный OnCompleted несёт хвост, которого нет в токенах (Change Summary,
    // diff с ПК). Раньше при любом стриме он игнорировался — отсюда «нет финального diff».
    private bool _reportTailAppended;
    private readonly System.Text.StringBuilder _answer = new();

    /// <summary>
    /// Приписка к следующему сообщению (служебный контекст для агента): «пользователь откатил файлы», пересказ
    /// прошлого чата после /compact. Живёт в состоянии сеанса, поэтому переживает смену чата и не утекает
    /// в другой сеанс (демон/параллельный интерактивный).
    /// </summary>
    public string? PendingNote
    {
        get => _state.PendingNote;
        set => _state.PendingNote = value;
    }

    /// <summary>Режим плана: к сообщению добавляется инструкция, а клиент блокирует правки.</summary>
    public bool PlanMode
    {
        get => _tools?.PlanMode ?? _state.PlanMode;
        set
        {
            if (_tools is not null)
                _tools.PlanMode = value;
            _state.PlanMode = value;
        }
    }

    public const string PlanPrefix =
        "[РЕЖИМ ПЛАНА] Ничего не меняй. Изучи проект (чтение, поиск, просмотр, команды только на чтение) и предложи " +
        "подробный пошаговый план: какие файлы и что изменить, какие команды выполнить, риски и как проверить результат. " +
        "Правки файлов и изменяющие команды заблокированы до одобрения плана.\n\n";

    public AgentSession(ServerClient server, ToolRunner? tools, Guid? chatId, DeviceTools device)
    {
        _server = server;
        _tools = tools;
        _chatId = chatId;
        _device = device;

        _hub = CreateHub(false);
    }

    private HubConnection CreateHub(bool directWebSocket)
    {
        var server = _server;
        var hub = new HubConnectionBuilder()
            .WithUrl($"{server.BaseUrl}{HubProtocol.Path}", options =>
            {
                if (directWebSocket)
                {
                    // Если прокси потерял id между negotiate и upgrade (404), подключаемся одним запросом.
                    options.Transports = Microsoft.AspNetCore.Http.Connections.HttpTransportType.WebSockets;
                    options.SkipNegotiation = true;
                }
                options.AccessTokenProvider = async () => (string?)await server.GetHubTicketAsync(_lifetime.Token);
                // HTTP_PROXY: SignalR и WebSocket идут через тот же прокси, что и HTTP-запросы.
                options.Proxy = server.HubProxy;
            })
            // WEB_DEVICE: изменено 2026-10-18 — переподключаемся бесконечно (демон живёт сутками).
            .WithAutomaticReconnect(new ForeverRetryPolicy())
            .Build();
        hub.ServerTimeout = TimeSpan.FromSeconds(120);
        hub.Closed += _ => { if (ReferenceEquals(_hub, hub)) _closed.TrySetResult(); return Task.CompletedTask; };
        _device.Remote.Attach(hub);
        hub.On<Guid, string>(HubEvents.ToolProject, (callId, projectId) =>
        {
            _callProjects[callId] = projectId;
            return Task.CompletedTask;
        });
        var remoteFiles = new ConexyAI.Shared.RemoteDiagnostics();
        hub.On<Guid, string?>(HubEvents.TaskDiagnostics, remoteFiles.Update);
        Task ReleaseDiagnostics(Exception? error)
        {
            remoteFiles.Disconnect();
            return Task.CompletedTask;
        }
        hub.Reconnecting += ReleaseDiagnostics;
        hub.Closed += ReleaseDiagnostics;
        hub.On<Guid>(HubEvents.ToolRemote, callId =>
        {
            _callRemote[callId] = true;
            return Task.CompletedTask;
        });

        // Обработчик события исполняется в цикле приёма SignalR: пока он ждёт долгую команду (npm install,
        // сборка, подтверждение человеком), клиент не читает ping сервера и через 30 с рвёт соединение —
        // это и было «bash отваливается». Поэтому инструмент запускаем в фоне и сразу освобождаем цикл.
        hub.On<Guid, string, string>(HubEvents.ToolAgent, (callId, agentId, role) =>
        {
            _callAgents[callId] = (agentId, role);
            return Task.CompletedTask;
        });
        var activeCalls = new System.Collections.Concurrent.ConcurrentDictionary<Guid, CancellationTokenSource>();
        hub.On<Guid, Guid, string, string>(HubEvents.ExecuteTool, (callId, taskId, tool, args) => InScope(() =>
        {
            // Reserve synchronously in the hub receive loop: Stop can arrive before Task.Run starts.
            var call = CancellationTokenSource.CreateLinkedTokenSource(_lifetime.Token);
            if (!activeCalls.TryAdd(callId, call)) { call.Dispose(); return; }
            var connectionId = hub.ConnectionId;
            _ = Task.Run(async () =>
            {
                try { await OnExecuteToolAsync(callId, taskId, tool, args, call.Token, connectionId, remoteFiles.Find(taskId)); }
                finally
                {
                    activeCalls.TryRemove(callId, out _);
                    call.Dispose();
                }
            });
        }));
        hub.On<Guid>(HubEvents.CancelDeviceTool, callId =>
        {
            if (activeCalls.TryGetValue(callId, out var call)) _ = CancelCallAsync(call);
            return Task.CompletedTask;
        });
        Task CancelDisconnectedCalls()
        {
            foreach (var call in activeCalls.Values) _ = CancelCallAsync(call);
            return Task.CompletedTask;
        }
        hub.Reconnecting += _ => CancelDisconnectedCalls();
        hub.Closed += _ => CancelDisconnectedCalls();
        // Последний аргумент событий группы — id группы (scopeId); он нам не нужен.
        hub.On<string, string?>(HubEvents.OnContentToken, (delta, _) => InScope(() =>
        {
            if (!_inTurn)
                return;
            _streamedAnything = true;
            _answer.Append(delta);
            if (Headless)
            {
                Event?.Invoke(new AgentContent(delta));
                return;
            }
            Ui.Idle();
            if (_needBullet)
            {
                _needBullet = false;
                Ui.AssistantStart();
            }
            Ui.Md.Feed(delta);
        }));
        // VISUAL_DESKTOP: кнопка «В консоль» в визуальном окне просит клиент свернуть окно и вернуть
        // терминал. Событие приходит от сервера на активное устройство пользователя.
        hub.On<JsonElement>(HubEvents.SwitchToConsole, _ =>
        {
            VisualDesktop.ShowConsole();
            return Task.CompletedTask;
        });
        // VISUAL_DESKTOP: «+ Добавить рабочее пространство…» в окне — папку выбирают на этом ПК,
        // потому что браузер не имеет доступа к файловой системе.
        // WORKSPACE_ADD_REQUEST: сервер присылает requestId своего запроса. Он возвращается в
        // WorkspaceAddResult, чтобы исход попал ровно в ту вкладку, которая открыла диалог (несколько
        // вкладок и повторные клики не перетирают друг друга).
        hub.On<JsonElement>(HubEvents.AddWorkspace, payload => InScope(() =>
        {
            if (!TryReadRequestId(payload, out var requestId))
            {
                // Старый сервер/битое событие: без id ответ не сопоставить с запросом — диалог не
                // открываем, иначе пользователь добавит папку, а веб об этом не узнает.
                // CONSOLE_OWNERSHIP: событие пришло из веб-окна — в консольный TUI его не печатаем.
                using var remoteOutput = ConsoleOutput.BeginRemote();
                Ui.Error("  ◦ не удалось добавить рабочую область: сервер не передал id запроса (обновите Conexy на ПК и сервер)");
                return;
            }

            _ = Task.Run(() => AddWorkspaceFromDialogAsync(requestId));
        }));
        // VISUAL_DESKTOP: пилюля режима доступа в окне — «Запись в рабочей области» / «Полный доступ».
        // Настройка хранится локально на ПК (как /control) и сразу уходит на сервер.
        hub.On<JsonElement>(HubEvents.SetDeviceControl, payload => InScope(() =>
        {
            var full = payload.ValueKind == JsonValueKind.Object
                       && payload.TryGetProperty("fullControl", out var value)
                       && value.ValueKind == JsonValueKind.True;
            ClientConfig.SaveFullPcControl(full);
            _ = Task.Run(async () =>
            {
                try { await RegisterAsync(); }
                catch (Exception ex) when (ex is not OperationCanceledException) { }
            });
            // CONSOLE_OWNERSHIP: переключатель пришёл из веб-окна — задача с сайта; в консольный TUI не печатаем.
            using var remoteOutput = ConsoleOutput.BeginRemote();
            Ui.Info(full
                ? "  ◦ полный доступ к ПК включён из визуального десктопа (как /control on)"
                : "  ◦ доступ к ПК: запись в рабочей области с подтверждениями");
        }));
        // DESKTOP_DEFAULT: «открывать консоль/окно по умолчанию» из визуального окна. Регистрация обязана
        // быть на верхнем уровне, рядом с остальными hub.On: раньше она лежала ВНУТРИ обработчика
        // SetDeviceControl, поэтому до первого переключения режима доступа этого обработчика не
        // существовало вовсе — выбор из веба молча не сохранялся (а повторный SetDeviceControl
        // регистрировал его ещё раз). Сохраняем настройку локально и сразу сообщаем её серверу.
        hub.On<JsonElement>(HubEvents.SetDesktopDefault, payload => InScope(() =>
        {
            var visual = payload.ValueKind == JsonValueKind.Object
                         && payload.TryGetProperty("visual", out var value)
                         && value.ValueKind == JsonValueKind.True;
            ClientConfig.SaveVisualDefault(visual);
            _ = Task.Run(async () =>
            {
                try { await RegisterAsync(); }
                catch (Exception ex) when (ex is not OperationCanceledException) { }
            });
            // CONSOLE_OWNERSHIP: выбор сделан в веб-окне — в консольный TUI не печатаем.
            using var remoteOutput = ConsoleOutput.BeginRemote();
            Ui.Info(visual
                ? "  ◦ по умолчанию будет открываться визуальный десктоп"
                : "  ◦ по умолчанию будет открываться консоль");
        }));
        hub.On<JsonElement, string?>(HubEvents.ToolAction, (payload, _) => InScope(() => OnServerToolAction(payload)));
        hub.On<JsonElement, string?>(HubEvents.AgentTeam, (payload, _) => InScope(() => OnTeam(payload)));
        hub.On<JsonElement, string?>(HubEvents.OnAgentStatus, (payload, _) => InScope(() => OnAgentStatus(payload)));
        // AGENT_CURSOR: где каждый агент действует на экране — оверлей рисует разноцветные курсоры.
        hub.On<JsonElement, string?>(HubEvents.AgentCursor, (payload, _) => InScope(() => OnAgentCursor(payload)));
        hub.On<JsonElement, string?>(HubEvents.OnCompleted, (payload, _) => InScope(() =>
        {
            FeedReportTail(payload);
            _turn?.TrySetResult(null);
        }));
        hub.On<string, string?>(HubEvents.OnError, (message, _) => _turn?.TrySetResult(message));
        hub.On<Guid, string?>(HubEvents.OnStopped, (_, _) => _turn?.TrySetResult("Остановлено."));

        hub.Reconnected += _ => RestoreSessionAsync(_lifetime.Token);
        return hub;
    }

    // DESKTOP_SESSION_STATE: обработчики событий исполняются в цикле приёма SignalR, а не в контексте
    // хода, поэтому ambient-скоуп сеанса входит в каждый из них явно: Ui/Attachments/CursorFeed должны
    // видеть состояние ИМЕННО этого сеанса, даже если в процессе есть демон или другой сеанс.
    // Вложенные Task.Run наследуют ExecutionContext, поэтому запущенные внутри тела работы тоже в скоупе.
    private Task InScope(Action body)
    {
        using var _ = DesktopSessionScope.Enter(_state);
        body();
        return Task.CompletedTask;
    }

    public async Task ConnectAsync(CancellationToken ct)
    {
        // Цикл приёма SignalR наследует ExecutionContext, поэтому входит в скоуп сеанса и сам — события,
        // которые он обрабатывает, тоже видят состояние этого сеанса.
        using var scope = DesktopSessionScope.Enter(_state);
        // Повторяем только установку соединения, никогда не отправку задания.
        for (var attempt = 1; ; attempt++)
        {
            using var timeout = CancellationTokenSource.CreateLinkedTokenSource(ct);
            timeout.CancelAfter(TimeSpan.FromSeconds(20));
            try
            {
                await _hub.StartAsync(timeout.Token);
                break;
            }
            catch (Exception ex) when (!ct.IsCancellationRequested && attempt < 3 &&
                ex is HttpRequestException or AggregateException or OperationCanceledException or TimeoutException or System.Net.WebSockets.WebSocketException)
            {
                var failed = _hub;
                _hub = CreateHub(directWebSocket: attempt == 1);
                await failed.DisposeAsync();
                await Task.Delay(TimeSpan.FromMilliseconds(500 * attempt), ct);
            }
            catch (OperationCanceledException ex) when (!ct.IsCancellationRequested)
            {
                throw new TimeoutException("Не удалось подключиться к SignalR за три попытки.", ex);
            }
        }
        await RestoreSessionAsync(ct);
    }

    private async Task RestoreSessionAsync(CancellationToken ct)
    {
        await RegisterAsync();
        if (_chatId is { } chatId)
            await _hub.InvokeAsync(HubMethods.JoinTask, chatId, ct);
        if (_turnCts is { IsCancellationRequested: false } && LastTaskId is { } taskId && taskId != _chatId)
            await _hub.InvokeAsync(HubMethods.JoinTask, taskId, ct);
    }

    // WEB_DEVICE: изменено 2026-10-18 — после устройства регистрируем и список проектов. Демон вызывает это раз в минуту:
    // на сервере побеждает последняя регистрация, и после выхода из интерактивного сеанса демон вернёт задачи себе.
    public async Task RegisterAsync()
    {
        _device.ReloadProjects();
        await _hub.InvokeAsync(
            HubMethods.RegisterDevice,
            Environment.MachineName,
            System.Runtime.InteropServices.RuntimeInformation.OSDescription + (Tools.ShellTool.HasPwsh ? " · PowerShell 7" : string.Empty),
            _tools?.Root ?? _device.DefaultRoot ?? string.Empty);
        // PROMPT_FOLDER: список проектов регистрируем сразу после устройства: иначе между RegisterDevice
        // и RegisterDeviceProjects сервер считает, что проектов нет, и промпт агента берёт папку по
        // умолчанию вместо выбранной пользователем.
        try
        {
            await _hub.InvokeAsync(HubMethods.RegisterDeviceProjects, _device.Projects.ToJson());
        }
        catch (Microsoft.AspNetCore.SignalR.HubException)
        {
            // Старый сервер без проектов устройства — работаем без них.
        }
        // LOCAL_GIT: от наличия git на ПК зависит, пойдут ли GitHub-операции локальным git (без токена)
        // или через `github_api` с Personal Access Token.
        try
        {
            var (hasGit, gitVersion) = Tools.GitProbe.Detect();
            await _hub.InvokeAsync(HubMethods.RegisterDeviceGit, hasGit, gitVersion);
        }
        catch (Microsoft.AspNetCore.SignalR.HubException)
        {
            // Старый сервер без этого метода: он будет считать, что git нет, и попросит токен.
        }
        try
        {
            await _hub.InvokeAsync(HubMethods.RegisterDeviceMode, DaemonMode ? "daemon" : "interactive");
        }
        catch (Microsoft.AspNetCore.SignalR.HubException)
        {
            // Старый сервер: он считает подключение устройством с неизвестным режимом.
        }
        // PC_CONTROL: сервер должен знать, включён ли полный доступ — от этого зависит промпт агента.
        try
        {
            await _hub.InvokeAsync(HubMethods.RegisterDeviceControl, ClientConfig.LoadFullPcControl());
        }
        catch (Microsoft.AspNetCore.SignalR.HubException)
        {
            // Старый сервер без этого флага — агент будет спрашивать подтверждения.
        }
        // VISUAL_DESKTOP: сообщаем серверу и веб-окну выбранный режим запуска (окно или консоль).
        try
        {
            await _hub.InvokeAsync(HubMethods.RegisterDesktopDefault, ClientConfig.LoadVisualDefault());
        }
        catch (Microsoft.AspNetCore.SignalR.HubException)
        {
            // Старый сервер без этого метода.
        }
        // (список проектов регистрируется сразу после RegisterDevice — см. выше)
        // LOCAL_MCP: инструменты Google, почты и локальных MCP — только на этом ПК, но агент с сайта должен
        // знать их имена и схемы, иначе он их не увидит и ответит «почтовых инструментов нет».
        if (Local is not null)
        {
            var (json, count) = ToolSpecsJson();
            try
            {
                await _hub.InvokeAsync(HubMethods.RegisterDeviceTools, json);
                // LOG_SPAM: демон перерегистрируется раз в минуту — одна и та же строка не нужна каждый раз.
                if (_lastToolsLogged != count)
                {
                    _lastToolsLogged = count;
                    Log?.Invoke(count == 0
                        ? "Инструментов ПК нет: Google и почта не подключены, локальных MCP нет."
                        : $"Инструменты ПК для сайта: {count}.");
                }
            }
            catch (Microsoft.AspNetCore.SignalR.HubException)
            {
                // Старый сервер без инструментов устройства — работаем без них.
                Log?.Invoke("Сервер не принял список инструментов ПК: обновите сервер.");
            }
        }
    }

    private int _lastToolsLogged = -1;

    /// <summary>Схемы локальных инструментов для сервера. Ограничены по размеру сообщения SignalR (~32 КБ).</summary>
    private (string Json, int Count) ToolSpecsJson()
    {
        const int budget = 24_000;
        var specs = new List<object>();
        var size = 2;
        foreach (var spec in Local!.Specs())
        {
            var item = new { name = spec.Name, description = spec.Description, inputSchema = spec.InputSchema };
            var json = JsonSerializer.Serialize(item);
            if (size + json.Length + 1 > budget)
                break;
            size += json.Length + 1;
            specs.Add(item);
        }
        return (JsonSerializer.Serialize(specs), specs.Count);
    }

    /// <summary>Один ход агента. Возвращает текст ошибки или null при успехе.</summary>
    public async Task<string?> AskAsync(string prompt, CancellationToken ct)
    {
        // Ход (и его отмена) целиком входит в скоуп своего сеанса: Ui.Busy/TeamEnd/Attachments видят
        // состояние этого сеанса, даже если процесс обслуживает ещё и демона или параллельные тесты.
        using var scope = DesktopSessionScope.Enter(_state);
        _turn = new TaskCompletionSource<string?>(TaskCreationOptions.RunContinuationsAsynchronously);
        _inTurn = true;
        _turnCts = CancellationTokenSource.CreateLinkedTokenSource(ct);
        _streamedAnything = false;
        _reportTailAppended = false;
        _needBullet = true;
        _answer.Clear();
        _toolCalls = 0;
        _toolBudgetWindows = 1;
        if (!Headless)
            Ui.Busy();

        LastTaskId = null;
        try
        {
            _diagnostics = new(prompt);
            _tools!.Checkpoints.BeginTurn(prompt);
            // LOOP_GUARD: новый ход — новый счётчик чтений.
            _tools.ResetReadGuard();
            if (PendingNote is { } note)
            {
                prompt = note + "\n\n" + prompt;
                PendingNote = null;
            }
            if (PlanMode)
                prompt = PlanPrefix + prompt;

            var taskId = await _server.StartRunAsync(
                prompt, _chatId!.Value, Orchestra && Mode == "coder", Attachments.Pending.ToList(), ct,
                model: Mode == "cowork" ? "conexy-cowork" : "conexy-coder",
                deviceTools: Local?.Specs(), effort: Effort);
            LastTaskId = taskId;
            Attachments.Clear(); // ушли с этим ходом — следующему сообщению не нужны
            await _hub.InvokeAsync(HubMethods.JoinTask, taskId, ct);

            // Страховка: событие завершения могло прийти до подписки на группу задачи.
            _ = WatchdogAsync(taskId, _turnCts.Token);

            await using var registration = ct.Register(() =>
            {
                _ = _hub.InvokeAsync(HubMethods.StopGeneration, taskId);
                _turn.TrySetResult("Остановлено.");
            });
            return await _turn.Task;
        }
        finally
        {
            _inTurn = false;
            _turnCts.Cancel();
            Interlocked.Exchange(ref _diagnostics, null)?.Dispose();
            _tools?.Checkpoints.FinishTurn();
            // AGENT_CURSOR: ход закончился — стрелки этого сеанса больше не нужны, иначе они висят
            // до TTL (а при падении — до перезапуска). Чистим ленту только если в ней что-то было:
            // файл общий на ПК, и пустой записью не нужно затирать курсоры демона. Задачи с сайта
            // локального хода не имеют — для них остаётся TTL оверлея (20 с без обновления).
            if (CursorFeed.Snapshot().Count > 0)
                CursorFeed.Clear();
            if (!Headless)
            {
                Ui.Idle();
                Ui.TeamEnd();
                Ui.FlushText();
                Ui.OutLine();
                // ATTENTION_BADGE: агент закончил, а окно не на переднем плане — на круге загорается значок.
                Attention.SetIfUnfocused("Агент закончил работу");
            }
        }
    }

    private void FeedReportTail(JsonElement payload)
    {
        if (_reportTailAppended || payload.ValueKind != JsonValueKind.Object)
            return;
        if (payload.TryGetProperty("Result", out var result) && result.ValueKind == JsonValueKind.String)
            FeedReportTail(result.GetString());
        else if (payload.TryGetProperty("result", out var lower) && lower.ValueKind == JsonValueKind.String)
            FeedReportTail(lower.GetString());
    }

    /// <summary>
    /// FINAL_REPORT_TAIL: в режиме стрима OnContentToken даёт только текст модели. Серверный
    /// Result дополнительно содержит Change Summary и diff с ПК; без этого хвоста финальный
    /// diff терялся, если ход завершался по лимиту шагов.
    /// </summary>
    private void FeedReportTail(string? result)
    {
        // CONSOLE_OWNERSHIP: хвост отчёта — часть ответа ЛОКАЛЬНОГО хода. Событие OnCompleted для задачи
        // с сайта приходит на это же соединение без активного хода; раньше его отчёт печатался в консоль
        // (иногда вместе с diff'ом). Без активного хода в TUI ничего не пишем.
        if (_reportTailAppended || string.IsNullOrWhiteSpace(result) || !_inTurn)
            return;

        var report = result.Trim();
        var streamed = _answer.ToString().Trim();
        string tail;
        if (streamed.Length == 0)
        {
            tail = report;
        }
        else if (report.StartsWith(streamed, StringComparison.Ordinal))
        {
            tail = report[streamed.Length..];
        }
        else
        {
            var at = report.IndexOf(streamed, StringComparison.Ordinal);
            if (at < 0)
                return;
            tail = report[(at + streamed.Length)..];
        }

        tail = tail.TrimStart();
        if (tail.Length == 0)
            return;
        _reportTailAppended = true;
        var text = "\n\n" + tail;
        _answer.Append(text);
        if (Headless)
        {
            Event?.Invoke(new AgentContent(text));
            return;
        }
        Ui.AssistantStart();
        Ui.Md.Feed(text);
        Ui.FlushText();
    }

    private async Task WatchdogAsync(Guid taskId, CancellationToken ct)
    {
        try
        {
            while (!ct.IsCancellationRequested)
            {
                await Task.Delay(TimeSpan.FromSeconds(4), ct);
                RunResult? run;
                try
                {
                    using var poll = CancellationTokenSource.CreateLinkedTokenSource(ct);
                    poll.CancelAfter(TimeSpan.FromSeconds(8));
                    run = await _server.GetRunAsync(taskId, poll.Token);
                }
                catch (Exception ex) when (!ct.IsCancellationRequested &&
                                           ex is HttpRequestException or OperationCanceledException or IOException)
                {
                    // Один сбой HTTP не должен выключить страховку до конца хода.
                    continue;
                }
                if (ct.IsCancellationRequested || LastTaskId != taskId) return;
                if (run is null || run.Status is not ("Completed" or "Failed" or "Cancelled"))
                    continue;

                if (!_streamedAnything && !string.IsNullOrEmpty(run.Result))
                {
                    if (Headless)
                        Event?.Invoke(new AgentContent(run.Result));
                    else
                    {
                        Ui.AssistantStart();
                        Ui.Md.Feed(run.Result);
                        Ui.FlushText();
                    }
                }
                else
                {
                    FeedReportTail(run.Result);
                }
                _turn?.TrySetResult(run.Status == "Completed" ? null : $"Задача завершилась со статусом {run.Status}.");
                return;
            }
        }
        catch (OperationCanceledException) { }
        catch (HttpRequestException) { }
    }

    private static string? Prop(JsonElement el, string name)
    {
        if (el.ValueKind != JsonValueKind.Object)
            return null;
        foreach (var p in el.EnumerateObject())
            if (p.Name.Equals(name, StringComparison.OrdinalIgnoreCase) && p.Value.ValueKind == JsonValueKind.String)
                return p.Value.GetString();
        return null;
    }

    // Инструменты, которые выполняет сам сервер (поиск в интернете и т.п.): сайт рисует для них карточку по событию
    // ToolAction, в консоли рисуем то же. Десктопные инструменты (bash, файлы) показывает клиент сам.
    private static readonly HashSet<string> ServerTools =
        ["web_search", "fetch_web_page", "search_user_chats", "search_documents"];

    private void OnServerToolAction(JsonElement payload)
    {
        if (!_inTurn)
            return;
        var tool = Prop(payload, "toolName");
        if (tool is null || !ServerTools.Contains(tool))
            return;
        var agent = Prop(payload, "agentId");
        if (agent is not (null or "lead"))
            return; // действия помощников — в их строках статуса

        switch (Prop(payload, "status"))
        {
            case "started":
                Event?.Invoke(new AgentTool(tool, "started", Prop(payload, "command"), false));
                if (!Headless)
                    Ui.ToolCall($"{tool} {Prop(payload, "command")}");
                break;
            case "completed" or "failed":
                var summary = Prop(payload, "summary") ?? string.Empty;
                var failed = Prop(payload, "status") == "failed";
                Event?.Invoke(new AgentTool(tool, "completed", summary, failed));
                if (!Headless)
                {
                    Ui.Idle();
                    Ui.ShowToolResult(new ToolResult(summary, failed));
                    _needBullet = true;
                    Ui.Busy();
                }
                break;
        }
    }

    // AGENT_CURSOR: добавлено 2026-11-19 — последнее действие агента на экране. Пишем в CursorFeed,
    // который читает оверлей (разноцветные курсоры) и откуда берётся легенда для модели.
    private void OnAgentCursor(JsonElement payload)
    {
        if (payload.ValueKind != JsonValueKind.Object)
            return;

        string? Text(string name) => payload.TryGetProperty(name, out var element) && element.ValueKind == JsonValueKind.String
            ? element.GetString()
            : null;
        int? Number(string name) => payload.TryGetProperty(name, out var element)
                                    && element.ValueKind == JsonValueKind.Number
                                    && element.TryGetInt32(out var value)
            ? value
            : null;
        bool? Boolean(string name) => payload.TryGetProperty(name, out var element)
            ? element.ValueKind switch
            {
                JsonValueKind.True => true,
                JsonValueKind.False => false,
                _ => null,
            }
            : null;

        var agentId = Text("agentId") ?? "lead";
        var entry = new Tools.AgentCursorEntry(
            agentId,
            Text("agentRole") ?? agentId,
            Text("color") ?? "#FF8787",
            Text("tool") ?? string.Empty,
            Number("x"),
            Number("y"),
            Number("toX"),
            Number("toY"),
            Boolean("changed"),
            DateTime.UtcNow);
        // События снимка, прокрутки и клавиш приходят без координат. Оставляем локальную позицию.
        if (entry.X is not null && entry.Y is not null) Tools.CursorFeed.Update(entry);
    }

    private void OnTeam(JsonElement payload)
    {
        if (!_inTurn || payload.ValueKind != JsonValueKind.Object)
            return;
        var agents = new List<(string Id, string Role, string Brief, string Scope)>();
        foreach (var p in payload.EnumerateObject())
        {
            if (!p.Name.Equals("agents", StringComparison.OrdinalIgnoreCase) || p.Value.ValueKind != JsonValueKind.Array)
                continue;
            foreach (var a in p.Value.EnumerateArray())
            {
                var scope = new List<string>();
                foreach (var sp in a.EnumerateObject())
                    if (sp.Name.Equals("scope", StringComparison.OrdinalIgnoreCase) && sp.Value.ValueKind == JsonValueKind.Array)
                        scope.AddRange(sp.Value.EnumerateArray().Select(s => s.GetString() ?? string.Empty));
                agents.Add((Prop(a, "id") ?? "?", Prop(a, "role") ?? "agent", Prop(a, "brief") ?? string.Empty, string.Join(", ", scope)));
            }
        }

        Ui.TeamRoster(agents);
        Ui.Busy("Команда работает");
    }

    private void OnAgentStatus(JsonElement payload)
    {
        // LATE_EVENTS: после остановки хода сервер ещё присылает статусы — в консоли они рисовались поверх
        // рамки ввода и ломали её. Без активного хода их не показываем.
        if (!_inTurn)
            return;
        var agentId = Prop(payload, "agentId");
        if (agentId is null or "lead")
            return;
        var stage = Prop(payload, "stage") ?? string.Empty;
        var label = Prop(payload, "label") ?? string.Empty;
        Event?.Invoke(new AgentStatus(stage, label));
        if (Headless)
            return;
        Ui.AgentStatus(agentId, Prop(payload, "agentRole") ?? agentId, stage, label);
    }

    private async Task<ToolResult> TelegramLoginToolAsync(string tool, string argumentsJson)
    {
        try
        {
            var args = ToolArgs.Parse(argumentsJson);
            var ct = _lifetime.Token;
            return tool switch
            {
                "telegram_login_start" => ToolResult.Ok(await Mcp.TelegramLogin.RemoteStartAsync(
                    args.Required("api_id", tool), args.Required("api_hash", tool), ct)),
                "telegram_login_status" => ToolResult.Ok(await Mcp.TelegramLogin.RemoteStatusAsync(_device.Local, args.Int("wait_seconds") ?? 20, ct)),
                "telegram_login_password" => ToolResult.Ok(Mcp.TelegramLogin.RemotePassword(args.Required("password", tool))),
                "telegram_login_cancel" => Cancel(),
                _ => ToolResult.Fail("Неизвестная команда входа в Telegram."),
            };
        }
        catch (Exception ex) when (ex is InvalidOperationException or ToolException or System.ComponentModel.Win32Exception)
        {
            return ToolResult.Fail(ex.Message);
        }

        static ToolResult Cancel()
        {
            Mcp.TelegramLogin.RemoteCancel();
            return ToolResult.Ok("""{"state":"idle"}""");
        }
    }

    /// <summary>
    /// VISUAL_DESKTOP: добавить рабочую область из веб-окна. Диалог выбора папки показывается на этом
    /// ПК (браузер не может выбрать папку), затем папка попадает в projects.json и список проектов
    /// перерегистрируется на сервере — веб после refresh() видит новую рабочую область.
    /// <paramref name="requestId"/> — id запроса с сервера: возвращается в WorkspaceAddResult, чтобы
    /// исход попал именно в ту вкладку, которая его открыла.
    /// </summary>
    private async Task AddWorkspaceFromDialogAsync(Guid requestId)
    {
        // CONSOLE_OWNERSHIP: диалог и его сообщения инициированы веб-окном (задача с сайта) — в консольный
        // TUI они не попадают; исход уходит обратно в веб через WorkspaceAddResult.
        using var remoteOutput = ConsoleOutput.BeginRemote();
        if (!OperatingSystem.IsWindows())
        {
            // VISUAL_DESKTOP: диалог выбора папки — Windows-only (PowerShell + WinForms). Веб-окну всё
            // равно отвечаем: иначе после клика «+ Добавить рабочую область…» оно навсегда останется
            // в состоянии «Добавляю…» (раньше здесь был молчаливый return).
            await ReportWorkspaceAddAsync(requestId, null, null, cancelled: false,
                "Добавление рабочей области доступно только на Windows.");
            return;
        }

        string? projectId = null;
        string? projectName = null;
        string? error = null;
        var cancelled = false;
        try
        {
            var picked = await Task.Run(PickWorkspaceFolder);
            if (string.IsNullOrWhiteSpace(picked))
            {
                cancelled = true;
            }
            else
            {
                var path = Path.TrimEndingDirectorySeparator(Path.GetFullPath(picked.Trim().Trim('"')));
                if (!Directory.Exists(path))
                {
                    error = "Выбранная папка не найдена.";
                }
                else if (Workspace.WhyUnsafe(path) is { } unsafeWorkspace)
                {
                    error = $"Папка не подходит: {unsafeWorkspace}. Выберите папку проекта.";
                }
                else
                {
                    var store = ProjectStore.Load();
                    var cmp = OperatingSystem.IsWindows() ? StringComparison.OrdinalIgnoreCase : StringComparison.Ordinal;
                    var project = store.Projects.FirstOrDefault(p => p.Path.Equals(path, cmp));
                    if (project is null)
                    {
                        var name = Path.GetFileName(path);
                        if (string.IsNullOrWhiteSpace(name))
                            name = path;
                        project = new DeviceProject { Id = Guid.NewGuid().ToString(), Name = name, Path = path };
                        store.Projects.Add(project);
                        store.Save();
                        Ui.Info("  ◦ добавлена рабочая область: " + path);
                    }

                    projectId = project.Id;
                    projectName = project.Name;
                    _device.ReloadProjects();
                    await RegisterAsync();
                }
            }
        }
        catch (Exception ex) when (ex is IOException or InvalidOperationException or System.ComponentModel.Win32Exception)
        {
            error = "Не удалось добавить рабочую область: " + ex.Message;
        }

        if (error is not null)
            Ui.Error(error);

        // Веб-окно должно сразу узнать, чем закончился диалог (в том числе отменой), иначе у него
        // навсегда остаётся «Добавляю…».
        await ReportWorkspaceAddAsync(requestId, projectId, projectName, cancelled, error);
    }

    /// <summary>
    /// VISUAL_DESKTOP: единый ответ веб-окну на запрос добавления рабочей области — и для отмены, и для
    /// ошибки, и для не-Windows платформы, где диалога нет. requestId обязателен: сервер принимает
    /// исход только для ещё ждущего запроса и игнорирует поздний/повторный.
    /// </summary>
    private async Task ReportWorkspaceAddAsync(Guid requestId, string? projectId, string? projectName, bool cancelled, string? error)
    {
        try
        {
            await _hub.InvokeAsync(HubMethods.WorkspaceAddResult, requestId, projectId, projectName, cancelled, error);
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            // Старый сервер без requestId в методе — не повод ронять клиент: запрос на сервере
            // завершится при разрыве связи, а пользователь увидит ошибку в веб-окне.
        }
    }

    /// <summary>
    /// WORKSPACE_ADD_REQUEST: достаёт requestId из payload события <c>AddWorkspace</c>
    /// (<c>{ "requestId": "guid" }</c>). False — сервер старый или событие битое.
    /// </summary>
    private static bool TryReadRequestId(JsonElement payload, out Guid requestId)
    {
        requestId = Guid.Empty;
        if (payload.ValueKind != JsonValueKind.Object
            || !payload.TryGetProperty("requestId", out var value)
            || value.ValueKind != JsonValueKind.String
            || !Guid.TryParse(value.GetString(), out var parsed)
            || parsed == Guid.Empty)
        {
            return false;
        }

        requestId = parsed;
        return true;
    }
    /// <summary>Нативный диалог выбора папки Windows (через PowerShell, чтобы не тащить WinForms в TFM).</summary>
    private static string? PickWorkspaceFolder()
    {
        const string script =
            "Add-Type -AssemblyName System.Windows.Forms; " +
            "$owner = New-Object System.Windows.Forms.Form; $owner.TopMost = $true; $owner.ShowInTaskbar = $false; " +
            "$owner.WindowState = 'Minimized'; $owner.Show(); " +
            "$d = New-Object System.Windows.Forms.FolderBrowserDialog; " +
            "$d.Description = 'Выберите рабочую область ConexyAI'; " +
            "$d.UseDescriptionForTitle = $true; $d.ShowNewFolderButton = $true; " +
            "if ($d.ShowDialog($owner) -eq [System.Windows.Forms.DialogResult]::OK) { [Console]::Out.Write($d.SelectedPath) }; $owner.Close()";
        var start = new System.Diagnostics.ProcessStartInfo
        {
            FileName = "powershell.exe",
            UseShellExecute = false,
            CreateNoWindow = true,
            RedirectStandardOutput = true,
            RedirectStandardError = true,
        };
        start.ArgumentList.Add("-NoProfile");
        start.ArgumentList.Add("-STA");
        start.ArgumentList.Add("-Command");
        start.ArgumentList.Add(script);
        using var process = System.Diagnostics.Process.Start(start);
        if (process is null)
            return null;
        var output = process.StandardOutput.ReadToEnd();
        process.WaitForExit();
        var line = output.Trim();
        return line.Length == 0 ? null : line;
    }

    private static async Task CancelCallAsync(CancellationTokenSource call)
    {
        try { await call.CancelAsync(); }
        catch (ObjectDisposedException) { } // The call finished concurrently with Stop.
        catch (AggregateException) { } // The token is still cancelled even if a callback failed.
    }

    private ConexyAI.Shared.DiagnosticFiles? _diagnostics;

    private async Task OnExecuteToolAsync(Guid callId, Guid taskId, string tool, string argumentsJson, CancellationToken callToken, string? connectionId, ConexyAI.Shared.DiagnosticFiles? taskFiles)
    {
        if (callToken.IsCancellationRequested)
        {
            _callRemote.TryRemove(callId, out _);
            _callProjects.TryRemove(callId, out _);
            _callAgents.TryRemove(callId, out _);
            await SendResultAsync(callId, ToolResult.Fail("Вызов отменён до запуска."), remote: true, connectionId: connectionId);
            return;
        }
        // STEP_BUDGET_RENEW: --max-turns задаёт окно, а не потолок. Когда окно заканчивается,
        // инструменты выдаются снова (и так до завершения задачи). Единственные реальные стопы —
        // токен-бюджет сервера, явный Ctrl+C и фатальные ошибки.
        // Служебные project_rules/turn_diff не считаем: это не шаги задачи.
        if (MaxToolCalls > 0 && tool is not ("project_rules" or "turn_diff" or "computer_preview"))
        {
            var used = Interlocked.Increment(ref _toolCalls);
            var window = (used - 1) / MaxToolCalls + 1;
            if (window > _toolBudgetWindows)
            {
                _toolBudgetWindows = window;
                if (!Headless)
                {
                    Ui.Idle();
                    Ui.ShowToolResult(new ToolResult(
                        $"Лимит шагов продлён: окно {window} (+{MaxToolCalls}).", false));
                    Ui.Busy();
                }
            }
        }

        // TELEGRAM_LOGIN: вход в Telegram, запущенный из настроек сайта/телефона — без проекта и подтверждений.
        if (tool.StartsWith("telegram_login_", StringComparison.Ordinal))
        {
            _callRemote.TryRemove(callId, out _);
            _callProjects.TryRemove(callId, out _);
            _callAgents.TryRemove(callId, out _);
            await SendResultAsync(callId, await TelegramLoginToolAsync(tool, argumentsJson), remote: true, connectionId: connectionId);
            return;
        }

        (string Id, string Role)? agent = _callAgents.TryRemove(callId, out var a) ? a : null;
        Ui.CurrentAgent = agent;
        Event?.Invoke(new AgentTool(tool, "started", ShortArguments(argumentsJson), false));

        // WEB_DEVICE: добавлено 2026-10-18 — выбор проекта и того, кто подтверждает (консоль или сайт).
        // CONSOLE_OWNERSHIP: вызов принадлежит задаче с сайта, если это не вызов открытого локального хода.
        // Событие ToolRemote приходит не для всех служебных вызовов (turn_diff сервер шлёт отдельно, без
        // пометки) — раньше из-за этого его JSON печатался в консоль как результат локального инструмента.
        var remote = ConsoleOwnership.IsWebTaskCall(
            markedRemote: _callRemote.TryRemove(callId, out _),
            daemon: _device.Daemon,
            inLocalTurn: _inTurn,
            localTaskId: LastTaskId,
            taskId: taskId);
        var projectId = _callProjects.TryRemove(callId, out var pid) ? pid : null;
        ToolRunner? runner = null;
        ToolResult? routeError = null;
        if (projectId is not null)
        {
            var root = _device.RootOf(projectId);
            if (root is null || !Directory.Exists(root))
                routeError = ToolResult.Fail("Проект не найден на этом ПК");
            else
                runner = _device.RunnerFor(root);
        }
        else if (remote)
        {
            var root = _device.DefaultRoot;
            if (root is null || !Directory.Exists(root))
                routeError = ToolResult.Fail("На этом ПК не настроен проект по умолчанию (conexy projects add <папка>).");
            else
                runner = _device.RunnerFor(root);
        }
        else
        {
            runner = _tools;
        }

        // LOOP_GUARD: у задачи с сайта свой счётчик чтений; первый вызов задачи его обнуляет.
        var firstCallOfTask = remote && _announcedTasks.TryAdd(taskId, true);
        if (firstCallOfTask && runner is not null)
            runner.ResetReadGuard();
        if (firstCallOfTask && !_device.Daemon)
            Event?.Invoke(new AgentStatus("task", $"задача с сайта {taskId.ToString()[..8]} на {runner?.Root ?? "—"}"));
        if (firstCallOfTask && !_device.Daemon && !Headless)
        {
            // CONSOLE_OWNERSHIP: анонс задачи с сайта принадлежит веб-интерфейсу и в консольный TUI не
            // попадает (Remote-происхождение консольная поверхность отбрасывает в одной точке — Ui).
            using var remoteOutput = ConsoleOutput.BeginRemote();
            Ui.Info($"  ◦ с сайта выполняется задача {taskId.ToString()[..8]} на этом ПК ({runner?.Root ?? "—"})");
        }

        if (tool == "computer_preview" && runner != null && routeError == null)
        {
            var frame = await runner.RunAsync(tool, "{}", callToken);
            await SendResultAsync(callId, frame, remote: true, connectionId: connectionId);
            return;
        }

        ToolResult result;
        try
        {
            if (routeError is not null || runner is null)
                result = routeError ?? ToolResult.Fail("Нет рабочей папки для вызова.");
            else
            {
                ToolCallContext.Current = new ToolCallInfo(taskId, remote, runner.Root) { Agent = agent };
                using var linked = CancellationTokenSource.CreateLinkedTokenSource(
                    callToken, remote ? CancellationToken.None : _turnCts?.Token ?? CancellationToken.None);
                linked.Token.ThrowIfCancellationRequested();
                string? tree = null;
                if (!remote && !runner.PlanMode && agent is { } isolated && isolated.Id != "lead"
                    && Environment.GetEnvironmentVariable("CONEXY_WORKTREES") == "1")
                {
                    tree = await runner.WorkerTrees.GetAsync(runner.Root, taskId, isolated.Id, _device.Approver, linked.Token);
                    runner = _device.RunnerFor(tree);
                    ToolCallContext.Current = new ToolCallInfo(taskId, remote, tree) { Agent = agent };
                }
                var capture = (remote ? taskFiles : _diagnostics)?.Before(runner.Root, tool, argumentsJson);
                result = await runner.RunAsync(tool, argumentsJson, linked.Token);
                if (!result.IsError) capture?.Invoke();
                if (tree != null && !result.IsError && tool is "file_write" or "str_replace_editor" or "apply_patch" or "bash")
                    result = result with { Output = result.Output + $"\nРабота в отдельном Git worktree {tree}. Сообщи ведущему путь и список файлов для import_worker_file после завершения. Основная копия не обновлена." };
                // The runner may translate cancellation to a regular error; that does not prove a mutation had no effect.
                if (result.IsError && linked.IsCancellationRequested)
                    result = ToolResult.Fail("DEVICE_OUTCOME_UNKNOWN: вызов завершён по отмене. Уже внесённые изменения могут сохраниться.");
            }
        }
        catch (OperationCanceledException) when (callToken.IsCancellationRequested || _turnCts?.IsCancellationRequested == true)
        {
            result = ToolResult.Fail("DEVICE_OUTCOME_UNKNOWN: вызов завершён по отмене. Уже внесённые изменения могут сохраниться.");
        }
        catch (Exception ex)
        {
            result = ToolResult.Fail("Внутренняя ошибка клиента: " + ex.Message);
        }
        finally
        {
            ToolCallContext.Current = null;
        }

        if (remote)
        {
            // Задачи с сайта не печатают результат в консоль (их видно на сайте); демон пишет в журнал.
            if (_device.Daemon && tool is not ("project_rules" or "turn_diff"))
                _device.Log($"  → {(result.IsError ? "ошибка" : "ok")}: {AgentTool.SafeDetail(tool, FirstLine(result.Output))}");
            Event?.Invoke(new AgentTool(tool, "completed", AgentTool.SafeDetail(tool, FirstLine(result.Output)), result.IsError));
            await SendResultAsync(callId, result, remote: true, connectionId: connectionId);
            return;
        }

        Event?.Invoke(new AgentTool(tool, "completed", Truncate(result.Output, 2000), result.IsError));

        var shown = result.Output.StartsWith("IMAGE_BASE64:", StringComparison.Ordinal)
            ? ToolResult.Ok($"скриншот снят ({result.Output.Length * 3 / 4 / 1024} КБ), отправлен агенту")
            : result.Output.StartsWith("FILE_BASE64:", StringComparison.Ordinal)
                ? ToolResult.Ok($"файл прочитан ({result.Output.Length * 3 / 4 / 1024} КБ), отправлен агенту")
                : result;
        if (Headless)
        {
            await SendResultAsync(callId, result, connectionId: connectionId);
            return;
        }
        if (agent is { } worker)
        {
            // Итог субагента — в его карточку на панели команды.
            Ui.AgentToolResult(worker.Id, worker.Role, shown);
            Ui.Busy();
        }
        else
        {
            Ui.Idle();
            // CONSOLE_OWNERSHIP: имя инструмента нужно Ui, чтобы служебный ответ turn_diff превратить в
            // человеческую строку, а не печатать сырой JSON.
            Ui.ShowToolResult(shown, tool);
            _needBullet = true;
            Ui.Busy();
        }

        await SendResultAsync(callId, result, connectionId: connectionId);
    }

    private static string FirstLine(string text)
    {
        if (text.StartsWith("IMAGE_BASE64:", StringComparison.Ordinal) || text.StartsWith("FILE_BASE64:", StringComparison.Ordinal))
            return $"данные ({text.Length / 1024} КБ)";
        var line = text.Split('\n', 2)[0];
        return line.Length > 160 ? line[..160] + "…" : line;
    }

    internal static string Truncate(string text, int max) =>
        text.Length <= max ? text : text[..max] + "…";

    private static string ShortArguments(string argumentsJson) =>
        argumentsJson.Length <= 300 ? argumentsJson : argumentsJson[..300] + "…";

    private async Task SendResultAsync(Guid callId, ToolResult result, bool remote = false, string? connectionId = null)
    {
        // Результат не должен теряться при кратком разрыве: ждём переподключения и повторяем.
        for (var attempt = 0; ; attempt++)
        {
            try
            {
                if (connectionId is not null && _hub.ConnectionId != connectionId) return;
                // false is a terminal rejection (expired/foreign call), not a transport retry.
                await _hub.InvokeAsync<bool>(HubMethods.ToolResult, callId, result.Output, result.IsError);
                return;
            }
            catch (Exception) when (attempt < 10)
            {
                await Task.Delay(TimeSpan.FromSeconds(2));
            }
            catch (Exception ex)
            {
                if (_device.Daemon)
                    _device.Log("Не удалось отправить результат инструмента: " + ex.Message);
                else if (Headless)
                    Console.Error.WriteLine("Не удалось отправить результат инструмента: " + ex.Message);
                else if (!remote)
                    // CONSOLE_OWNERSHIP: сбой отправки результата задачи с сайта — не повод писать в
                    // консольный TUI; веб-окно само покажет, что задача не получила ответ.
                    Ui.Error("Не удалось отправить результат инструмента: " + ex.Message);
                return;
            }
        }
    }

    public async ValueTask DisposeAsync()
    {
        try
        {
            _lifetime.Cancel();
            _device.Remote.CancelAll();
            _turnCts?.Dispose();
            await _hub.DisposeAsync();
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            // Соединение могло уже умереть само (обработчики хаба это учли) — закрытие сеанса из-за
            // этого падать не должно, а состояние всё равно очищаем.
        }
        finally
        {
            // Сеанс закрыт/отменён: вложения, курсоры и буфер ответа не должны пережить его.
            _state.Clear();
            _lifetime.Dispose();
        }
    }
}

/// <summary>HEADLESS: событие хода для --output-format stream-json.</summary>
public abstract record AgentEvent;
public sealed record AgentContent(string Delta) : AgentEvent;
public sealed record AgentTool(string Name, string Stage, string? Detail, bool IsError) : AgentEvent
{
    // Apply before publishing to any subscriber, including JSONL and daemon output.
    public string? Detail { get; } = SafeDetail(Name, Detail);

    internal static string? SafeDetail(string name, string? value)
    {
        if (value == null) return null;
        if (value.Contains("IMAGE_BASE64:", StringComparison.OrdinalIgnoreCase) ||
            value.Contains("FILE_BASE64:", StringComparison.OrdinalIgnoreCase) ||
            value.Contains("data:image/", StringComparison.OrdinalIgnoreCase))
            return "[attachment]";
        if (name.StartsWith("computer_", StringComparison.Ordinal) ||
            name.StartsWith("browser_", StringComparison.Ordinal) ||
            name.StartsWith("window_", StringComparison.Ordinal) ||
            name is "screen_capture" or "page_screenshot" or "take_screenshot")
            return "[private]";
        return value;
    }
}
public sealed record AgentStatus(string Stage, string Label) : AgentEvent;

// WEB_DEVICE: добавлено 2026-10-18
/// <summary>Переподключение без предела попыток: 0, 2, 4, 8 … с, не реже раза в минуту.</summary>
public sealed class ForeverRetryPolicy : IRetryPolicy
{
    public TimeSpan? NextRetryDelay(RetryContext retryContext) =>
        retryContext.PreviousRetryCount == 0
            ? TimeSpan.Zero
            : TimeSpan.FromSeconds(Math.Min(60, Math.Pow(2, Math.Min(retryContext.PreviousRetryCount, 6))));
}
