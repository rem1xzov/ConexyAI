using System.Collections.Concurrent;
using ConexyAI.Contract;
using ConexyAI.Entity;
using ConexyAI.Hub;
using ConexyAI.Repository;
using Microsoft.AspNetCore.SignalR;
using Microsoft.Extensions.Logging;

namespace ConexyAI.Service;

// COMMAND_CONFIRM: расширено 2026-09-20 — подтверждение теперь требуется для любой bash-команды,
// поэтому сервис больше не описывает только "опасные" команды.

// CONFIRM_GATE: добавлено 2026-09-22
/// <summary>
/// Thrown when the confirmation gate itself could not be established (the pending action could
/// not be persisted or announced). The command must NOT run in that case: without a working gate
/// there is nothing to approve, and silently executing it is exactly the bug where the card was
/// rendered but the agent kept going.
/// </summary>
public sealed class CommandConfirmationException : Exception
{
    public CommandConfirmationException(string message, Exception? inner = null)
        : base(message, inner)
    {
    }
}

/// <summary>
/// Coordinates the command-confirmation flow across scopes. The agent loop (scoped background
/// worker) registers a pending action and awaits a <see cref="TaskCompletionSource{TResult}"/>;
/// a later <c>ConfirmAction</c> hub call (separate SignalR scope) resolves it, waking the loop
/// to either run or reject the command. Registered as a singleton so the waiter and the
/// resolver share state.
/// </summary>
public interface IPendingActionService
{
    /// <summary>
    /// Persists a pending action, broadcasts <c>OnPendingActionCreated</c> to the task
    /// group, and blocks until the user confirms. Returns <c>true</c> (approved) or
    /// <c>false</c> (rejected); throws <see cref="CommandConfirmationException"/> when the gate
    /// itself could not be established (the caller must then NOT execute the command), and
    /// <see cref="OperationCanceledException"/> on cancellation/timeout.
    /// When the task is already auto-approved ("allow all for this session") and the request is not
    /// sensitive, returns <c>true</c> at once — no row is persisted and no card is broadcast.
    /// </summary>
    Task<bool> WaitForDecisionAsync(
        Guid actionId,
        Guid userId,
        Guid chatId,
        Guid taskId,
        string command,
        string workingDirectory,
        bool isDangerous,
        CancellationToken ct,
        string? description = null);

    // PHONE_AGENT: добавлено 2026-10-29 — то же ожидание с собственным таймаутом. Метод по умолчанию,
    // чтобы существующие реализации (в т.ч. заглушки тестов) не ломались.
    Task<bool> WaitForDecisionAsync(
        Guid actionId,
        Guid userId,
        Guid chatId,
        Guid taskId,
        string command,
        string workingDirectory,
        bool isDangerous,
        CancellationToken ct,
        string? description,
        TimeSpan? timeout) =>
        WaitForDecisionAsync(actionId, userId, chatId, taskId, command, workingDirectory, isDangerous, ct, description);

    /// <summary>
    /// Resolves the waiter for <paramref name="actionId"/> with the user's decision. When
    /// <paramref name="approveAll"/> is set on an approval, every later command of the same
    /// task runs without asking again ("allow all for this session").
    /// </summary>
    /// CHAT_OWNERSHIP: изменено 2026-09-24 — ревью C1: решение принимается только от владельца задачи
    /// (<paramref name="userId"/>); чужой вызов ничего не меняет и возвращает false.
    Task<bool> ConfirmActionAsync(Guid actionId, Guid userId, bool approved, bool approveAll, CancellationToken ct);

    /// <summary>
    /// True when the user switched the task to "allow all" — the agent then skips the
    /// confirmation round-trip and runs its commands immediately.
    /// </summary>
    bool IsTaskAutoApproved(Guid taskId);

    /// <summary>
    /// Turns "allow all" on/off for a task. Cleared when the task finishes so the next
    /// agent run always starts by asking again.
    /// </summary>
    void SetTaskAutoApproval(Guid taskId, bool enabled);
}

public class PendingActionService : IPendingActionService
{
    // Safety net: a client that never answers must not deadlock the agent loop forever.
    private static readonly TimeSpan ConfirmationTimeout = TimeSpan.FromMinutes(5);

