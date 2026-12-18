using System.Collections.Concurrent;
using System.Runtime.CompilerServices;
using System.Text.Json;
using ConexyAI.Hub;
using ConexyAI.Service.Device;
using ConexyAI.Service.Phone;
using Microsoft.AspNetCore.SignalR;
using Microsoft.Extensions.Logging.Abstractions;

internal static class DeviceCancellationTests
{
    [ModuleInitializer]
    internal static void Register()
    {
        TestRegistry.Add("device cancellation: Stop is sent only to the original PC and is not an acknowledgement", StopPcAsync);
        TestRegistry.Add("device cancellation: phone timeout fences mutations and accepts a late original result", PhoneTimeoutAsync);
        TestRegistry.Add("device cancellation: old phone timer is an unknown outcome, not a confirmed failure", LegacyTimerAsync);
    }

    private static async Task StopPcAsync()
    {
        var hub = new Hub();
        var bridge = new DeviceToolBridge(hub, NullLogger<DeviceToolBridge>.Instance);
        var owner = Guid.NewGuid();
        var task = Guid.NewGuid();
        bridge.Register(owner, "work-pc", "PC");
        using var stop = new CancellationTokenSource();

        var run = bridge.ExecuteAsync(owner, task, "bash", """{"command":"echo hello"}""", stop.Token);
        var id = (Guid)(await hub.NextAsync(HubEvents.ExecuteTool)).Args[0]!;
        bridge.Register(owner, "other-pc", "Other PC");
        stop.Cancel();
        try { await run; throw new InvalidOperationException("Stop must end the server wait"); }
        catch (OperationCanceledException) when (stop.IsCancellationRequested) { }
        var cancel = await hub.NextAsync(HubEvents.CancelDeviceTool);
        Assert(cancel.Destination == "client:work-pc" && (Guid)cancel.Args[0]! == id,
            "only the original authenticated connection is sent the matching call ID");
        var unknown = await hub.NextAsync(HubEvents.OnDeviceCallState);
        Assert(unknown.Destination == $"user:{owner}" && Field(unknown, "state") == "unknown",
            "the owner's UI must not infer that the device stopped");
        Assert(!bridge.Complete("other-pc", id, "ok", false), "a different device does not acknowledge the old call");
        Assert(bridge.Complete("work-pc", id, "DEVICE_OUTCOME_UNKNOWN: work stopped after dispatch", true),
            "a cancellation response that might leave effects is accepted only as interim");
        Assert(bridge.Complete("work-pc", id, "done", false), "the matching late result is accepted");
        var final = await hub.NextAsync(HubEvents.OnDeviceCallState, "completed");
        Assert(final.Destination == $"user:{owner}" && Field(final, "taskId") == task.ToString(), "late notice stays with its task");
        var attempt = await bridge.ExecuteAsync(owner, task, "bash", """{"command":"echo hello"}""", CancellationToken.None);
        Assert(attempt.OutcomeUnconfirmed && hub.Sent.Count(e => e.Method == HubEvents.ExecuteTool) == 1,
            "a late confirmation does not silently retry the original action in the same model turn");
    }

    private static async Task PhoneTimeoutAsync()
    {
        var hub = new Hub();
        var owner = Guid.NewGuid();
        var task = Guid.NewGuid();
        var bridge = new PhoneToolBridge(hub, NullLogger<PhoneToolBridge>.Instance, _ => TimeSpan.FromMilliseconds(100));
        bridge.Register(owner, "phone", """{"widgetProtocol":1}""");
        bridge.SetForeground(owner, "phone", true);
        const string args = """{"title":"Hello","body":"Note"}""";
        var first = bridge.ExecuteAsync(owner, task, "phone_widget_preview", args, CancellationToken.None);
        var sent = await hub.NextAsync(HubEvents.PhoneTool);
        var id = Guid.Parse(Field(sent, "callId")!);
        Assert((await first).OutcomeUnconfirmed, "no terminal outcome was observed");
        var cancellation = await hub.NextAsync(HubEvents.CancelPhoneTool);
        Assert(cancellation.Destination == "client:phone" && (Guid)cancellation.Args[0]! == id, "cancel original call");
        Assert((await bridge.ExecuteAsync(owner, task, "phone_widget_preview", args, CancellationToken.None)).OutcomeUnconfirmed,
            "the same turn cannot resubmit a mutation");

        Assert(bridge.Complete("phone", id, "DEVICE_OUTCOME_UNKNOWN: work may have been partly applied", true),
            "the native cancellation does not confirm failure after possible state changes");
        Assert(bridge.Complete("phone", id, "WIDGET_PIN_REQUESTED", false), "late terminal result from original connection");
        Assert(!bridge.Complete("phone", id, "WIDGET_PIN_REQUESTED", false), "late result is consumed once");
        await hub.NextAsync(HubEvents.OnDeviceCallState, "completed");
        Assert(hub.Sent.Count(e => e.Method == HubEvents.PhoneTool) == 1, "there is no automatic replay");
    }

