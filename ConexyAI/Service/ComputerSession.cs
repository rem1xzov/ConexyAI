using System.Collections.Concurrent;
using ConexyAI.Contract;
using ConexyAI.Service.Device;

namespace ConexyAI.Service;

// One gate per run, shared by lead and workers. A pause drains accepted actions;
// commands planned against an earlier desktop are discarded, never replayed.
public sealed class ComputerSession
{
    private static readonly ConcurrentDictionary<Guid, ComputerSession> Active = new();
    public static ComputerSession Open(Guid task, Guid user) => Active.GetOrAdd(task, _ => new(user));
    public static ComputerSession? Find(Guid task, Guid user) =>
        Active.TryGetValue(task, out var s) && s.owner == user ? s : null;
    public static void End(Guid task)
    {
        if (!Active.TryRemove(task, out var s)) return;
        lock (s.sync) { s.closed = true; s.resume?.TrySetCanceled(); }
        s.end.Cancel();
    }

    private readonly Guid owner;
    private readonly object sync = new();
    private readonly SemaphoreSlim serial = new(1), viewer = new(1);
    private readonly CancellationTokenSource end = new();
    private TaskCompletionSource? resume;
    private bool closed, executing;
    private int revision;
    private string? target;
    private AgentIdentity? agent;
    private bool requireObservation;
    private DateTime next;
    public ComputerSession(Guid user) => owner = user;
    public record State(bool Paused, bool Executing, int Revision, string? Target);
    public State Status()
    {
        lock (sync) return new(resume != null, executing, revision, target);
    }
    public Task WaitAsync(CancellationToken ct)
    {
        lock (sync) return resume?.Task.WaitAsync(ct) ?? Task.CompletedTask;
    }

    public bool Change(bool pause, int expected)
    {
        lock (sync)
        {
            if (closed || expected != revision || (!pause && executing)) return false;
            if (pause == (resume != null)) return true;
            revision++;
            if (pause) resume = new(TaskCreationOptions.RunContinuationsAsynchronously);
            else { requireObservation = true; resume?.TrySetResult(); resume = null; }
            return true;
        }
    }

    public async Task<bool> EnterAsync(string surface, CancellationToken ct, bool observation = false)
    {
        int initial;
        lock (sync) initial = revision;
        await serial.WaitAsync(ct);
        try
        {
            while (true)
            {
                Task wait;
                lock (sync)
                {
                    if (closed) throw new OperationCanceledException();
                    if (resume == null)
                    {
                        if (initial != revision || (requireObservation && !observation)) { serial.Release(); return false; }
                        agent = AgentExecutionContext.Current;
                        executing = true;
                        target = surface;
                        return true;
                    }
                    wait = resume.Task;
                }
                await wait.WaitAsync(ct);
            }
        }
        catch { serial.Release(); throw; }
    }
    public void Exit(bool observed = false)
    {
        lock (sync) { executing = false; if (observed) requireObservation = false; }
        serial.Release();
    }

    public Guid ChatId { get; set; }
    public string? Project { get; set; }
    public bool Remote { get; set; }
    public record Frame(string Image, object? Marker);
    public async Task<bool> Manual(IConexyBrowserService browser, int expected, int x, int y, string? text, string? key, CancellationToken ct)
    {
        if (browser is not ConexyBrowserService actual) return false;
        lock (sync)
        {
            if (closed || executing || target != "browser" || resume == null || revision != expected) return false;
            executing = true;
            revision++;
        }
        try
        {
            AgentExecutionContext.Current = agent;
            return (await actual.ManualAsync(ChatId, x, y, text, key, ct)).Success;
        }
        finally { lock (sync) executing = false; }
    }

    public async Task<Frame?> Preview(Guid task, string surface, IDeviceToolBridge device,
        IConexyBrowserService browser, CancellationToken ct)
    {
        if (!await viewer.WaitAsync(0, ct)) return null;
        try
        {
            if (end.IsCancellationRequested || Status().Target != surface || DateTime.UtcNow < next) return null;
            next = DateTime.UtcNow.AddMilliseconds(350);
            using var timeout = CancellationTokenSource.CreateLinkedTokenSource(ct, end.Token);
            timeout.CancelAfter(TimeSpan.FromSeconds(8));
            if (surface == "browser")
            {
                if (browser is not ConexyBrowserService actual) return null;
                AgentExecutionContext.Current = agent;
                var shot = await actual.PreviewAsync(ChatId, timeout.Token);
                return shot.Image == null ? null : new(shot.Image, shot.Marker);
            }
            var result = await device.ExecuteAsync(owner, task, "computer_preview", "{}", timeout.Token, Project, Remote);
            if (result.IsError || !result.Output.StartsWith(DeviceToolBridge.ImagePrefix, StringComparison.Ordinal))
                return null;
            return new(ToolImageOutput.Split(result.Output).Item2, null);
        }
        finally { viewer.Release(); }
    }
}