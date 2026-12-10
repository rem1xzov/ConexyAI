using ConexyAI.Contract;
using ConexyAI.Service.Device;
using ConexyAI.Entity;
using ConexyAI.Model;
using ConexyAI.Repository;
using Microsoft.AspNetCore.SignalR;

namespace ConexyAI.Service;

/// <summary>
/// Thrown when the user exceeds the configured message quota. The controller maps
/// this specific exception to HTTP 429, keeping it distinct from EF Core and other
/// runtime <see cref="InvalidOperationException"/> failures.
/// </summary>
public class RateLimitExceededException : Exception
{
    public RateLimitExceededException(string message) : base(message) { }
}

// TURN_IN_FLIGHT: добавлено 2026-09-24 — ревью H6. Контроллер отвечает 409 вместо тихого 202.
public sealed class TurnInFlightException : Exception
{
    public TurnInFlightException(Guid taskId)
        : base($"A turn with id '{taskId}' is already queued or running.")
    {
    }
}

public class ConexyService : IConexyService
{
    private readonly IConexyRepository _repository;
    private readonly IConexyQueueGuard _queueGuard;
    private readonly IWebHostEnvironment _environment;
    // SUBSCRIPTION_TIERS: добавлено 2026-09-17
    private readonly ISubscriptionService _subscriptionService;
    // CHAT_OWNERSHIP: добавлено 2026-09-24
    private readonly IChatAccessService _chatAccess;
    // USER_INTEGRATIONS: креды агента (GitHub/MCP), сохранённые на сервере.
    private readonly IUserIntegrationsService _integrations;
    // DESKTOP_AGENT: добавлено 2026-10-15
    private readonly Device.IDeviceToolBridge? _deviceBridge;
    // WEB_DEVICE: добавлено 2026-10-18
    private readonly Device.IDeviceTaskQueue? _deviceQueue;
    private readonly Microsoft.AspNetCore.SignalR.IHubContext<ConexyAI.Hub.ConexyHub>? _hubContext;
    // PHONE_AGENT: добавлено 2026-10-29
    private readonly Phone.IPhoneToolBridge? _phoneBridge;
    private const int MaxRequestsPerWindow = 60;
    private static readonly TimeSpan WindowDuration = TimeSpan.FromMinutes(1);

    // INCOGNITO_CHAT: добавлено 2026-09-20 — stands in for the prompt of an incognito turn.
    internal const string IncognitoPromptPlaceholder = "(incognito)";

    public ConexyService(
        IConexyRepository repository,
        IConexyQueueGuard queueGuard,
        IWebHostEnvironment environment,
        ISubscriptionService subscriptionService,
        IChatAccessService chatAccess,
        IUserIntegrationsService integrations,
        // DESKTOP_AGENT: опциональный — тесты собирают сервис вручную.
        Device.IDeviceToolBridge? deviceBridge = null,
        // WEB_DEVICE: добавлено 2026-10-18 — очередь задач до подключения ПК (опционально — тесты).
        Device.IDeviceTaskQueue? deviceQueue = null,
        Microsoft.AspNetCore.SignalR.IHubContext<ConexyAI.Hub.ConexyHub>? hubContext = null,
        // PHONE_AGENT: опциональный — тесты собирают сервис вручную.
        Phone.IPhoneToolBridge? phoneBridge = null)
    {
        _phoneBridge = phoneBridge;
        _deviceBridge = deviceBridge;
        _deviceQueue = deviceQueue;
        _hubContext = hubContext;
        _chatAccess = chatAccess;
        _repository = repository;
        _queueGuard = queueGuard;
        _environment = environment;
        _subscriptionService = subscriptionService;
        _integrations = integrations;
    }