    private readonly IServiceScopeFactory _scopeFactory;
    private readonly IHubContext<ConexyHub> _hubContext;
    private readonly ILogger<PendingActionService> _logger;

    private readonly ConcurrentDictionary<Guid, Waiter> _waiters = new();
    // Tasks the user chose to auto-approve ("allow all for this session").
    private readonly ConcurrentDictionary<Guid, byte> _autoApprovedTasks = new();

    /// <summary>A blocking waiter plus the task it belongs to, so "allow all" can be scoped.</summary>
    private sealed record Waiter(TaskCompletionSource<bool> Tcs, Guid TaskId, Guid UserId);

    public PendingActionService(
        IServiceScopeFactory scopeFactory,
        IHubContext<ConexyHub> hubContext,
        ILogger<PendingActionService> logger)
    {
        _scopeFactory = scopeFactory;
        _hubContext = hubContext;
        _logger = logger;
    }

    public Task<bool> WaitForDecisionAsync(
        Guid actionId,
        Guid userId,
        Guid chatId,
        Guid taskId,
        string command,
        string workingDirectory,
        bool isDangerous,
        CancellationToken ct,
        string? description = null)
        => WaitForDecisionAsync(actionId, userId, chatId, taskId, command, workingDirectory, isDangerous, ct, description, null);

    public async Task<bool> WaitForDecisionAsync(
        Guid actionId,
        Guid userId,
        Guid chatId,
        Guid taskId,
        string command,
        string workingDirectory,
        bool isDangerous,
        CancellationToken ct,
        string? description,
        TimeSpan? timeout)
    {
        // AUTO_APPROVAL: «разрешить всё» уже включено — пользователь ответил за все обычные действия
        // этого хода, поэтому ждать нечего. Возвращаемся ДО записи в БД и до OnPendingActionCreated:
        // карточки и «ожидающей» строки, которую некому нажать, при авто-подтверждении быть не должно.
        // Это ещё и защита от гонки: вызывающий проверяет флаг заранее, но между его проверкой и этим
        // вызовом «разрешить всё» могли включить. Чувствительные запросы (хуки проекта, действия на
        // ПК — у них isDangerous = true) авто-подтверждением не покрываются и по-прежнему спрашивают.
        if (!isDangerous && IsTaskAutoApproved(taskId))
            return true;

        using var scope = _scopeFactory.CreateScope();
        var repository = scope.ServiceProvider.GetRequiredService<IPendingActionRepository>();

        // CONFIRM_GATE: добавлено 2026-09-22 — если состояние подтверждения не удаётся сохранить,
        // бросаем CommandConfirmationException, а не пропускаем команду без подтверждения.
        // Раньше это исключение съедалось в DispatchToolAsync, агент продолжал работу, а карточка
        // навсегда оставалась «ожидающей» — ровно тот баг, когда кнопки ничего не решают.
        try
        {
            await repository.CreateAsync(new PendingActionEntity
            {
                Id = actionId,
                ChatId = chatId,
                TaskId = taskId,
                UserId = userId,
                Command = command,
                WorkingDirectory = workingDirectory,
                Status = PendingActionStatus.Pending
            }, ct);
        }
        catch (OperationCanceledException)
        {
            throw;
        }
        catch (Exception ex)
        {
            _logger.LogError(ex, "Failed to persist pending action {ActionId} for task {TaskId}.", actionId, taskId);
            throw new CommandConfirmationException(
                $"Не удалось создать запрос подтверждения команды: {ex.Message}", ex);
        }

        var tcs = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);
        if (!_waiters.TryAdd(actionId, new Waiter(tcs, taskId, userId)))
        {
            // Duplicate action id: treat as approved so the loop can proceed rather than hang.
            return true;
        }

        using var timeoutCts = CancellationTokenSource.CreateLinkedTokenSource(ct);
        timeoutCts.CancelAfter(timeout ?? ConfirmationTimeout);
        var waitToken = timeoutCts.Token;