    private static async Task LegacyTimerAsync()
    {
        var hub = new Hub();
        var owner = Guid.NewGuid();
        var task = Guid.NewGuid();
        var bridge = new PhoneToolBridge(hub, NullLogger<PhoneToolBridge>.Instance);
        bridge.Register(owner, "phone", """{"widgetProtocol":1}""");
        bridge.SetForeground(owner, "phone", true);
        const string args = """{"title":"Hello","body":"Note"}""";
        var first = bridge.ExecuteAsync(owner, task, "phone_widget_preview", args, CancellationToken.None);
        var id = Guid.Parse(Field(await hub.NextAsync(HubEvents.PhoneTool), "callId")!);
        Assert(bridge.Complete("phone", id, "Тайм-аут: инструмент phone_widget_preview не ответил за 120 с", true),
            "legacy timer is accepted as an interim result");
        Assert((await first).OutcomeUnconfirmed, "legacy timeouts are conservatively fenced");
        await hub.NextAsync(HubEvents.OnDeviceCallState, "unknown");
    }

    private static string? Field(Sent sent, string key) =>
        JsonSerializer.SerializeToElement(sent.Args[0]).TryGetProperty(key, out var value) ? value.GetString() : null;

    private static void Assert(bool condition, string message) => TestRegistry.Assert(condition, message);

    private sealed record Sent(string Destination, string Method, object?[] Args);

    private sealed class Hub : IHubContext<ConexyHub>, IHubClients
    {
        public ConcurrentQueue<Sent> Sent { get; } = new();
        public IHubClients Clients => this;
        public IGroupManager Groups { get; } = new FakeGroupManager();

        public async Task<Sent> NextAsync(string method, string? state = null)
        {
            using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(5));
            while (true)
            {
                var sent = Sent.FirstOrDefault(e => e.Method == method && (state == null || Field(e, "state") == state));
                if (sent != null) return sent;
                await Task.Delay(10, timeout.Token);
            }
        }

        public IClientProxy All => throw new NotSupportedException();
        public IClientProxy AllExcept(IReadOnlyList<string> ids) => throw new NotSupportedException();
        public IClientProxy Client(string id) => new Proxy(this, "client:" + id);
        IClientProxy IHubClients<IClientProxy>.Clients(IReadOnlyList<string> ids) => throw new NotSupportedException();
        public IClientProxy Group(string name) => throw new NotSupportedException();
        public IClientProxy GroupExcept(string name, IReadOnlyList<string> ids) => throw new NotSupportedException();
        IClientProxy IHubClients<IClientProxy>.Groups(IReadOnlyList<string> names) => throw new NotSupportedException();
        public IClientProxy User(string id) => new Proxy(this, "user:" + id);
        public IClientProxy Users(IReadOnlyList<string> ids) => throw new NotSupportedException();
    }

    private sealed class Proxy(Hub hub, string destination) : IClientProxy
    {
        public Task SendCoreAsync(string method, object?[] args, CancellationToken ct = default)
        {
            hub.Sent.Enqueue(new Sent(destination, method, args));
            return Task.CompletedTask;
        }
    }
}