    public async Task<ConexyResponse> ExecuteAsync(Guid userId, ConexyRequest request, CancellationToken ct = default)
    {
        // Postgres отвергает 0x00 в text (500 на INSERT): вычищаем из промпта до любой записи.
        if (request.Prompt is not null && request.Prompt.Contains('\0'))
            request = request with { Prompt = request.Prompt.Replace("\0", string.Empty) };

        if (!ConexyModelMapper.TryParse(request.Model, out var modelType))
        {
            throw new ArgumentException($"Invalid model: '{request.Model}'. Allowed: ConexyV1-flash, ConexyV1-pro, conexy-coder, conexy-cowork");
        }

        // DESKTOP_AGENT: десктопный режим — для агентов (Coder и, с 2026-10-17, Cowork) и только с подключённым
        // устройством: иначе задача сгорала бы на первом же инструменте и тратила квоту.
        // WEB_DEVICE: изменено 2026-10-18 — офлайн-ПК по выбору веба: "queue" (ждать ПК), "sandbox" (выполнить
        // в песочнице), иначе как раньше — DEVICE_OFFLINE. Десктопный CLI политику не шлёт → поведение прежнее.
        var waitForDevice = false;
        if (request.UseDevice)
        {
            if (modelType is not (ConexyModelType.ConexyCoder or ConexyModelType.ConexyCowork))
                throw new ArgumentException("DEVICE_MODE_UNSUPPORTED: десктопный режим доступен только для conexy-coder и conexy-cowork.");
            if (_deviceBridge is null || !_deviceBridge.IsOnline(userId))
            {
                var policy = request.DeviceOfflinePolicy?.Trim().ToLowerInvariant();
                if (policy == "sandbox")
                    request = request with { UseDevice = false, DeviceTools = null, DeviceProjectId = null, RemoteApprovals = false };
                else if (policy == "queue" && _deviceQueue is not null)
                    waitForDevice = true;
                else
                    throw new ArgumentException("DEVICE_OFFLINE: десктопное приложение не подключено. Запустите conexy и повторите.");
            }
            else if (!string.IsNullOrWhiteSpace(request.DeviceProjectId)
                     && _deviceBridge.GetInfo(userId)?.Projects is { Count: > 0 } projects
                     && projects.All(p => p.Id != request.DeviceProjectId))
            {
                throw new ArgumentException("DEVICE_PROJECT_NOT_FOUND: выбранный проект не найден на ПК.");
            }
        }

        // PHONE_AGENT: телефонный режим — только с реально подключённым телефоном ЭТОГО пользователя и не в «Учениках».
        // Приложение шлёт флаг, как только плагин есть, а RegisterPhone может ещё не добежать — пару секунд
        // ждём, потом тихо работаем как обычный чат (инструменты phone_* без телефона не выдаются).
        if (request.UsePhone)
        {
            var students = request.StudentsMode || NormalizeKind(request.ChatKind) == "students";
            if (students || _phoneBridge is null
                || !await _phoneBridge.WaitForOnlineAsync(userId, TimeSpan.FromSeconds(3), ct))
                request = request with { UsePhone = false };
        }

        // SUBSCRIPTION_TIERS: добавлено 2026-09-17
        var decision = await _subscriptionService.CheckBeforeRunAsync(userId, modelType, ct);
        if (decision.Kind == UsageDecisionKind.LimitExceeded)
        {
            throw new LimitExceededException(decision.LimitName!, decision.ResetsAt ?? DateTime.UtcNow);
        }
        if (decision.Kind == UsageDecisionKind.FallbackToFlash)
        {
            modelType = ConexyModelType.ConexyV1Flash;
        }

        // Rate limiting is disabled in Development so local testing is never blocked
        // by the message quota. In other environments the rolling window still applies.
        if (!_environment.IsDevelopment())
        {
            var windowStart = DateTime.UtcNow.Subtract(WindowDuration);
            var requestsInWindow = await _repository.GetRequestCountInWindowAsync(userId, windowStart, ct);

            if (requestsInWindow >= MaxRequestsPerWindow)
            {
                throw new RateLimitExceededException("Request rate limit exceeded. Please wait a moment and try again.");
            }
        }

        // Session reuse: a non-empty SessionId keeps the same workspace (and task id)
        // across subsequent prompts in the same conversation instead of spawning a new one.
        var taskId = Guid.NewGuid();
        if (!string.IsNullOrWhiteSpace(request.SessionId) && Guid.TryParse(request.SessionId, out var requestedId))
        {
            taskId = requestedId;
        }

        // Read without tracking: this read is only for ownership validation, so keep the
        // instance detached and avoid a later attach/update with the same key hitting the
        // EF Core ChangeTracker conflict.
        var existing = await _repository.GetByIdAsNoTrackingAsync(taskId, ct);

        // Ownership mismatch: never reuse another user's session id.
        if (existing != null && existing.UserId != userId)
        {
            taskId = Guid.NewGuid();
            existing = null;
        }

        // The on-disk workspace is keyed by the chat/thread id (stable for the whole
        // conversation), not by the per-run task id. Fall back to the (own) task id for legacy
        // clients that do not send ChatId yet.
        var chatId = Guid.TryParse(request.ChatId, out var parsedChatId) ? parsedChatId : taskId;

        // CHAT_OWNERSHIP: добавлено 2026-09-24 — ревью C1. Ход в чужом чате означал бы запуск агента
        // в чужом воркспейсе; первый ход в новом чате записывает владельца.
        await _chatAccess.EnsureWritableAsync(
            userId, chatId, request.Incognito, NormalizeKind(request.ChatKind), modelType.ToPublicName(), ct);

        // TURN_IN_FLIGHT: добавлено 2026-09-24 — ревью H6. Раньше второй ход с тем же id сначала
        // ПЕРЕЗАПИСЫВАЛ строку идущего хода (Pending, новый промпт, Result = null), а затем молча
        // отбрасывался дедупликацией очереди с ответом 202 — клиент ждал ответа, который никогда не
        // придёт, а поток первого хода лился во второй пузырь. Теперь id резервируется ДО любых
        // изменений строки, а занятый id — это 409.
        if (!_queueGuard.TryReserve(taskId, chatId))
        {
            throw new TurnInFlightException(taskId);
        }

        try
        {
            // INCOGNITO_CHAT: добавлено 2026-09-20
            // The task row itself has to exist — the queue, dedup guard and rate-limit counter all
            // key off it — but an incognito turn must not leave the user's text behind, so only a
            // placeholder is persisted.
            var storedPrompt = request.Incognito ? IncognitoPromptPlaceholder : request.Prompt;

            ConexyEntity entity;
            if (existing != null)
            {
                // Session reuse: update the existing row in place instead of creating a new
                // instance with the same key.
                entity = existing;
                entity.Model = modelType.ToPublicName();
                entity.Prompt = storedPrompt;
                entity.Status = ConexyStatus.Pending;
                entity.Result = null;
                entity.FinishedAt = null;
                // INCOGNITO_CHAT: the task row of an incognito turn is not linked to its chat.
                entity.ChatId = request.Incognito ? null : chatId;
                await _repository.UpdateAsync(entity, ct);
            }
            else
            {
                entity = new ConexyEntity
                {
                    Id = taskId,
                    UserId = userId,
                    ChatId = request.Incognito ? null : chatId,
                    Model = modelType.ToPublicName(),
                    Prompt = storedPrompt,
                    Status = ConexyStatus.Pending
                };
                entity = await _repository.CreateOrGetAsync(entity, ct);
            }

            // USER_INTEGRATIONS: если клиент не прислал креды, подставляем сохранённые на сервере —
            // так задача работает и с другого устройства, и из фоновых/оркестровых запусков.
            var githubToken = request.GitHubToken;
            var mcpServers = request.McpServers;
            if (string.IsNullOrWhiteSpace(githubToken) || mcpServers is null || mcpServers.Count == 0)
            {
                var stored = await _integrations.GetForRunAsync(userId, ct);
                if (string.IsNullOrWhiteSpace(githubToken))
                    githubToken = stored.GitHubToken;
                if ((mcpServers is null || mcpServers.Count == 0) && stored.McpServers.Count > 0)
                    mcpServers = stored.McpServers.ToList();
            }

            // Ставим задачу в фоновую очередь (GitHub-токен не сохраняется в БД, а передаётся только в памяти).
            var job = new ConexyJob(entity.Id, chatId, userId, modelType, request.Prompt, githubToken, request.GitHubRepo, request.Attachments, request.Thinking, request.ReasoningEffort, request.StudentsMode, request.SmartSearch, request.Incognito, request.AssistantPrefix, request.ChatKind, request.Regenerate, Orchestra: request.Orchestra, McpServers: mcpServers, UseDevice: request.UseDevice,
                            DeviceTools: request.UseDevice ? DeviceToolSanitizer.Clean(request.DeviceTools) : null,
                            // WEB_DEVICE: добавлено 2026-10-18
                            DeviceProjectId: request.UseDevice && !string.IsNullOrWhiteSpace(request.DeviceProjectId) ? request.DeviceProjectId.Trim() : null,
                            RemoteApprovals: request.UseDevice && request.RemoteApprovals,
                                                        UsePhone: request.UsePhone,
                                                        // ISLAND: флаг островка едет агенту, чтобы дописать виджетный промпт.
                                                        Island: request.Island);

            // WEB_DEVICE: ПК офлайн и выбрано «ждать» — задача стоит в очереди устройства, резервация id и чата
            // сохраняется до отправки в работу или отмены (см. DeviceTaskQueue).
            if (waitForDevice)
            {
                _deviceQueue!.Hold(job);
                // ПК мог подключиться, пока мы создавали строку, — тогда не ждём следующего подключения.
                if (_deviceBridge?.IsOnline(userId) == true)
                {
                    await _deviceQueue.DispatchAsync(userId, ct);
                    return ToResponse(entity);
                }

                if (_hubContext is not null)
                {
                    try
                    {
                        await _hubContext.Clients.Group($"task_{entity.Id}").SendAsync(HubEvents.OnAgentStatus, new
                        {
                            stage = "waiting_device",
                            label = "Ожидает подключения ПК",
                            status = "waiting_device",
                            message = "Ожидает подключения ПК",
                            file = (string?)null,
                            agentId = AgentIdentity.Lead.Id,
                            agentRole = AgentIdentity.Lead.Role,
                        }, CancellationToken.None);
                    }
                    catch (Exception)
                    {
                        // Статус — лишь подсказка: веб видит WaitingForDevice в ответе и GET /device/status.
                    }
                }

                return ToResponse(entity) with { WaitingForDevice = true };
            }

            await _queueGuard.EnqueueReservedAsync(job, ct);

            return ToResponse(entity);
        }
        catch
        {
            // Nothing was queued: free the id so the client can retry.
            _queueGuard.MarkCompleted(taskId);
            throw;
        }
    }

    // CHAT_KIND_SYNC: the same whitelist as the history writer uses.
    private static string? NormalizeKind(string? kind) => kind?.Trim().ToLowerInvariant() switch
    {
        "chat" => "chat",
        "projects" => "projects",
        "students" => "students",
        _ => null,
    };

    public async Task<ConexyResponse?> GetByIdAsync(Guid id, Guid userId, CancellationToken ct = default)
    {
        var entity = await _repository.GetByIdAsNoTrackingAsync(id, ct);
        if (entity == null || entity.UserId != userId) return null;
        return ToResponse(entity);
    }

    private static ConexyResponse ToResponse(ConexyEntity e) =>
        new(e.Id, e.UserId, e.Model, e.Prompt, e.Result, e.Status.ToString(), e.CreatedAt, e.FinishedAt);
}