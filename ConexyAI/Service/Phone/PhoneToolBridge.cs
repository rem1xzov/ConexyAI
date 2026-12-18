using System.Collections.Concurrent;
using System.Text.Json;
using ConexyAI.Hub;
using ConexyAI.Service.Device;
using Microsoft.AspNetCore.SignalR;

namespace ConexyAI.Service.Phone;

// PHONE_AGENT: добавлено 2026-10-29 — исполнение инструментов агента на телефоне пользователя.
// Это отдельный мост рядом с DeviceToolBridge: телефон и ПК не вытесняют друг друга. Сервер ведёт
// агентский цикл, а phone_* выполняет нативный плагин приложения: событие PhoneTool → PhoneToolResult.

/// <summary>Only the version of the declarative widget protocol is retained.</summary>
public sealed record PhoneInfo(int WidgetProtocol);

public interface IPhoneToolBridge
{
    /// <summary>Регистрирует подключение как телефон пользователя (повторяется после каждого переподключения).</summary>
    bool Register(Guid userId, string connectionId, string? infoJson);

    /// <summary>Приложение на экране (true) или свёрнуто. Только для зарегистрированного подключения.</summary>
    bool SetForeground(Guid userId, string connectionId, bool foreground);

    /// <summary>Подключён ли телефон пользователя.</summary>
    bool IsOnline(Guid userId);

    /// <summary>Телефон подключён И приложение на экране. Офлайн — всегда false.</summary>
    bool IsForeground(Guid userId);

    bool IsPhoneConnection(Guid userId, string connectionId);

    PhoneInfo? GetInfo(Guid userId);

    /// <summary>Ждёт регистрации телефона до <paramref name="timeout"/>. True — телефон на связи.</summary>
    Task<bool> WaitForOnlineAsync(Guid userId, TimeSpan timeout, CancellationToken ct);

    Task<DeviceToolOutcome> ExecuteAsync(Guid userId, Guid taskId, string tool, string argumentsJson, CancellationToken ct);

    /// <summary>Принимает результат; чужое подключение результат принять не может.</summary>
    bool Complete(string connectionId, Guid callId, string output, bool isError);

    void Unregister(string connectionId);
}

public sealed class PhoneToolBridge : IPhoneToolBridge
{
    /// <summary>Начало текста ошибки, когда связь с телефоном потеряна (по нему агент не повторяет вызовы).</summary>
    public const string OfflinePrefix = "Связь с телефоном";

    public const string OfflineMessage =
        "Связь с телефоном потеряна: приложение ConexyAI сейчас не подключено к серверу. " +
        "НЕ повторяй вызов и не пробуй другие инструменты телефона — сразу сообщи пользователю, " +
        "что нужно открыть приложение на телефоне (и проверить интернет) и повторить задачу.";


    private sealed record Phone(string ConnectionId, PhoneInfo Info, long Seq, bool Foreground);

    private sealed class PhoneSet
    {
        public readonly object Sync = new();
        public readonly Dictionary<string, Phone> ByConnection = new(StringComparer.Ordinal);
        public DateTime LastSeenAt = DateTime.UtcNow;

        public Phone? Active()
        {
            Phone? best = null;
            foreach (var p in ByConnection.Values)
                if (best is null || (p.Foreground && !best.Foreground) || (p.Foreground == best.Foreground && p.Seq > best.Seq))
                    best = p;
            return best;
        }
    }

    private readonly IHubContext<ConexyHub> _hub;
    private readonly ILogger<PhoneToolBridge> _logger;
    private readonly Func<string, TimeSpan> _timeoutFor;
    private readonly ConcurrentDictionary<Guid, PhoneSet> _phones = new();
    private readonly ConcurrentDictionary<Guid, List<TaskCompletionSource>> _waiters = new();
    private readonly DeviceCallTracker _calls;
    private long _sequence;

    public PhoneToolBridge(IHubContext<ConexyHub> hub, ILogger<PhoneToolBridge> logger, Func<string, TimeSpan>? timeoutFor = null)
    {
        _hub = hub;
        _logger = logger;
        _calls = new DeviceCallTracker(hub, logger, "phone", HubEvents.CancelPhoneTool);
        _timeoutFor = timeoutFor ?? PhoneToolCatalog.TimeoutFor;
    }

    private Phone? Active(Guid userId)
    {
        if (!_phones.TryGetValue(userId, out var set))
            return null;
        lock (set.Sync)
            return set.Active();
    }

    public bool IsOnline(Guid userId) => Active(userId) is not null;

    public bool IsForeground(Guid userId) => Active(userId)?.Foreground == true;

    public bool IsPhoneConnection(Guid userId, string connectionId)
    {
        if (!_phones.TryGetValue(userId, out var set)) return false;
        lock (set.Sync) return set.ByConnection.ContainsKey(connectionId);
    }

    public PhoneInfo? GetInfo(Guid userId) => Active(userId)?.Info;

    public bool Register(Guid userId, string connectionId, string? infoJson)
    {
        var info = ParseInfo(infoJson);
        if (info is null)
        {
            Unregister(connectionId);
            return false;
        }
        var seq = Interlocked.Increment(ref _sequence);
        var set = _phones.GetOrAdd(userId, _ => new PhoneSet());
        lock (set.Sync)
        {
            var foreground = set.ByConnection.TryGetValue(connectionId, out var previous) && previous.Foreground;
            set.ByConnection[connectionId] = new Phone(connectionId, info, seq, foreground);
            set.LastSeenAt = DateTime.UtcNow;
        }

        _logger.LogDebug("Widget preview registered for authenticated connection");

        if (_waiters.TryRemove(userId, out var waiters))
        {
            lock (waiters)
                foreach (var w in waiters)
                    w.TrySetResult();
        }
        return true;
    }

