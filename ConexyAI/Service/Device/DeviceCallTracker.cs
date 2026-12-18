using System.Collections.Concurrent;
using ConexyAI.Hub;
using Microsoft.AspNetCore.SignalR;

namespace ConexyAI.Service.Device;

// The call ID and the original authenticated connection form a single acknowledgement boundary.
// A timeout/disconnect is not proof of failure; never dispatch another mutation automatically in that turn.
internal sealed class DeviceCallTracker(
    IHubContext<ConexyHub> hub, ILogger logger, string device, string cancelEvent)
{
    internal const string UnknownPrefix = "DEVICE_OUTCOME_UNKNOWN:";
    internal const string UnknownMessage =
        "Итог действия на устройстве неизвестен: оно могло выполниться полностью или частично. " +
        "Не повторяй действие и не запускай другое изменение на этом устройстве в этом ходе. " +
        "Сообщи пользователю; перед повтором проверь фактическое состояние.";

    private sealed class Pending(Guid userId, Guid taskId, string connectionId, bool mayMutate)
    {
        public readonly Guid UserId = userId;
        public readonly Guid TaskId = taskId;
        public readonly string ConnectionId = connectionId;
        public readonly bool MayMutate = mayMutate;
        public readonly TaskCompletionSource<DeviceToolOutcome> First = new(TaskCreationOptions.RunContinuationsAsynchronously);
        public bool Dispatched;
        public bool Final;
        public DateTime? UnknownSince;
        public Task Notice = Task.CompletedTask;
    }

    private readonly ConcurrentDictionary<Guid, Pending> _pending = new();
    private readonly ConcurrentDictionary<(Guid User, Guid Task), DateTime> _fencedTurns = new();
    private static readonly TimeSpan LateWindow = TimeSpan.FromMinutes(3);
    private static readonly TimeSpan TurnWindow = TimeSpan.FromHours(2);

    internal static DeviceToolOutcome Unknown(string? detail = null) =>
        new(string.IsNullOrWhiteSpace(detail) ? UnknownMessage : detail + " " + UnknownMessage, true)
        { OutcomeUnconfirmed = true };

    internal bool IsFenced(Guid userId, Guid taskId) =>
        _fencedTurns.TryGetValue((userId, taskId), out var until) && until > DateTime.UtcNow;

    internal async Task<DeviceToolOutcome> RunAsync(
        Guid userId, Guid taskId, string connectionId, bool mayMutate, TimeSpan timeout,
        string timeoutMessage, Func<Guid, CancellationToken, Task> dispatch, CancellationToken ct,
        Func<Guid, CancellationToken, Task>? prepare = null)
    {
        Reap();
        var callId = Guid.NewGuid();
        var pending = new Pending(userId, taskId, connectionId, mayMutate);
        _pending[callId] = pending;
        var dispatchAttempted = false;
        try
        {
            if (prepare != null) await prepare(callId, ct);
            ct.ThrowIfCancellationRequested();
            lock (pending)
            {
                if (pending.First.Task.IsCompletedSuccessfully) return pending.First.Task.Result;
                if (mayMutate && IsFenced(userId, taskId)) return Unknown();
                // Even a transport exception after entering dispatch cannot show whether the device received it.
                dispatchAttempted = pending.Dispatched = true;
            }
            await dispatch(callId, ct);
            var outcome = await pending.First.Task.WaitAsync(timeout, ct);
            if (outcome.OutcomeUnconfirmed) await RequestCancelAsync(connectionId, callId);
            return outcome;
        }
        catch (OperationCanceledException) when (ct.IsCancellationRequested)
        {
            if (dispatchAttempted)
            {
                if (mayMutate) MarkUncertain(callId, pending, Unknown());
                await RequestCancelAsync(connectionId, callId);
            }
            throw;
        }
        catch (TimeoutException) when (dispatchAttempted)
        {
            var result = mayMutate
                ? MarkUncertain(callId, pending, Unknown(timeoutMessage))
                : new DeviceToolOutcome(timeoutMessage, true);
            await RequestCancelAsync(connectionId, callId);
            return result;
        }
        catch (Exception ex) when (dispatchAttempted && mayMutate)
        {
            logger.LogDebug(ex, "{Device} tool transport failed after dispatch attempt ({CallId}).", device, callId);
            var result = MarkUncertain(callId, pending, Unknown());
            await RequestCancelAsync(connectionId, callId);
            return result;
        }
        finally
        {
            lock (pending)
            {
                if (pending.Final || pending.UnknownSince is null)
                    _pending.TryRemove(new KeyValuePair<Guid, Pending>(callId, pending));
            }
        }
    }

    internal void Disconnected(string connectionId, string disconnectMessage)
    {
        foreach (var (callId, pending) in _pending)
        {
            if (pending.ConnectionId != connectionId) continue;
            lock (pending)
            {
                if (pending.Dispatched && pending.MayMutate)
                    MarkUncertain(callId, pending, Unknown(disconnectMessage));
                else
                    Complete(connectionId, callId, new DeviceToolOutcome(disconnectMessage, true));
            }
        }
    }

    internal bool Complete(string connectionId, Guid callId, DeviceToolOutcome outcome)
    {
        if (!_pending.TryGetValue(callId, out var pending) || pending.ConnectionId != connectionId)
            return false;
        lock (pending)
        {
            if (pending.Final || (pending.UnknownSince is { } unknown && DateTime.UtcNow - unknown >= LateWindow))
                return false;
            if (outcome.OutcomeUnconfirmed && pending.MayMutate)
            {
                MarkUncertain(callId, pending, outcome);
                return true;
            }

            pending.Final = true;
            pending.First.TrySetResult(outcome);
            if (pending.UnknownSince is not null)
                QueueNotice(callId, pending, outcome.IsError ? "failed" : "completed");
            _pending.TryRemove(new KeyValuePair<Guid, Pending>(callId, pending));
            return true;
        }
    }

    private DeviceToolOutcome MarkUncertain(Guid callId, Pending pending, DeviceToolOutcome outcome)
    {
        lock (pending)
        {
            if (pending.First.Task.IsCompletedSuccessfully)
                return pending.First.Task.Result;
            pending.UnknownSince = DateTime.UtcNow;
            _fencedTurns[(pending.UserId, pending.TaskId)] = pending.UnknownSince.Value + TurnWindow;
            pending.First.TrySetResult(outcome);
            QueueNotice(callId, pending, "unknown");
            return outcome;
        }
    }

    private void QueueNotice(Guid callId, Pending pending, string state) =>
        pending.Notice = NotifyAsync(pending.Notice, callId, pending, state);

    private async Task NotifyAsync(Task previous, Guid callId, Pending pending, string state)
    {
        await Task.Yield(); // Never call a hub client while holding the pending call's lock.
        await previous;
        try
        {
            using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(1));
            // No tool arguments/output in user-wide notifications, only a state and opaque IDs.
            await hub.Clients.User(pending.UserId.ToString()).SendAsync(HubEvents.OnDeviceCallState, new
            {
                callId = callId.ToString(),
                taskId = pending.TaskId.ToString(),
                device,
                state
            }, timeout.Token).WaitAsync(timeout.Token);
        }
        catch (Exception ex)
        {
            logger.LogDebug(ex, "Could not report {Device} tool state ({CallId}).", device, callId);
        }
    }

    private async Task RequestCancelAsync(string connectionId, Guid callId)
    {
        try
        {
            using var limit = new CancellationTokenSource(TimeSpan.FromSeconds(1));
            // Never route cancellation to a newer connection, another phone or an active daemon.
            await hub.Clients.Client(connectionId).SendAsync(cancelEvent, callId, limit.Token).WaitAsync(limit.Token);
        }
        catch (Exception ex)
        {
            logger.LogDebug(ex, "{Device} tool cancellation delivery is unconfirmed ({CallId}).", device, callId);
        }
    }

    private void Reap()
    {
        var now = DateTime.UtcNow;
        foreach (var (callId, pending) in _pending)
        {
            lock (pending)
                if (pending.UnknownSince is { } since && now - since >= LateWindow)
                    _pending.TryRemove(new KeyValuePair<Guid, Pending>(callId, pending));
        }
        foreach (var entry in _fencedTurns)
            if (entry.Value <= now)
                _fencedTurns.TryRemove(entry);
    }
}
