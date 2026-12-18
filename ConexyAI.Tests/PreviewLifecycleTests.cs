using System.Net;
using System.Runtime.CompilerServices;
using ConexyAI.Configuration;
using ConexyAI.Service;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.Http;
using Microsoft.Extensions.FileProviders;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Options;

internal static class PreviewLifecycleTests
{
    [ModuleInitializer]
    internal static void Register()
    {
        TestRegistry.Add("preview: only authenticated use extends idle lifetime; a sweep expires it", AuthenticatedIdle);
        TestRegistry.Add("preview: restart recovers only owned containers, not another live backend", OwnershipRecovery);
        TestRegistry.Add("preview: cancelling start, deleting a workspace, and cleanup retry", StopAndCancellation);
    }

    private static async Task AuthenticatedIdle()
    {
        using var fixture = new Fixture();
        using var previews = fixture.Service();
        await previews.SweepAsync(default);
        TestRegistry.Assert(fixture.Docker.ListCalls == 0, "a fresh deployment leaves Docker alone until it owns a preview");
        var chat = fixture.NewChat();
        var started = await previews.StartAsync(chat, "serve", 3000);
        TestRegistry.Assert(started.Success && started.Info != null, "preview starts");
        var info = started.Info!;
        var gateway = new PreviewGatewayMiddleware(
            _ => throw new InvalidOperationException("preview should not use the ordinary app"),
            previews, fixture.Http, new TestEnvironment());

        fixture.Clock.Advance(50);
        var authorized = new DefaultHttpContext();
        authorized.Request.Host = new HostString($"{info.Id}.preview.example.test");
        authorized.Request.QueryString = new QueryString("?token=" + info.Token);
        await gateway.InvokeAsync(authorized);
        TestRegistry.Assert(authorized.Response.StatusCode == 302, "token redemption succeeds");

        fixture.Clock.Advance(50);
        TestRegistry.Assert(previews.GetForChat(chat) != null, "authorized access kept preview alive");
        var unauthenticated = new DefaultHttpContext();
        unauthenticated.Request.Host = authorized.Request.Host;
        unauthenticated.Response.Body = new MemoryStream();
        await gateway.InvokeAsync(unauthenticated);
        TestRegistry.Assert(unauthenticated.Response.StatusCode == 401, "browser without proof cannot read preview");

        fixture.Clock.Advance(11);
        TestRegistry.Assert(previews.GetForChat(chat) == null && previews.GetBySubdomain(info.Id) == null, "idle link expires without another start");
        TestRegistry.Assert(!previews.TryRenew(info), "an expired route cannot be revived");
        await previews.SweepAsync(default);
        TestRegistry.Assert(!fixture.Docker.Containers.ContainsKey(info.Container), "idle container is removed by periodic reconciliation");
    }

    private static async Task OwnershipRecovery()
    {
        using var fixture = new Fixture();
        using var first = fixture.Service();
        var chat = fixture.NewChat();
        var started = await first.StartAsync(chat, "serve", 3000);
        TestRegistry.Assert(started.Success, "first backend owns preview lease");
        var name = started.Info!.Container;
        const string other = "conexy-svc-00000000000000000000000000000000";
        fixture.Docker.Containers.Add(other, new string('1', 32));

        // This backend shares the same workspace volume while the first is still alive.
        using var second = fixture.Service();
        await second.SweepAsync(default);
        var denied = await second.StartAsync(chat, "serve", 3000);
        TestRegistry.Assert(!denied.Success && fixture.Docker.Containers.ContainsKey(name), "an overlapping backend cannot retire or start previews");

        first.Dispose(); // Backend lost its volatile route table; the fake daemon survived it.
        await second.SweepAsync(default);
        TestRegistry.Assert(!fixture.Docker.Containers.ContainsKey(name), "owned orphan is reconciled after restart");
        TestRegistry.Assert(fixture.Docker.Containers.ContainsKey(other), "a different deployment's container is untouched");
        var restarted = await second.StartAsync(chat, "serve", 3000);
        TestRegistry.Assert(restarted.Success, "a new owner can still start previews");
    }

    private static async Task StopAndCancellation()
    {
        using var fixture = new Fixture();
        using var previews = fixture.Service();
        var chat = fixture.NewChat();
        fixture.Docker.Alive = false;
        fixture.Http.Ready = false;
        var failed = await previews.StartAsync(chat, "serve", 3000);
        TestRegistry.Assert(!failed.Success && previews.GetForChat(chat) == null && fixture.Docker.Containers.Count == 0,
            "a service whose port never became ready is unregistered and removed");

        fixture.Docker.Alive = true;
        fixture.Http.Ready = true;
        using var cts = new CancellationTokenSource();
        var pause = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        fixture.Docker.OnStart = (_, ct) =>
        {
            pause.TrySetResult();
            return Task.Delay(Timeout.Infinite, ct);
        };
        var canceled = previews.StartAsync(chat, "serve", 3000, cts.Token);
        await pause.Task.WaitAsync(TimeSpan.FromSeconds(5));
        cts.Cancel();
        try { await canceled; TestRegistry.Assert(false, "startup should honor cancellation"); }
        catch (OperationCanceledException) { }
        TestRegistry.Assert(previews.GetForChat(chat) == null && fixture.Docker.Containers.Count == 0,
            "cancellation after docker starts does not leave a route or container");

        fixture.Docker.OnStart = null;
        var started = await previews.StartAsync(chat, "serve", 3000);
        TestRegistry.Assert(started.Success, "normal startup works after a cancellation");
        fixture.Docker.AllowRemoval = false;
        var stop = await previews.StopAsync(chat);
        TestRegistry.Assert(stop == PreviewStopResult.CleanupPending && previews.GetBySubdomain(started.Info!.Id) == null,
            "stop unpublishes immediately but exposes that removal is uncertain");
        fixture.Docker.AllowRemoval = true;
        await previews.SweepAsync(default);
        TestRegistry.Assert(fixture.Docker.Containers.Count == 0, "orphan removal retries later");

        var launchEntered = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var finishLaunch = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        fixture.Docker.OnStart = (_, ct) =>
        {
            launchEntered.TrySetResult();
            return finishLaunch.Task.WaitAsync(ct);
        };
        var launch = previews.StartAsync(chat, "serve", 3000);
        await launchEntered.Task.WaitAsync(TimeSpan.FromSeconds(5));
        var deletion = previews.CleanupWorkspaceAsync(chat);
        finishLaunch.SetResult();
        TestRegistry.Assert((await launch).Success, "start was already in progress when deletion began");
        await deletion;
        fixture.Docker.OnStart = null;
        TestRegistry.Assert(fixture.Workspace.GetTaskWorkspacePathIfExists(chat) == null &&
            previews.GetForChat(chat) == null && fixture.Docker.Containers.Count == 0 &&
            !(await previews.StartAsync(chat, "serve", 3000)).Success,
            "deletion waits for startup, removes the workspace and prevents a queued restart");
    }