    public bool SetForeground(Guid userId, string connectionId, bool foreground)
    {
        if (!_phones.TryGetValue(userId, out var set))
            return false;
        lock (set.Sync)
        {
            if (!set.ByConnection.TryGetValue(connectionId, out var phone))
                return false;
            set.ByConnection[connectionId] = phone with { Foreground = foreground };
            set.LastSeenAt = DateTime.UtcNow;
            return true;
        }
    }

    public async Task<bool> WaitForOnlineAsync(Guid userId, TimeSpan timeout, CancellationToken ct)
    {
        if (IsOnline(userId))
            return true;
        if (timeout <= TimeSpan.Zero)
            return false;

        var tcs = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var list = _waiters.GetOrAdd(userId, _ => new List<TaskCompletionSource>());
        lock (list)
            list.Add(tcs);

        // Телефон мог зарегистрироваться между проверкой и добавлением ожидания.
        if (IsOnline(userId))
        {
            lock (list)
                list.Remove(tcs);
            return true;
        }

        try
        {
            await tcs.Task.WaitAsync(timeout, ct);
            return true;
        }
        catch (TimeoutException)
        {
            return IsOnline(userId);
        }
        finally
        {
            lock (list)
                list.Remove(tcs);
        }
    }

    public void Unregister(string connectionId)
    {
        foreach (var (_, set) in _phones)
        {
            lock (set.Sync)
            {
                if (set.ByConnection.Remove(connectionId))
                    set.LastSeenAt = DateTime.UtcNow;
            }
        }

        foreach (var (userId, set) in _phones)
        {
            lock (set.Sync)
            {
                if (set.ByConnection.Count == 0 && DateTime.UtcNow - set.LastSeenAt > TimeSpan.FromMinutes(10))
                    _phones.TryRemove(new KeyValuePair<Guid, PhoneSet>(userId, set));
            }
        }

        _calls.Disconnected(connectionId, OfflineMessage);
    }

    public async Task<DeviceToolOutcome> ExecuteAsync(
        Guid userId, Guid taskId, string tool, string argumentsJson, CancellationToken ct)
    {
        if (!PhoneToolCatalog.TryNormalizeArguments(tool, argumentsJson, out var arguments, out var argError))
            return new DeviceToolOutcome(argError ?? "Некорректные аргументы.", true);

        if (_calls.IsFenced(userId, taskId))
            return DeviceCallTracker.Unknown();

        // A widget preview is interactive: never queue or wake the app to create one.
        if (Active(userId) is not { Foreground: true } phone)
            return new DeviceToolOutcome(OfflineMessage, true);

        var timeoutSpan = _timeoutFor(tool);
        return await _calls.RunAsync(userId, taskId, phone.ConnectionId, true, timeoutSpan,
            $"Телефон не ответил за {timeoutSpan.TotalMinutes:0} мин. Сообщи пользователю.",
            (callId, token) => _hub.Clients.Client(phone.ConnectionId).SendAsync(HubEvents.PhoneTool, new
            {
                callId = callId.ToString(),
                taskId = taskId.ToString(),
                tool,
                arguments,
            }, token), ct);
    }

    public bool Complete(string connectionId, Guid callId, string output, bool isError)
    {
        output ??= string.Empty;
        // Old Android builds report their local timer as a normal error. The underlying OS work
        // may still be running, so do not treat that message as a definitive result.
        if (isError && (output.StartsWith(DeviceCallTracker.UnknownPrefix, StringComparison.Ordinal)
            || output.StartsWith("Таймаут: инструмент ", StringComparison.Ordinal)
            || output.StartsWith("Тайм-аут: инструмент ", StringComparison.Ordinal)))
            return _calls.Complete(connectionId, callId, DeviceCallTracker.Unknown());
        // A client cannot supply an image, free-form text or additional model instructions here.
        var outcome = (isError, output) switch
        {
            (false, "WIDGET_PIN_REQUESTED") => new DeviceToolOutcome(
                "Запрос передан лаунчеру Android. Фактическое добавление на главный экран не подтверждено.", false),
            (_, "WIDGET_CANCELLED") => new DeviceToolOutcome(
                "USER_REJECTED: предпросмотр закрыт пользователем; не повторяй запрос без новой просьбы.", false),
            _ => new DeviceToolOutcome(
                "Предпросмотр недоступен или результат не подтверждён. Не повторяй запрос автоматически.", true)
        };
        return _calls.Complete(connectionId, callId, outcome);
    }

    /// <summary>Older clients, missing/invalid versions, and legacy metadata are not registered.</summary>
    public static PhoneInfo? ParseInfo(string? json)
    {
        if (json is null || json.Length > 256) return null;
        try
        {
            using var doc = JsonDocument.Parse(json, new JsonDocumentOptions { MaxDepth = 2 });
            var root = doc.RootElement;
            if (root.ValueKind != JsonValueKind.Object) return null;
            var fields = root.EnumerateObject().ToArray();
            if (fields.Length != 1 || fields[0].Name != "widgetProtocol") return null;
            var v = fields[0].Value;
            return v.ValueKind == JsonValueKind.Number && v.TryGetInt32(out var n) && n == 1
                ? new PhoneInfo(1) : null;
        }
        catch (JsonException) { return null; }
    }
}