        try
        {
            await _hubContext.Clients.Group($"task_{taskId}").SendAsync(HubEvents.OnPendingActionCreated, new PendingActionEvent
            {
                ActionId = actionId,
                ChatId = chatId,
                TaskId = taskId,
                Command = command,
                WorkingDirectory = workingDirectory,
                Status = "Pending",
                CreatedAt = DateTime.UtcNow,
                IsDangerous = isDangerous,
                Description = description,
                AgentId = AgentExecutionContext.AgentId,
                AgentRole = AgentExecutionContext.AgentRole
            }, waitToken);
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            // The card never reached the user, so there is nothing they could approve.
            _waiters.TryRemove(actionId, out _);
            await MarkResolvedQuietlyAsync(actionId, PendingActionStatus.Cancelled);
            _logger.LogError(ex, "Failed to broadcast pending action {ActionId}; command will not run.", actionId);
            throw new CommandConfirmationException(
                $"Не удалось показать запрос подтверждения команды: {ex.Message}", ex);
        }

        using var registration = waitToken.Register(() => tcs.TrySetCanceled(waitToken));

        try
        {
            return await tcs.Task.ConfigureAwait(false);
        }
        catch (OperationCanceledException)
        {
            await MarkResolvedQuietlyAsync(actionId, PendingActionStatus.Cancelled);
            throw;
        }
        finally
        {
            _waiters.TryRemove(actionId, out _);
        }
    }

    // CONFIRM_GATE: добавлено 2026-09-22 — лучшая попытка отметить действие разрешённым;
    // сбой записи не должен маскировать исходную ошибку или отмену.
    private async Task MarkResolvedQuietlyAsync(Guid actionId, PendingActionStatus status)
    {
        try
        {
            await MarkResolvedAsync(actionId, status, CancellationToken.None);
        }
        catch (Exception ex)
        {
            _logger.LogWarning(ex, "Failed to mark pending action {ActionId} as {Status}.", actionId, status);
        }
    }

    public async Task<bool> ConfirmActionAsync(Guid actionId, Guid userId, bool approved, bool approveAll, CancellationToken ct)
    {
        // CHAT_OWNERSHIP: сначала проверка владельца, потом TryRemove — чужой вызов не должен даже
        // «съесть» ожидание, иначе он мог бы отменить команду, просто её «подтвердив».
        if (_waiters.TryGetValue(actionId, out var candidate) && candidate.UserId != userId)
        {
            _logger.LogWarning("ConfirmAction for action {ActionId} refused: caller is not the task owner.", actionId);
            return false;
        }

        if (_waiters.TryRemove(actionId, out var waiter))
        {
            if (approved && approveAll)
            {
                _autoApprovedTasks[waiter.TaskId] = 1;
            }

            var status = approved ? PendingActionStatus.Approved : PendingActionStatus.Rejected;
            // Важно: ожидающий уже вынут из _waiters, поэтому сбой записи в БД не должен оставить агента
            // без решения (он бы ждал до таймаута).
            try
            {
                await MarkResolvedAsync(actionId, status, ct);
            }
            catch (Exception ex) when (ex is not OperationCanceledException)
            {
                _logger.LogWarning(ex, "Failed to mark pending action {ActionId} as {Status}.", actionId, status);
            }
            finally
            {
                waiter.Tcs.TrySetResult(approved);
            }
            _logger.LogInformation(
                "Command {ActionId} {Decision} (allowAll={AllowAll}).",
                actionId,
                approved ? "approved" : "rejected",
                approveAll);
            return true;
        }

        _logger.LogWarning("ConfirmAction for unknown/expired action {ActionId}.", actionId);
        return false;
    }

    public bool IsTaskAutoApproved(Guid taskId) => _autoApprovedTasks.ContainsKey(taskId);

    public void SetTaskAutoApproval(Guid taskId, bool enabled)
    {
        if (enabled)
        {
            _autoApprovedTasks[taskId] = 1;
            return;
        }

        _autoApprovedTasks.TryRemove(taskId, out _);
    }

    private async Task MarkResolvedAsync(Guid actionId, PendingActionStatus status, CancellationToken ct)
    {
        using var scope = _scopeFactory.CreateScope();
        var repository = scope.ServiceProvider.GetRequiredService<IPendingActionRepository>();

        var entity = await repository.GetByIdAsync(actionId, ct);
        if (entity is null)
            return;

        entity.Status = status;
        entity.ResolvedAt = DateTime.UtcNow;
        await repository.UpdateAsync(entity, ct);
    }
}