    private sealed class Fixture : IDisposable
    {
        private readonly string _root = Path.Combine(Path.GetTempPath(), "conexy-preview-tests", Guid.NewGuid().ToString("N"));
        public ConexyWorkspaceService Workspace { get; }
        public FakeClock Clock { get; } = new();
        public FakeDocker Docker { get; } = new();
        public TestHttp Http { get; } = new();
        public Fixture() => Workspace = new ConexyWorkspaceService(
            Options.Create(new WorkspaceOptions { RootPath = _root }), NullLogger<ConexyWorkspaceService>.Instance);
        public PreviewService Service() => new(
            Options.Create(new PreviewOptions { Domain = "preview.example.test", MaxLifetimeMinutes = 1 }),
            Docker, Workspace, new SessionStub(Workspace), Http, NullLogger<PreviewService>.Instance, Clock);
        public Guid NewChat()
        {
            var id = Guid.NewGuid();
            Workspace.GetTaskWorkspacePath(id);
            return id;
        }
        public void Dispose()
        {
            Http.Dispose();
            Directory.Delete(_root, recursive: true);
        }
    }

    private sealed class FakeClock : TimeProvider
    {
        private DateTimeOffset _now = DateTimeOffset.Parse("2026-01-01T10:00:00Z");
        public override DateTimeOffset GetUtcNow() => _now;
        public void Advance(int seconds) => _now = _now.AddSeconds(seconds);
    }

    private sealed class FakeDocker : IDockerPreviewRunner
    {
        public Dictionary<string, string> Containers { get; } = new(StringComparer.Ordinal);
        public bool Alive { get; set; } = true;
        public int ListCalls { get; private set; }
        public bool AllowRemoval { get; set; } = true;
        public Func<string, CancellationToken, Task>? OnStart { get; set; }

        public async Task<(bool Ok, string Output)> StartPreviewAsync(
            string command, string workspaceHostPath, string? stateHostPath, string containerName,
            string network, string scope, CancellationToken ct)
        {
            Containers.Add(containerName, scope);
            if (OnStart is not null) await OnStart(containerName, ct);
            return (true, "");
        }

        public Task<string> TailLogsAsync(string containerName, int lines, CancellationToken ct) => Task.FromResult("fake");
        public Task<bool> IsRunningAsync(string containerName, CancellationToken ct) =>
            Task.FromResult(Alive && Containers.ContainsKey(containerName));
        public Task<IReadOnlyList<string>> ListOwnedPreviewsAsync(string scope, CancellationToken ct)
        {
            ListCalls++;
            return Task.FromResult<IReadOnlyList<string>>(Containers.Where(pair => pair.Value == scope).Select(pair => pair.Key).ToArray());
        }
        public Task<bool> RemoveOwnedPreviewAsync(string scope, string containerName, CancellationToken ct)
        {
            if (!AllowRemoval) return Task.FromResult(false);
            if (Containers.GetValueOrDefault(containerName) == scope) Containers.Remove(containerName);
            return Task.FromResult(true);
        }
    }

    private sealed class TestHttp : HttpMessageHandler, IHttpClientFactory
    {
        public bool Ready { get; set; } = true;
        public HttpClient CreateClient(string name) => new(this, disposeHandler: false);
        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken) =>
            Ready ? Task.FromResult(new HttpResponseMessage(HttpStatusCode.OK))
                  : Task.FromException<HttpResponseMessage>(new HttpRequestException("fake port not listening"));
    }

    private sealed class SessionStub(IConexyWorkspaceService workspace) : ISandboxSessionStore
    {
        public string GetOrCreateStatePath(Guid sessionId) => workspace.GetTaskWorkspacePath(sessionId);
        public int ActiveSessionCount => 0;
        public void Touch(Guid sessionId) { }
        public IReadOnlyList<SandboxSessionSnapshot> CollectIdle(TimeSpan timeout) => [];
    }

    private sealed class TestEnvironment : IWebHostEnvironment
    {
        public string ApplicationName { get; set; } = "Preview tests";
        public string EnvironmentName { get; set; } = "Testing";
        public string ContentRootPath { get; set; } = "";
        public IFileProvider ContentRootFileProvider { get; set; } = new NullFileProvider();
        public string WebRootPath { get; set; } = "";
        public IFileProvider WebRootFileProvider { get; set; } = new NullFileProvider();
    }
}
