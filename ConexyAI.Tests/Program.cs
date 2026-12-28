using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.IO;
using System.Threading;
using System.Threading.Tasks;
using ConexyAI.Configuration;
using ConexyAI.Contract;
using ConexyAI.DbContext;
using ConexyAI.Entity;
using ConexyAI.Hub;
using ConexyAI.Model;
using ConexyAI.Repository;
using ConexyAI.Service;
using ConexyAI.Service.Office;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.SignalR;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.FileProviders;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Options;
using Npgsql;

// AGENT_EVAL: добавлено 2026-10-18 — `dotnet run --project ConexyAI.Tests -- eval ...` гоняет настоящую модель.
if (args.Length > 0 && args[0] == "eval")
    return await AgentEval.RunAsync(args.Skip(1).ToArray());

if (args is ["harness"])
{
    var failed = 0;
    foreach (var test in TestRegistry.Tests.Where(t => t.Name.StartsWith("harness:") || t.Name.StartsWith("batch dedup:") ||
        t.Name.StartsWith("user constraints:") || t.Name.StartsWith("tools:") || t.Name.StartsWith("completion guard:") ||
        t.Name.StartsWith("verify gate:") || t.Name.StartsWith("agent self-correction:") ||
        t.Name.StartsWith("agent definition-of-done:") || t.Name.StartsWith("agent integrity:") ||
        t.Name.StartsWith("agent incomplete-work:") || t.Name.StartsWith("agent plan:") || t.Name.StartsWith("shell repeat:") || t.Name.StartsWith("loop guard:") || t.Name.StartsWith("auto compact:") || t.Name.StartsWith("context compressor:") || t.Name.StartsWith("budget units:")))
    {
        if (test.SkipReason?.Invoke() is not null) continue;
        try { await test.Body(); Console.WriteLine($"PASS  {test.Name}"); }
        catch (Exception ex) { failed++; Console.WriteLine($"FAIL  {test.Name}: {ex}"); }
    }
    return failed == 0 ? 0 : 1;
}

if (args is ["auth"])
{
    var failed = 0;
    foreach (var test in TestRegistry.Tests.Where(t => t.Name.StartsWith("auth ", StringComparison.Ordinal)
        || t.Name.StartsWith("auth:", StringComparison.Ordinal)
        || t.Name.StartsWith("legal:", StringComparison.Ordinal)))
    {
        try { await test.Body(); Console.WriteLine($"PASS  {test.Name}"); }
        catch (Exception ex) { failed++; Console.WriteLine($"FAIL  {test.Name}: {ex}"); }
    }
    return failed == 0 ? 0 : 1;
}

// Focused local regression for the worker -> history -> transcript path.
if (args is ["chat-history"])
{
    var failed = 0;
    foreach (var test in TestRegistry.Tests.Where(t => t.Name.StartsWith("worker commit:", StringComparison.Ordinal)))
    {
        try { await test.Body(); Console.WriteLine($"PASS  {test.Name}"); }
        catch (Exception ex) { failed++; Console.WriteLine($"FAIL  {test.Name}: {ex}"); }
    }
    return failed == 0 ? 0 : 1;
}

// Offline focused run: no model calls or real payment provider.
if (args is ["plans"])
{
    var failed = 0;
    foreach (var test in TestRegistry.Tests.Where(t =>
        t.Name.StartsWith("payments") || t.Name.StartsWith("subs ") ||
        t.Name.StartsWith("prompt:") || t.Name.StartsWith("orchestra", StringComparison.OrdinalIgnoreCase)))
    {
        if (test.SkipReason?.Invoke() is { } why) { Console.WriteLine($"SKIP  {test.Name}: {why}"); continue; }
        try { await test.Body(); Console.WriteLine($"PASS  {test.Name}"); }
        catch (Exception ex) { failed++; Console.WriteLine($"FAIL  {test.Name}: {ex.Message}"); }
    }
    return failed == 0 ? 0 : 1;
}

// PODS_FOCUSED: `dotnet run --project ConexyAI.Tests -- pods` runs only the Pods suites. The full
// default suite still runs everything below; PODS_TEST_PG is required for the PostgreSQL suites.
if (args.Length > 0 && args[0] == "pods")
{
    int podFailures = 0;
    async Task RunPodAsync(string name, Func<Task> test)
    {
        try
        {
            await test();
            Console.WriteLine("PASS  " + name);
        }
        catch (Exception ex)
        {
            podFailures++;
            Console.WriteLine("FAIL  " + name);
            Console.WriteLine("      " + ex.GetType().Name + ": " + ex.Message);
            if (Environment.GetEnvironmentVariable("CONEXY_TEST_TRACE") == "1") Console.WriteLine(ex);
        }
    }
    await RunPodAsync("Pods UTC intervals across DST and time zone changes", PodTests.Dst);
    await RunPodAsync("Pod GitHub deterministic chat commands", PodGitHubChatTests.Parse);
    if (string.IsNullOrEmpty(Environment.GetEnvironmentVariable("PODS_TEST_PG")))
    {
        Console.WriteLine("SKIP  Pods suites requiring PostgreSQL (set PODS_TEST_PG)");
    }
    else
    {
        await RunPodAsync("Pods PostgreSQL", PodTests.Run);
        await RunPodAsync("Pod GitHub one-time check and push", PodGitHubCheckTests.Run);
        await RunPodAsync("Pod GitHub chat scheduling and cards", PodGitHubChatTests.Run);
        await RunPodAsync("Pods GitHub binding, read-only log and memory isolation", PodGitHubScopeTests.Run);
        await RunPodAsync("Pods progressive reply and authorized stream", PodTests.ReplyStreaming);
        await RunPodAsync("Pods plan entitlement and unlimited worker", PodTests.Plan);
        await RunPodAsync("Pods desktop Google tools and catalog", PodTests.DesktopGoogle);
        await RunPodAsync("Pods run_agent tool", PodTests.Agents);
    }
    Console.WriteLine(podFailures == 0 ? "PODS TESTS PASSED" : $"PODS TESTS FAILED: {podFailures}");
    return podFailures == 0 ? 0 : 1;
}

// Focused lifecycle verification with fake Docker/HTTP and no external dependencies.
if (args is ["preview"])
{
    var failed = 0;
    foreach (var test in TestRegistry.Tests.Where(t => t.Name.StartsWith("preview:", StringComparison.Ordinal)))
    {
        try { await test.Body(); Console.WriteLine($"PASS  {test.Name}"); }
        catch (Exception ex) { failed++; Console.WriteLine($"FAIL  {test.Name}: {ex}"); }
    }
    return failed == 0 ? 0 : 1;
}

int failures = 0;
await RunAsync("Pods UTC intervals across DST and time zone changes", PodTests.Dst);
await RunAsync("Pod GitHub deterministic chat commands", PodGitHubChatTests.Parse);
await RunOrSkipAsync("Pods PostgreSQL", PodTests.Run, skip: string.IsNullOrEmpty(Environment.GetEnvironmentVariable("PODS_TEST_PG")), skipReason: "set PODS_TEST_PG for isolated PostgreSQL tests");
await RunOrSkipAsync("Pod GitHub one-time check and push", PodGitHubCheckTests.Run, skip: string.IsNullOrEmpty(Environment.GetEnvironmentVariable("PODS_TEST_PG")), skipReason: "set PODS_TEST_PG for isolated PostgreSQL tests");
await RunOrSkipAsync("Pod GitHub chat scheduling and cards", PodGitHubChatTests.Run, skip: string.IsNullOrEmpty(Environment.GetEnvironmentVariable("PODS_TEST_PG")), skipReason: "set PODS_TEST_PG for isolated PostgreSQL tests");
await RunOrSkipAsync("Pods GitHub binding, read-only log and memory isolation", PodGitHubScopeTests.Run, skip: string.IsNullOrEmpty(Environment.GetEnvironmentVariable("PODS_TEST_PG")), skipReason: "set PODS_TEST_PG for isolated PostgreSQL tests");
await RunOrSkipAsync("Pods progressive reply and authorized stream", PodTests.ReplyStreaming, skip: string.IsNullOrEmpty(Environment.GetEnvironmentVariable("PODS_TEST_PG")), skipReason: "set PODS_TEST_PG for isolated PostgreSQL tests");
await RunOrSkipAsync("Pods plan entitlement and unlimited worker", PodTests.Plan, skip: string.IsNullOrEmpty(Environment.GetEnvironmentVariable("PODS_TEST_PG")), skipReason: "set PODS_TEST_PG for isolated PostgreSQL tests");
await RunOrSkipAsync("Pods desktop Google tools and catalog", PodTests.DesktopGoogle, skip: string.IsNullOrEmpty(Environment.GetEnvironmentVariable("PODS_TEST_PG")), skipReason: "set PODS_TEST_PG for isolated PostgreSQL tests");
await RunOrSkipAsync("Pods run_agent tool", PodTests.Agents, skip: string.IsNullOrEmpty(Environment.GetEnvironmentVariable("PODS_TEST_PG")), skipReason: "set PODS_TEST_PG for isolated PostgreSQL tests");

await RunAsync("UpdateAsync avoids ChangeTracker conflict when entity is already tracked", TestUpdateAsyncAvoidsTrackingConflictAsync);
await RunAsync("ExecuteAsync reuses an owned session and updates in place", TestExecuteAsyncReuseOwnedSessionAsync);
await RunAsync("ExecuteAsync never reuses another user's session id", TestExecuteAsyncForeignSessionAsync);
await RunAsync("Two parallel updates of the same id do not throw a tracking conflict", TestParallelUpdateSameIdAsync);
// DB_SANDBOX_GATING: these suites exercise the real Postgres race and the real Docker sandbox.
// They were previously uncompilable (the project did not build at all), so they silently rotted;
// now they run where the dependency exists and are reported as SKIP (not PASS) where it does not.
var postgresUp = PostgresAvailable();
var dockerUp = DockerAvailable();
const string bashSandboxSkipReason = "requires the Docker sandbox (run with Docker available)";
await RunOrSkipAsync(
    "CreateOrGetAsync is idempotent under a parallel creation race (Postgres)",
    TestCreateOrGetAsyncIsIdempotentUnderParallelRaceAsync,
    skip: !postgresUp,
    skipReason: "requires Postgres on localhost:5433 (docker compose up)");
await RunAsync("QueueGuard deduplicates parallel enqueue for the same session", TestQueueGuardDeduplicatesParallelEnqueueAsync);
await RunAsync("QueueGuard releases the guard after completion (no leak)", TestQueueGuardReleasesAfterCompletionAsync);
await RunAsync("str_replace_editor: no match -> no_match", TestEditorStrReplaceNoMatchAsync);
await RunAsync("str_replace_editor: ambiguous match leaves file unchanged", TestEditorStrReplaceAmbiguousAsync);
await RunAsync("str_replace_editor: unique match + undo", TestEditorStrReplaceSuccessAndUndoAsync);
await RunAsync("str_replace_editor: path traversal is blocked", TestEditorPathTraversalBlockedAsync);
await RunAsync("str_replace_editor: large file view is truncated", TestEditorLargeFileViewAsync);
await RunAsync("str_replace_editor: create -> ambiguous -> refine -> undo chain", TestEditorCreateReplaceUndoChainAsync);
await RunOrSkipAsync("bash: truncation respects the character budget", TestBashTruncationAsync, skip: !dockerUp, skipReason: bashSandboxSkipReason);
await RunOrSkipAsync("bash: timeout kills the process", TestBashTimeoutAsync, skip: !dockerUp, skipReason: bashSandboxSkipReason);
await RunOrSkipAsync("bash: process tree is killed on timeout", TestBashKillsProcessTreeAsync, skip: !dockerUp, skipReason: bashSandboxSkipReason);
await RunAsync("bash: workspace_not_found for a missing session", TestBashWorkspaceNotFoundAsync);
await RunOrSkipAsync("bash: runs a real shell command", TestBashRunsRealCommandAsync, skip: !dockerUp, skipReason: bashSandboxSkipReason);
await RunOrSkipAsync("bash: runs dotnet --version", TestBashRunsDotnetAsync, skip: !dockerUp, skipReason: bashSandboxSkipReason);
await RunOrSkipAsync("bash: coreutils (ls/rm/cat) resolve via Git bash PATH", TestBashFindsCoreutilsAsync, skip: !dockerUp, skipReason: bashSandboxSkipReason);
await RunAsync("todo_write: validation errors", TestTodoValidationErrorsAsync);
await RunAsync("todo_write: full replacement", TestTodoFullReplacementAsync);
await RunAsync("todo_write: clear on session end", TestTodoClearAsync);
await RunAsync("web_search: JSON SEO response is parsed into results", TestJsonSeoSearchParsingAsync);
await RunAsync("llm: non-streaming message.content is extracted as text", TestNonStreamingMessageContentExtractionAsync);
await RunAsync("agent: a hung auditor cannot keep a delivered answer running", TestAgentHungAuditorDoesNotHoldTaskAsync);
await RunAsync("agent: auditor reviews only the files the agent changed", TestAgentAuditorReviewsOnlyChangedFilesAsync);
await RunAsync("worker startup: tasks orphaned by a dead process are closed", TestWorkerStartupClosesOrphanedTasksAsync);
await RunAsync("cowork: its own charter and model id, same agent pipeline", TestCoworkModeRoutingAsync);
await RunAsync("context: a new chat sees the user's other chats, never its own or incognito", TestCrossChatDigestAsync);
await RunAsync("context: the stable charter keeps the cache prefix, volatile blocks come second", TestPrefixCacheOrderAsync);
await RunAsync("context: memory is extracted after the first message of a chat", TestMemoryExtractedAfterFirstMessageAsync);
await RunAsync("office: .docx/.xlsx/.pptx written from Markdown read back intact", TestOfficeRoundTripAsync);
await RunAsync("office: document attachments reach the model as text, in every mode", TestAttachmentTextComposedAsync);
await RunAsync("office: agents create and read documents in the workspace", TestAgentDocumentToolsAsync);
await RunAsync("cowork: writes documents, never runs bash, skips the code auditor", TestCoworkToolsAndNoCodeAuditAsync);
await RunAsync("sandbox sessions: per-session state directory + idle expiry", TestSandboxSessionStateAsync);
await RunAsync("chat sync: chat list + transcript are scoped to the owner", TestChatSyncScopingAsync);
await RunAsync("chat kind: the tab mode round-trips and junk is dropped", TestChatKindPersistsAsync);
await RunAsync("chat delete: physical, owner-scoped, idempotent", TestChatDeleteAsync);
await RunAsync("chat rename: owner-scoped and survives later turns", TestChatRenameAsync);
await RunAsync("chat pin: owner-scoped and survives later turns", TestChatPinAsync);
await RunAsync("chat hide: owner-scoped, reaches the chat list and can be undone", TestChatHideAsync);
await RunAsync("ide files: create -> content -> save -> rename -> delete", TestIdeFileCrudAsync);
await RunAsync("ide files: path traversal is blocked (shared validator)", TestIdeFilePathTraversalBlockedAsync);
await RunAsync("ide files: manual save invalidates agent undo stack", TestManualSaveInvalidatesEditorUndoAsync);
await RunOrSkipAsync(
    "ide terminal: start reuses pty and streams output",
    TestTerminalReuseAndOutputAsync,
    skip: OperatingSystem.IsWindows(),
    skipReason: "requires Linux pty path, run in CI/Linux");

// TEST_SUITES: suites kept in their own files (see TestRegistry.cs).
foreach (var registered in TestRegistry.Tests.OrderBy(t => t.Name, StringComparer.Ordinal))
{
    var skipReason = registered.SkipReason?.Invoke();
    await RunOrSkipAsync(registered.Name, registered.Body, skip: skipReason is not null, skipReason: skipReason ?? string.Empty);
}

if (failures == 0)
{
    Console.WriteLine("\n=== ALL TESTS PASSED ===");
    return 0;
}

Console.WriteLine($"\n=== {failures} TEST(S) FAILED ===");
return 1;

async Task RunAsync(string name, Func<Task> test)
{
    try
    {
        await test();
        Console.WriteLine($"PASS  {name}");
    }
    catch (Exception ex)
    {
        failures++;
        Console.WriteLine($"FAIL  {name}");
        Console.WriteLine($"      {ex.GetType().Name}: {ex.Message}");
        // TEST_TRACE: full stack for environmental failures (e.g. file ACLs) without a debugger.
        if (Environment.GetEnvironmentVariable("CONEXY_TEST_TRACE") == "1")
            Console.WriteLine(ex);
    }
}

async Task RunOrSkipAsync(string name, Func<Task> test, bool skip, string skipReason)
{
    if (skip)
    {
        Console.WriteLine($"SKIP  {name}");
        Console.WriteLine($"      {skipReason}");
        return;
    }

    await RunAsync(name, test);
}

void Assert(bool condition, string message)
{
    if (!condition) throw new InvalidOperationException($"Assertion failed: {message}");
}

DbConexy CreateContext(string dbName)
{
    var options = new DbContextOptionsBuilder<DbConexy>()
        .UseTestDatabase(dbName)
        .Options;
    return new DbConexy(options);
}

(ConexyService Service, FakeQueue Queue) CreateService(DbConexy context)
{
    var repo = new ConexyRepository(context);
    var queue = new FakeQueue();
    var guard = new ConexyQueueGuard(queue, NullLogger<ConexyQueueGuard>.Instance);
    var env = new FakeWebHostEnvironment { EnvironmentName = "Development" };
    // SUBSCRIPTION_TIERS: the service gained a subscription dependency; the stub always allows.
    // CHAT_OWNERSHIP: and a chat-ownership check over the same context (workspaces in a temp root).
    var chatAccess = new ChatAccessService(
        context,
        CreateWorkspaceService(Path.Combine(Path.GetTempPath(), "conexy-tests-access", Guid.NewGuid().ToString("N"))),
        new IncognitoChatStore(),
        NullLogger<ChatAccessService>.Instance);
    return (new ConexyService(repo, guard, env, new FakeSubscriptionService(), chatAccess, new FakeUserIntegrationsService()), queue);
}

string AdminConnectionString() => "Host=localhost;Port=5433;Database=postgres;Username=postgres;Password=postgres";
string TestConnectionString(string dbName) => $"Host=localhost;Port=5433;Database={dbName};Username=postgres;Password=postgres";

DbConexy CreateNpgsqlContext(string dbName) =>
    new(new DbContextOptionsBuilder<DbConexy>().UseNpgsql(TestConnectionString(dbName)).Options);

string CreateTempWorkspaceRoot()
{
    var path = Path.Combine(Path.GetTempPath(), "conexy_editor_test_" + Guid.NewGuid().ToString("N"));
    Directory.CreateDirectory(path);
    return path;
}

// On Windows/MSYS2, a spawned bash process (and its short-lived helper) can hold the
// working-directory handle for a brief moment after exit, so retry deletion.
void DeleteDirBestEffort(string path)
{
    for (var i = 0; i < 15; i++)
    {
        try
        {
            if (Directory.Exists(path))
                Directory.Delete(path, true);
            return;
        }
        catch (IOException) { Thread.Sleep(100); }
        catch (UnauthorizedAccessException) { Thread.Sleep(100); }
    }
}

ConexyEditorService CreateEditorService(string rootPath)
{
    var workspace = new ConexyWorkspaceService(
        Options.Create(new WorkspaceOptions { RootPath = rootPath }),
        NullLogger<ConexyWorkspaceService>.Instance);
    var hub = new FakeHubContext();
    var validator = new WorkspacePathValidator(workspace);
    var state = new ConexyEditorStateService();
    return new ConexyEditorService(workspace, state, validator, hub, NullLogger<ConexyEditorService>.Instance);
}

ConexyWorkspaceService CreateWorkspaceService(string rootPath) =>
    new(
        Options.Create(new WorkspaceOptions { RootPath = rootPath }),
        NullLogger<ConexyWorkspaceService>.Instance);

IdeFileService CreateFileService(
    ConexyWorkspaceService workspace,
    ConexyEditorStateService state,
    IHubContext<ConexyHub>? hub = null)
{
    var validator = new WorkspacePathValidator(workspace);
    return new IdeFileService(
        workspace,
        validator,
        state,
        hub ?? new FakeHubContext(),
        NullLogger<IdeFileService>.Instance);
}

ConexyBashService CreateBashService(string rootPath)
{
    var workspace = new ConexyWorkspaceService(
        Options.Create(new WorkspaceOptions { RootPath = rootPath }),
        NullLogger<ConexyWorkspaceService>.Instance);
    var hub = new FakeHubContext();
    // SANDBOX: use the real Docker sandbox when it is available so these tests exercise real
    // execution; otherwise fall back to a stub (the path-jail and workspace guards under test fail
    // before the sandbox is ever reached).
    IDockerSandboxRunner sandbox = DockerAvailable()
        ? new DockerSandboxRunner(Options.Create(new SandboxOptions()), NullLogger<DockerSandboxRunner>.Instance)
        : new FakeSandboxRunner();
    return new ConexyBashService(workspace, sandbox, hub, NullLogger<ConexyBashService>.Instance, new FakeSandboxSessionStore());
}

bool DockerAvailable()
{
    try
    {
        using var process = Process.Start(new ProcessStartInfo("docker", "version")
        {
            RedirectStandardOutput = true,
            RedirectStandardError = true,
            UseShellExecute = false
        });
        if (process is null) return false;
        return process.WaitForExit(5000) && process.ExitCode == 0;
    }
    catch
    {
        return false;
    }
}

bool PostgresAvailable()
{
    try
    {
        using var connection = new NpgsqlConnection(AdminConnectionString());
        connection.Open();
        return true;
    }
    catch
    {
        return false;
    }
}

ConexyTodoService CreateTodoService(RecordingHubContext hub) =>
    new(hub, NullLogger<ConexyTodoService>.Instance);

// Reproduces the original read-then-write bug: an entity is already tracked, then a
// *different* instance with the same key is passed to update. UpdateAsync must use the
// Local instance instead of attaching a duplicate and throwing "cannot be tracked".
async Task TestUpdateAsyncAvoidsTrackingConflictAsync()
{
    var dbName = Guid.NewGuid().ToString("N");
    var id = Guid.NewGuid();
    var userId = Guid.NewGuid();

    await using (var seed = CreateContext(dbName))
    {
        seed.Conexy.Add(new ConexyEntity { Id = id, UserId = userId, Model = "ConexyV1-flash", Prompt = "initial", Status = ConexyStatus.Completed });
        await seed.SaveChangesAsync();
    }

    await using var context = CreateContext(dbName);
    var repo = new ConexyRepository(context);

    // Simulate a tracked read (this is what GetByIdAsync used to do).
    var tracked = await context.Conexy.FirstAsync(e => e.Id == id);
    Assert(tracked.Status == ConexyStatus.Completed, "seed status should be Completed");

    // Update through a detached instance sharing the same key.
    var detached = new ConexyEntity { Id = id, UserId = userId, Model = "ConexyV1-flash", Prompt = "updated", Status = ConexyStatus.Running };
    await repo.UpdateAsync(detached);

    var result = await context.Conexy.AsNoTracking().FirstAsync(e => e.Id == id);
    Assert(result.Prompt == "updated", "prompt should be updated");
    Assert(result.Status == ConexyStatus.Running, "status should be updated");
}

async Task TestExecuteAsyncReuseOwnedSessionAsync()
{
    var dbName = Guid.NewGuid().ToString("N");
    var sessionId = Guid.NewGuid();
    var userId = Guid.NewGuid();

    await using (var seed = CreateContext(dbName))
    {
        seed.Conexy.Add(new ConexyEntity { Id = sessionId, UserId = userId, Model = "ConexyV1-flash", Prompt = "first", Status = ConexyStatus.Completed });
        await seed.SaveChangesAsync();
    }

    await using var context = CreateContext(dbName);
    var (service, _) = CreateService(context);

    var response = await service.ExecuteAsync(userId, new ConexyRequest("ConexyV1-flash", "second", SessionId: sessionId.ToString()));
    Assert(response.Id == sessionId, "owned session should reuse the same task id");
    Assert(response.Prompt == "second", "response should carry the updated prompt");

    var stored = await context.Conexy.AsNoTracking().FirstAsync(e => e.Id == sessionId);
    Assert(stored.Prompt == "second", "stored prompt should be updated");
    Assert(stored.Status == ConexyStatus.Pending, "stored status should be reset to Pending");
}

async Task TestExecuteAsyncForeignSessionAsync()
{
    var dbName = Guid.NewGuid().ToString("N");
    var sessionId = Guid.NewGuid();
    var ownerId = Guid.NewGuid();
    var otherId = Guid.NewGuid();

    await using (var seed = CreateContext(dbName))
    {
        seed.Conexy.Add(new ConexyEntity { Id = sessionId, UserId = ownerId, Model = "ConexyV1-flash", Prompt = "owner prompt", Status = ConexyStatus.Completed });
        await seed.SaveChangesAsync();
    }

    await using var context = CreateContext(dbName);
    var (service, queue) = CreateService(context);

    var response = await service.ExecuteAsync(otherId, new ConexyRequest("ConexyV1-flash", "other prompt", SessionId: sessionId.ToString()));
    Assert(response.Id != sessionId, "foreign session must NOT reuse the owner's task id");
    Assert(queue.Enqueued.Count == 1, "a new job should be enqueued");
}

async Task TestParallelUpdateSameIdAsync()
{
    var dbName = Guid.NewGuid().ToString("N");
    var sessionId = Guid.NewGuid();
    var userId = Guid.NewGuid();

    await using (var seed = CreateContext(dbName))
    {
        seed.Conexy.Add(new ConexyEntity { Id = sessionId, UserId = userId, Model = "ConexyV1-flash", Prompt = "initial", Status = ConexyStatus.Completed });
        await seed.SaveChangesAsync();
    }

    await using var ctx1 = CreateContext(dbName);
    await using var ctx2 = CreateContext(dbName);
    var (s1, _) = CreateService(ctx1);
    var (s2, _) = CreateService(ctx2);

    var req1 = new ConexyRequest("ConexyV1-flash", "update-1", SessionId: sessionId.ToString());
    var req2 = new ConexyRequest("ConexyV1-flash", "update-2", SessionId: sessionId.ToString());

    try
    {
        await Task.WhenAll(s1.ExecuteAsync(userId, req1), s2.ExecuteAsync(userId, req2));
    }
    catch (InvalidOperationException ex) when (ex.Message.Contains("cannot be tracked"))
    {
        Assert(false, $"parallel updates must not throw a ChangeTracker conflict: {ex.Message}");
    }
}

// Uses a real PostgreSQL database to exercise the provider-specific unique-violation
// path (SqlState 23505) that the InMemory provider cannot reproduce.
async Task TestCreateOrGetAsyncIsIdempotentUnderParallelRaceAsync()
{
    var sessionId = Guid.NewGuid();
    var userId = Guid.NewGuid();
    var dbName = "conexy_it_" + Guid.NewGuid().ToString("N");

    try
    {
        await using (var admin = new NpgsqlConnection(AdminConnectionString()))
        {
            await admin.OpenAsync();
            await using var createCmd = admin.CreateCommand();
            createCmd.CommandText = $"CREATE DATABASE {dbName}";
            await createCmd.ExecuteNonQueryAsync();
        }

        await using (var schema = CreateNpgsqlContext(dbName))
        {
            await schema.Database.EnsureCreatedAsync();
            // CHAT_OWNERSHIP: task rows now reference users (FK, review M9), so the owner must exist.
            schema.Users.Add(new User { Id = userId });
            await schema.SaveChangesAsync();
        }

        await using var ctx1 = CreateNpgsqlContext(dbName);
        await using var ctx2 = CreateNpgsqlContext(dbName);
        var repo1 = new ConexyRepository(ctx1);
        var repo2 = new ConexyRepository(ctx2);

        var e1 = new ConexyEntity { Id = sessionId, UserId = userId, Model = "ConexyV1-flash", Prompt = "prompt", Status = ConexyStatus.Pending };
        var e2 = new ConexyEntity { Id = sessionId, UserId = userId, Model = "ConexyV1-flash", Prompt = "prompt", Status = ConexyStatus.Pending };

        var results = await Task.WhenAll(repo1.CreateOrGetAsync(e1), repo2.CreateOrGetAsync(e2));

        Assert(results[0].Id == sessionId, "first result should carry the requested session id");
        Assert(results[1].Id == sessionId, "second result should carry the requested session id");

        await using var verify = CreateNpgsqlContext(dbName);
        var count = await verify.Conexy.CountAsync(x => x.Id == sessionId);
        Assert(count == 1, $"expected exactly one row for the session, found {count}");
    }
    finally
    {
        try
        {
            await using var admin = new NpgsqlConnection(AdminConnectionString());
            await admin.OpenAsync();
            await using var dropCmd = admin.CreateCommand();
            dropCmd.CommandText = $"DROP DATABASE IF EXISTS {dbName} WITH (FORCE)";
            await dropCmd.ExecuteNonQueryAsync();
        }
        catch
        {
            // Best-effort cleanup; never mask the original test result.
        }
    }
}

async Task TestQueueGuardDeduplicatesParallelEnqueueAsync()
{
    var queue = new ConexyQueue();
    var guard = new ConexyQueueGuard(queue, NullLogger<ConexyQueueGuard>.Instance);

    var taskId = Guid.NewGuid();
    var userId = Guid.NewGuid();
    var job = new ConexyJob(taskId, taskId, userId, ConexyModelType.ConexyCoder, "prompt");

    var results = await Task.WhenAll(
        guard.EnqueueIfNotInFlightAsync(job),
        guard.EnqueueIfNotInFlightAsync(job));

    var enqueued = results.Count(r => r);
    Assert(enqueued == 1, $"expected exactly one enqueue, got {enqueued}");
}

async Task TestQueueGuardReleasesAfterCompletionAsync()
{
    var queue = new ConexyQueue();
    var guard = new ConexyQueueGuard(queue, NullLogger<ConexyQueueGuard>.Instance);

    var taskId = Guid.NewGuid();
    var userId = Guid.NewGuid();
    var job = new ConexyJob(taskId, taskId, userId, ConexyModelType.ConexyCoder, "prompt");

    var first = await guard.EnqueueIfNotInFlightAsync(job);
    Assert(first, "first enqueue should succeed");

    // Simulate the worker completing the task.
    guard.MarkCompleted(taskId);

    var second = await guard.EnqueueIfNotInFlightAsync(job);
    Assert(second, "after completion the same session should enqueue again (no guard leak)");
}

async Task TestEditorStrReplaceNoMatchAsync()
{
    var root = CreateTempWorkspaceRoot();
    var taskId = Guid.NewGuid();
    try
    {
        var editor = CreateEditorService(root);
        var path = "test.cs";
        await editor.ExecuteAsync(taskId, new StrReplaceEditorRequest { Command = "create", Path = path, FileText = "hello world\n" });

        var res = await editor.ExecuteAsync(taskId, new StrReplaceEditorRequest { Command = "str_replace", Path = path, OldStr = "nonexistent", NewStr = "x" });
        Assert(!res.Success && res.ErrorType == "no_match", $"expected no_match, got {res.ErrorType}");
    }
    finally { Directory.Delete(root, true); }
}

async Task TestEditorStrReplaceAmbiguousAsync()
{
    var root = CreateTempWorkspaceRoot();
    var taskId = Guid.NewGuid();
    try
    {
        var editor = CreateEditorService(root);
        var path = "test.cs";
        var original = "foo\nfoo\n";
        await editor.ExecuteAsync(taskId, new StrReplaceEditorRequest { Command = "create", Path = path, FileText = original });

        var res = await editor.ExecuteAsync(taskId, new StrReplaceEditorRequest { Command = "str_replace", Path = path, OldStr = "foo", NewStr = "bar" });
        Assert(!res.Success && res.ErrorType == "ambiguous_match", $"expected ambiguous_match, got {res.ErrorType}");

        var content = File.ReadAllText(Path.Combine(root, taskId.ToString("N"), path));
        Assert(content == original, "file must be unchanged after ambiguous match");
    }
    finally { Directory.Delete(root, true); }
}

async Task TestEditorStrReplaceSuccessAndUndoAsync()
{
    var root = CreateTempWorkspaceRoot();
    var taskId = Guid.NewGuid();
    try
    {
        var editor = CreateEditorService(root);
        var path = "test.cs";
        await editor.ExecuteAsync(taskId, new StrReplaceEditorRequest { Command = "create", Path = path, FileText = "aaa foo bbb\n" });

        var res = await editor.ExecuteAsync(taskId, new StrReplaceEditorRequest { Command = "str_replace", Path = path, OldStr = "foo", NewStr = "bar" });
        Assert(res.Success, "unique replacement should succeed");
        var content = File.ReadAllText(Path.Combine(root, taskId.ToString("N"), path));
        Assert(content == "aaa bar bbb\n", "file should contain the replacement");

        var undo = await editor.ExecuteAsync(taskId, new StrReplaceEditorRequest { Command = "undo", Path = path });
        Assert(undo.Success, "undo should succeed");
        var reverted = File.ReadAllText(Path.Combine(root, taskId.ToString("N"), path));
        Assert(reverted == "aaa foo bbb\n", "file should be reverted after undo");
    }
    finally { Directory.Delete(root, true); }
}

async Task TestEditorPathTraversalBlockedAsync()
{
    var root = CreateTempWorkspaceRoot();
    var taskId = Guid.NewGuid();
    try
    {
        var editor = CreateEditorService(root);
        var res = await editor.ExecuteAsync(taskId, new StrReplaceEditorRequest { Command = "view", Path = "../outside.txt" });
        Assert(!res.Success && res.ErrorType == "io_error", $"expected io_error for traversal, got {res.ErrorType}");
    }
    finally { Directory.Delete(root, true); }
}

async Task TestEditorLargeFileViewAsync()
{
    var root = CreateTempWorkspaceRoot();
    var taskId = Guid.NewGuid();
    try
    {
        var editor = CreateEditorService(root);
        var path = "big.txt";
        var big = new string('A', 600 * 1024);
        await editor.ExecuteAsync(taskId, new StrReplaceEditorRequest { Command = "create", Path = path, FileText = big });

        var res = await editor.ExecuteAsync(taskId, new StrReplaceEditorRequest { Command = "view", Path = path });
        Assert(res.Success, "view should succeed (not crash)");
        Assert(res.Output != null && res.Output.Length < big.Length, "output should be truncated for a large file");
    }
    finally { Directory.Delete(root, true); }
}

async Task TestEditorCreateReplaceUndoChainAsync()
{
    var root = CreateTempWorkspaceRoot();
    var taskId = Guid.NewGuid();
    try
    {
        var editor = CreateEditorService(root);
        var path = "app.cs";
        var initial = "line1\nfoo\nline3\nfoo\nline5\n";

        var create = await editor.ExecuteAsync(taskId, new StrReplaceEditorRequest { Command = "create", Path = path, FileText = initial });
        Assert(create.Success, "create should succeed");

        var amb = await editor.ExecuteAsync(taskId, new StrReplaceEditorRequest { Command = "str_replace", Path = path, OldStr = "foo", NewStr = "bar" });
        Assert(!amb.Success && amb.ErrorType == "ambiguous_match", $"expected ambiguous_match, got {amb.ErrorType}");

        var ok = await editor.ExecuteAsync(taskId, new StrReplaceEditorRequest { Command = "str_replace", Path = path, OldStr = "line3\nfoo", NewStr = "line3\nbar" });
        Assert(ok.Success, "refined str_replace should succeed");
        var after = File.ReadAllText(Path.Combine(root, taskId.ToString("N"), path));
        Assert(after == "line1\nfoo\nline3\nbar\nline5\n", "refined replacement should apply");

        var undo = await editor.ExecuteAsync(taskId, new StrReplaceEditorRequest { Command = "undo", Path = path });
        Assert(undo.Success, "undo should succeed");
        var reverted = File.ReadAllText(Path.Combine(root, taskId.ToString("N"), path));
        Assert(reverted == initial, "undo should revert to the created content");
    }
    finally { Directory.Delete(root, true); }
}

async Task TestBashTruncationAsync()
{
    var root = CreateTempWorkspaceRoot();
    var taskId = Guid.NewGuid();
    try
    {
        var bash = CreateBashService(root);
        Directory.CreateDirectory(Path.Combine(root, taskId.ToString("N")));

        var exact = new string('x', BashOutputCompressor.MaxChars);
        Assert(!BashOutputCompressor.Compress(exact, "echo").Truncated, "exact budget must be preserved");
        Assert(BashOutputCompressor.Compress(exact + "x", "echo").Truncated, "over budget must truncate");
        var res = await bash.ExecuteAsync(taskId, new BashToolRequest { Command = "for i in $(seq 1 3000); do echo \"line $i\"; done" });
        Assert(res.Success, "bash command should succeed");
        Assert(res.WasTruncated, "output longer than the character budget should be truncated");
        Assert(res.Output.Contains("line 1") && res.Output.Contains("line 40"), "head should contain the first lines");
        Assert(res.Output.Contains("вывод обрезан"), "output should contain a truncation marker");
        Assert(res.Output.Contains("line 3000"), "tail should contain the last line");
    }
    finally { DeleteDirBestEffort(root); }
}

async Task TestBashTimeoutAsync()
{
    var root = CreateTempWorkspaceRoot();
    var taskId = Guid.NewGuid();
    try
    {
        var bash = CreateBashService(root);
        Directory.CreateDirectory(Path.Combine(root, taskId.ToString("N")));

        var res = await bash.ExecuteAsync(taskId, new BashToolRequest { Command = "sleep 5", TimeoutSeconds = 1 });
        Assert(!res.Success && res.WasTimedOut && res.ErrorType == "timeout", $"expected timeout, got Success={res.Success} ErrorType={res.ErrorType}");
    }
    finally { DeleteDirBestEffort(root); }
}

async Task TestBashKillsProcessTreeAsync()
{
    var root = CreateTempWorkspaceRoot();
    var taskId = Guid.NewGuid();
    try
    {
        var bash = CreateBashService(root);
        Directory.CreateDirectory(Path.Combine(root, taskId.ToString("N")));

        // A backgrounded child (`sleep 10`) survives a plain parent kill; Kill(entireProcessTree:true) must reap it too.
        var res = await bash.ExecuteAsync(taskId, new BashToolRequest { Command = "sleep 10 & wait", TimeoutSeconds = 2 });
        Assert(res.WasTimedOut && res.ErrorType == "timeout", "command with a background child should time out");
    }
    finally { DeleteDirBestEffort(root); }
}

async Task TestBashWorkspaceNotFoundAsync()
{
    var root = CreateTempWorkspaceRoot();
    var taskId = Guid.NewGuid(); // workspace dir is never created
    try
    {
        var bash = CreateBashService(root);
        var res = await bash.ExecuteAsync(taskId, new BashToolRequest { Command = "echo hi" });
        Assert(!res.Success && res.ErrorType == "workspace_not_found", $"expected workspace_not_found, got {res.ErrorType}");
    }
    finally { DeleteDirBestEffort(root); }
}

async Task TestBashRunsRealCommandAsync()
{
    var root = CreateTempWorkspaceRoot();
    var taskId = Guid.NewGuid();
    try
    {
        var bash = CreateBashService(root);
        Directory.CreateDirectory(Path.Combine(root, taskId.ToString("N")));

        var res = await bash.ExecuteAsync(taskId, new BashToolRequest { Command = "echo conexy-bash-ok" });
        Assert(res.Success && res.ExitCode == 0, $"echo should succeed, exit={res.ExitCode}");
        Assert(res.Output.Contains("conexy-bash-ok"), "output should contain the echoed text");
    }
    finally { DeleteDirBestEffort(root); }
}

async Task TestBashRunsDotnetAsync()
{
    var root = CreateTempWorkspaceRoot();
    var taskId = Guid.NewGuid();
    try
    {
        var bash = CreateBashService(root);
        Directory.CreateDirectory(Path.Combine(root, taskId.ToString("N")));

        var res = await bash.ExecuteAsync(taskId, new BashToolRequest { Command = "dotnet --version" });
        Assert(res.Success && res.ExitCode == 0, $"dotnet --version should succeed, exit={res.ExitCode}");
        Assert(!string.IsNullOrWhiteSpace(res.Output), "dotnet --version should produce output");
    }
    finally { DeleteDirBestEffort(root); }
}

async Task TestBashFindsCoreutilsAsync()
{
    var root = CreateTempWorkspaceRoot();
    var taskId = Guid.NewGuid();
    try
    {
        var bash = CreateBashService(root);
        Directory.CreateDirectory(Path.Combine(root, taskId.ToString("N")));

        // The agent bash tool runs via Git for Windows' bash on dev machines. Its PATH must
        // include Git\usr\bin so coreutils (ls/rm/cat) resolve instead of falling back to a
        // different shell. This is the regression guard for the coreutils PATH fix.
        var res = await bash.ExecuteAsync(taskId, new BashToolRequest { Command = "command -v ls && command -v rm && command -v cat" });
        Assert(res.Success && res.ExitCode == 0, $"coreutils should be found, exit={res.ExitCode} output={res.Output}");
        Assert(res.Output.Contains("ls") && res.Output.Contains("rm") && res.Output.Contains("cat"), "coreutils ls/rm/cat should resolve to real paths");
    }
    finally { DeleteDirBestEffort(root); }
}

async Task TestTodoValidationErrorsAsync()
{
    var hub = new RecordingHubContext();
    var service = CreateTodoService(hub);
    var sessionId = Guid.NewGuid();

    var badStatus = await service.WriteAsync(sessionId, new TodoWriteRequest { Todos = new List<TodoItem> { new() { Id = "1", Content = "a", Status = "bogus" } } });
    Assert(!badStatus.Success && badStatus.ErrorType == "invalid_status", $"expected invalid_status, got {badStatus.ErrorType}");

    var noSkipReason = await service.WriteAsync(sessionId, new TodoWriteRequest { Todos = new List<TodoItem> { new() { Id = "1", Content = "a", Status = "skipped" } } });
    Assert(!noSkipReason.Success && noSkipReason.ErrorType == "missing_skip_reason", $"expected missing_skip_reason, got {noSkipReason.ErrorType}");

    var dup = await service.WriteAsync(sessionId, new TodoWriteRequest { Todos = new List<TodoItem> { new() { Id = "1", Content = "a", Status = "pending" }, new() { Id = "1", Content = "b", Status = "pending" } } });
    Assert(!dup.Success && dup.ErrorType == "duplicate_id", $"expected duplicate_id, got {dup.ErrorType}");

    var twoInProgress = await service.WriteAsync(sessionId, new TodoWriteRequest { Todos = new List<TodoItem> { new() { Id = "1", Content = "a", Status = "in_progress" }, new() { Id = "2", Content = "b", Status = "in_progress" } } });
    Assert(!twoInProgress.Success && twoInProgress.ErrorType == "invalid_status", $"expected invalid_status for two in_progress, got {twoInProgress.ErrorType}");
}

async Task TestTodoFullReplacementAsync()
{
    var hub = new RecordingHubContext();
    var service = CreateTodoService(hub);
    var sessionId = Guid.NewGuid();

    await service.WriteAsync(sessionId, new TodoWriteRequest { Todos = new List<TodoItem> { new() { Id = "1", Content = "a", Status = "pending" } } });
    await service.WriteAsync(sessionId, new TodoWriteRequest { Todos = new List<TodoItem> { new() { Id = "2", Content = "b", Status = "completed" } } });

    var updates = hub.Sent.Where(s => s.Method == HubEvents.TodoUpdate).ToList();
    Assert(updates.Count == 2, $"expected two TodoUpdate events, got {updates.Count}");
    var last = (TodoUpdateEvent)updates[^1].Args[0]!;
    Assert(last.Todos.Count == 1 && last.Todos[0].Id == "2", "second call should fully replace the first list");
}

async Task TestTodoClearAsync()
{
    var hub = new RecordingHubContext();
    var service = CreateTodoService(hub);
    var sessionId = Guid.NewGuid();

    await service.WriteAsync(sessionId, new TodoWriteRequest { Todos = new List<TodoItem> { new() { Id = "1", Content = "a", Status = "pending" } } });

    // Clear must be idempotent and must not throw.
    service.Clear(sessionId);
    service.Clear(sessionId);

    var res = await service.WriteAsync(sessionId, new TodoWriteRequest { Todos = new List<TodoItem> { new() { Id = "2", Content = "b", Status = "in_progress" } } });
    Assert(res.Success, "write after clear should succeed");
    var updates = hub.Sent.Where(s => s.Method == HubEvents.TodoUpdate).ToList();
    Assert(updates.Count == 2, $"expected one event before clear and one after, got {updates.Count}");
}

async Task TestIdeFileCrudAsync()
{
    var root = CreateTempWorkspaceRoot();
    var sessionId = Guid.NewGuid();
    var workspace = CreateWorkspaceService(root);
    var state = new ConexyEditorStateService();
    var hub = new RecordingHubContext();
    var files = CreateFileService(workspace, state, hub);

    try
    {
        // create
        await files.CreateAsync(sessionId, "src/app.cs", isDirectory: false);
        var created = Path.Combine(root, sessionId.ToString("N"), "src", "app.cs");
        Assert(File.Exists(created), "create should write the file on disk");

        // content (empty after create)
        var initial = await files.GetContentAsync(sessionId, "src/app.cs");
        Assert(!initial.IsBinary && initial.Content == string.Empty, "freshly created file should be empty text");

        // save
        await files.SaveAsync(sessionId, "src/app.cs", "hello world");
        var saved = await files.GetContentAsync(sessionId, "src/app.cs");
        Assert(saved.Content == "hello world", "save should persist content");

        // rename
        await files.RenameAsync(sessionId, "src/app.cs", "src/main.cs");
        Assert(!File.Exists(created), "old path should be gone after rename");
        Assert(File.Exists(Path.Combine(root, sessionId.ToString("N"), "src", "main.cs")), "new path should exist after rename");

        // delete
        await files.DeleteAsync(sessionId, "src/main.cs");
        Assert(!File.Exists(Path.Combine(root, sessionId.ToString("N"), "src", "main.cs")), "delete should remove the file");

        // every mutation should have broadcast a ToolAction with ToolName = user
        var userActions = hub.Sent.Where(s => s.Method == HubEvents.ToolAction && ((ToolActionEvent)s.Args[0]!).ToolName == "user").ToList();
        Assert(userActions.Count >= 4, $"expected at least 4 user tool actions, got {userActions.Count}");
    }
    finally { DeleteDirBestEffort(root); }
}

async Task TestIdeFilePathTraversalBlockedAsync()
{
    var root = CreateTempWorkspaceRoot();
    var sessionId = Guid.NewGuid();
    var workspace = CreateWorkspaceService(root);
    var state = new ConexyEditorStateService();
    var files = CreateFileService(workspace, state);

    try
    {
        var caught = false;
        try
        {
            await files.GetContentAsync(sessionId, "../outside.txt");
        }
        catch (UnauthorizedAccessException)
        {
            caught = true;
        }
        Assert(caught, "path traversal must be rejected by the shared validator");
    }
    finally { DeleteDirBestEffort(root); }
}

async Task TestManualSaveInvalidatesEditorUndoAsync()
{
    var root = CreateTempWorkspaceRoot();
    var taskId = Guid.NewGuid();
    var workspace = CreateWorkspaceService(root);
    var state = new ConexyEditorStateService();
    var validator = new WorkspacePathValidator(workspace);
    var editor = new ConexyEditorService(workspace, state, validator, new FakeHubContext(), NullLogger<ConexyEditorService>.Instance);
    var files = CreateFileService(workspace, state);

    try
    {
        var path = "app.cs";
        await editor.ExecuteAsync(taskId, new StrReplaceEditorRequest { Command = "create", Path = path, FileText = "foo\n" });
        var replace = await editor.ExecuteAsync(taskId, new StrReplaceEditorRequest { Command = "str_replace", Path = path, OldStr = "foo", NewStr = "bar" });
        Assert(replace.Success, "str_replace should succeed and push an undo snapshot");

        // A manual save through the REST service must invalidate the agent's undo stack.
        await files.SaveAsync(taskId, path, "manual edit");

        var undo = await editor.ExecuteAsync(taskId, new StrReplaceEditorRequest { Command = "undo", Path = path });
        Assert(!undo.Success && undo.ErrorType == "io_error", "undo must be invalidated after a manual save");
    }
    finally { DeleteDirBestEffort(root); }
}

async Task TestTerminalReuseAndOutputAsync()
{
    var root = CreateTempWorkspaceRoot();
    var sessionId = Guid.NewGuid();
    var workspace = CreateWorkspaceService(root);
    var hub = new RecordingHubContext();
    // RUN_CRASH: the backend shell is development-only now; this suite exercises it explicitly.
    var terminal = new IdeTerminalService(
        workspace,
        hub,
        Options.Create(new SandboxOptions { AllowBackendShell = true }),
        NullLogger<IdeTerminalService>.Instance);

    try
    {
        await terminal.StartAsync(sessionId);
        Assert(terminal.ActiveSessionCount == 1, "one pty session should exist after start");

        await terminal.StartAsync(sessionId);
        Assert(terminal.ActiveSessionCount == 1, "a repeated start must reuse the existing pty, not spawn a second one");

        var marker = "CONEXY_PTY_OK_" + Guid.NewGuid().ToString("N");
        await terminal.SendInputAsync(sessionId, TerminalIds.Main, "echo " + marker + Environment.NewLine);

        var received = await WaitForTerminalOutputAsync(hub, marker, TimeSpan.FromSeconds(15));
        Assert(received, "terminal output should contain the echoed marker");

        await terminal.StopAsync(sessionId);
        Assert(terminal.ActiveSessionCount == 0, "stop should release the pty session");
    }
    finally
    {
        terminal.StopAll();
        DeleteDirBestEffort(root);
    }
}

async Task<bool> WaitForTerminalOutputAsync(RecordingHubContext hub, string marker, TimeSpan timeout)
{
    var deadline = DateTime.UtcNow + timeout;
    while (DateTime.UtcNow < deadline)
    {
        var output = string.Concat(
            hub.Sent
                .Where(s => s.Method == HubEvents.TerminalOutput)
                .Select(s => ((TerminalOutputEvent)s.Args[0]!).Data));
        if (output.Contains(marker, StringComparison.Ordinal))
            return true;
        await Task.Delay(100);
    }
    return false;
}

async Task TestJsonSeoSearchParsingAsync()
{
    var json = """
        {
            "pages": 1,
            "exhausted": false,
            "found": 116000000,
            "found_human": "нашлось 116 млн результатов",
            "lr": 213,
            "query": "купить ноутбук",
            "results": [
                {
                    "url": "https://www.example.ru/category/noutbuki/",
                    "domain": "www.example.ru",
                    "title": "Ноутбуки: купить ноутбук по низкой цене",
                    "passage": "Покупайте ноутбуки по выгодным ценам...",
                    "breadcrumbs": "example.ru›Электроника›Ноутбуки"
                }
            ]
        }
        """;

    var handler = new FakeHttpMessageHandler
    {
        Responder = _ => new HttpResponseMessage(System.Net.HttpStatusCode.OK)
        {
            Content = new StringContent(json, System.Text.Encoding.UTF8, "application/json")
        }
    };

    var service = new JsonSeoSearchService(
        new HttpClient(handler),
        Options.Create(new WebSearchOptions { JsonSeoApiKey = "test-key" }),
        NullLogger<JsonSeoSearchService>.Instance);

    var result = await service.SearchAsync("купить ноутбук");

    Assert(result.Success, "a 200 with results must succeed");
    Assert(result.Output.Contains("Ноутбуки: купить ноутбук по низкой цене", StringComparison.Ordinal), "output must include the result title");
    Assert(result.Output.Contains("https://www.example.ru/category/noutbuki/", StringComparison.Ordinal), "output must include the result URL");
    Assert(result.Output.Contains("Покупайте ноутбуки по выгодным ценам", StringComparison.Ordinal), "output must include the passage");

    Assert(handler.LastRequest is not null, "a request must have been sent");
    Assert(handler.LastRequest!.Headers.Authorization?.Scheme == "Bearer", "Authorization must use Bearer scheme");
    Assert(handler.LastRequest.Headers.Authorization!.Parameter == "test-key", "Authorization must carry the key");
    Assert(handler.LastRequest.RequestUri!.Query.Contains("text=" + Uri.EscapeDataString("купить ноутбук"), StringComparison.Ordinal), "the query must be URL-encoded into the text parameter");
}

Task TestNonStreamingMessageContentExtractionAsync()
{
    // The non-streaming chat.completion response carries the answer in choices[0].message.content.
    // Regression: content is deserialized into the object-typed Content as a JsonElement, and a
    // bare `Content as string` cast silently returned null (empty chat answer in the search path).
    var json = """{"choices":[{"message":{"role":"assistant","content":"iPhone Duo не существует"},"finish_reason":"stop"}]}""";
    var result = System.Text.Json.JsonSerializer.Deserialize<LlmChatResponse>(json);

    Assert(result is not null, "response should deserialize");
    Assert(result!.Choices.Count == 1, "one choice expected");
    Assert(result.Choices[0].Message.Text == "iPhone Duo не существует", "Text must extract the non-streaming message.content");
    return Task.CompletedTask;
}

// SANDBOX_SESSIONS: добавлено 2026-09-23
Task TestSandboxSessionStateAsync()
{
    var root = Path.Combine(Path.GetTempPath(), "conexy-sandbox-state-test-" + Guid.NewGuid().ToString("N"));
    var options = Options.Create(new SandboxOptions { StateRootPath = root });
    var store = new SandboxSessionStore(options, NullLogger<SandboxSessionStore>.Instance);
    var sessionId = Guid.NewGuid();

    try
    {
        var path = store.GetOrCreateStatePath(sessionId);

        Assert(Directory.Exists(path), "the session state directory must be created on first use");
        Assert(path.StartsWith(root, StringComparison.Ordinal), "state must live under the configured root");
        foreach (var sub in new[] { "home", ".npm", ".npm-global", ".cache", ".local" })
        {
            Assert(Directory.Exists(Path.Combine(path, sub)), $"state sub-directory '{sub}' must exist");
        }

        // Same session -> same directory, so a package installed by one command is still there for
        // the next one. A different session must never share it.
        Assert(store.GetOrCreateStatePath(sessionId) == path, "a session must keep one state directory");
        Assert(store.GetOrCreateStatePath(Guid.NewGuid()) != path, "sessions must not share state directories");
        Assert(store.ActiveSessionCount == 2, "both sessions should be tracked");

        // An idle budget of zero expires everything that is not currently being touched; a large one
        // expires nothing. This is the registry side of the 10-minute idle cleanup.
        Assert(store.CollectIdle(TimeSpan.FromHours(1)).Count == 0, "nothing may expire while it is fresh");
        var expired = store.CollectIdle(TimeSpan.Zero);
        Assert(expired.Count == 2, "an exhausted idle budget must expire every session");
        Assert(store.ActiveSessionCount == 0, "expired sessions must leave the registry");
        return Task.CompletedTask;
    }
    finally
    {
        if (Directory.Exists(root)) Directory.Delete(root, recursive: true);
    }
}

// AUDITOR_BUDGET: добавлено 2026-09-23 — агент, которому для сборки оставлены только те зависимости,
// что лежат на пути «написал файл → сдал ответ → аудит». Остальные не достижимы в этом сценарии.
(ConexyAgentRunner Runner, ConexyJob Job, ConversationContext Context) CreateAgentRunner(
    string workspaceRoot,
    ScriptedAgentLlm llm,
    IHubContext<ConexyHub> hub,
    int auditTimeoutSeconds,
    ConexyModelType modelType = ConexyModelType.ConexyCoder,
    IConexyEditorService? editor = null)
{
    var runner = new ConexyAgentRunner(
        CreateWorkspaceService(workspaceRoot),
        new UnavailableVisionService(),
        llm,
        githubService: null!,
        editorService: editor!,
        bashService: null!,
        todoService: null!,
        webSearchService: null!,
        hub,
        dangerousCommandClassifier: null!,
        commandApproval: null!,
        pendingActionService: null!,
        new FakeSubscriptionService(),
        new StaticConversationService(),
        NullLogger<ConexyAgentRunner>.Instance,
        documentService: null!,
        Options.Create(new AgentOptions { MaxIterations = 5, AuditTimeoutSeconds = auditTimeoutSeconds }),
        webPageFetcher: null!,
        chatSearch: null!,
        // ORCHESTRA_STATE: свежий реестр на каждый тест — состояние команды одного теста не должно
        // протекать в другой (раньше оно жило в статических словарях процесса).
        teamRegistry: new TeamExecutionRegistry());

    var job = new ConexyJob(Guid.NewGuid(), Guid.NewGuid(), Guid.NewGuid(), modelType, "Создай app.js");
    var context = new ConversationContext(job.TaskId, job.ChatId, job.UserId, runner.GetSystemPrompt(job.ModelType), job.Prompt);
    return (runner, job, context);
}

bool HasLog(RecordingHubContext hub, string fragment) =>
    hub.Sent.Any(m => m.Method == HubEvents.OnLog && m.Args.Length > 0 && (m.Args[0] as string ?? "").Contains(fragment));

// AUDITOR_BUDGET: инцидент ec69edc4 — финальный текст уже в чате, а задача остаётся running, пока
// аудитор ждёт модель. Здесь upstream аудитора не отвечает вовсе: прогон обязан закончиться за
// бюджет аудита и вернуть уже доставленный ответ, а не висеть (до фикса — до таймаута guard) и не
// падать в Failed.
async Task TestAgentHungAuditorDoesNotHoldTaskAsync()
{
    var root = CreateTempWorkspaceRoot();
    try
    {
        var llm = new ScriptedAgentLlm { HangAudit = true };
        var hub = new RecordingHubContext();
        var (runner, job, context) = CreateAgentRunner(root, llm, hub, auditTimeoutSeconds: 1);

        using var guard = new CancellationTokenSource(TimeSpan.FromSeconds(30));
        var stopwatch = Stopwatch.StartNew();
        var result = await runner.RunLoopAsync(job, context, guard.Token);
        stopwatch.Stop();

        Assert(stopwatch.Elapsed < TimeSpan.FromSeconds(10), $"the run must end within the audit budget, took {stopwatch.Elapsed}");
        Assert(llm.AuditCalls == 1, $"the auditor must be asked exactly once, was {llm.AuditCalls}");
        Assert(result.Contains("app.js готов."), "the answer already delivered to the chat must be the task result");
        Assert(HasLog(hub, "[Auditor] Skipped"), "a skipped review must be visible in the agent log");
    }
    finally
    {
        DeleteDirBestEffort(root);
    }
}

// AUDITOR_BUDGET: раньше аудитор брал первые 60 файлов РЕКУРСИВНОГО списка всего воркспейса — после
// `npm install` это node_modules. Промпт раздувался мусором, и вызов модели становился медленным.
async Task TestAgentAuditorReviewsOnlyChangedFilesAsync()
{
    var root = CreateTempWorkspaceRoot();
    try
    {
        var llm = new ScriptedAgentLlm();
        var hub = new RecordingHubContext();
        var (runner, job, context) = CreateAgentRunner(root, llm, hub, auditTimeoutSeconds: 30);

        // A dependency tree the agent did not write (what `npm install` leaves behind).
        var workspace = CreateWorkspaceService(root);
        var junk = Path.Combine(workspace.GetTaskWorkspacePath(job.ChatId), "node_modules", "left-pad", "index.js");
        Directory.CreateDirectory(Path.GetDirectoryName(junk)!);
        await File.WriteAllTextAsync(junk, "module.exports = 'JUNK_FROM_NODE_MODULES';");

        using var guard = new CancellationTokenSource(TimeSpan.FromSeconds(30));
        await runner.RunLoopAsync(job, context, guard.Token);

        Assert(llm.AuditCalls == 1, $"the auditor must be asked exactly once, was {llm.AuditCalls}");
        Assert(llm.AuditPrompt.Contains("### app.js") && llm.AuditPrompt.Contains("console.log('app');"),
            "the file the agent wrote must be reviewed");
        Assert(!llm.AuditPrompt.Contains("JUNK_FROM_NODE_MODULES"), "files the agent did not touch must not reach the reviewer");
        Assert(HasLog(hub, "[Auditor] APPROVED"), "an approved review keeps its log line");
    }
    finally
    {
        DeleteDirBestEffort(root);
    }
}

// CROSS_CHAT_CONTEXT: добавлено 2026-09-23 — сквозной прогон показал, что новый чат не знал о
// прошлых ничего: из других чатов приходили только факты памяти, и те — лишь после 7-го сообщения.
(ConversationService Service, RecordingMemoryService Memory, ChatHistoryRepository History) CreateConversationService(DbConexy context)
{
    var history = new ChatHistoryRepository(context);
    var memory = new RecordingMemoryService();
    var service = new ConversationService(
        history,
        new IncognitoChatStore(),
        memory,
        Options.Create(new MemoryOptions()),
        Options.Create(new ConversationOptions()),
        NullLogger<ConversationService>.Instance);
    return (service, memory, history);
}

// CHAT_SYNC: добавлено 2026-09-23 — список чатов и транскрипт возвращаются КЛИЕНТУ, поэтому
// фильтрация по владельцу здесь — это граница безопасности, а не удобство. Тест проверяет и
// синхронизацию, и то, что чужой chatId ничего не отдаёт.
async Task TestChatSyncScopingAsync()
{
    await using var context = CreateContext("chatsync_" + Guid.NewGuid().ToString("N"));
    var (service, _, history) = CreateConversationService(context);

    var owner = Guid.NewGuid();
    var stranger = Guid.NewGuid();
    var ownerChat = Guid.NewGuid();
    var sharedChat = Guid.NewGuid();

    await history.AppendAsync(owner, ownerChat, "user", "первый вопрос");
    await history.AppendAsync(owner, ownerChat, "assistant", "первый ответ");
    await history.AppendAsync(owner, sharedChat, "user", "моя реплика");
    await history.AppendAsync(stranger, sharedChat, "user", "чужая реплика");

    // The sidebar list is rebuilt from this call on a second device.
    var chats = await service.GetChatsAsync(owner, 50);
    Assert(chats.Any(c => c.ChatId == ownerChat), "the owner must see their own chat");

    var summary = chats.Single(c => c.ChatId == ownerChat);
    Assert(summary.MessageCount == 2, $"the summary must count only this user's rows (got {summary.MessageCount})");
    Assert(summary.FirstUserMessage == "первый вопрос", "the title must come from the first user message");
    Assert(summary.LastAssistantMessage == "первый ответ", "the preview must come from the last assistant message");

    // IDOR guard: even with a chat id that another user also has rows in, only the owner's rows count.
    var shared = chats.Single(c => c.ChatId == sharedChat);
    Assert(shared.MessageCount == 1, "another user's messages must never be counted");

    // The transcript endpoint reads history directly, so it needs the same guarantee.
    var ownerTranscript = await service.GetHistoryAsync(owner, ownerChat, incognito: false, depth: null);
    Assert(ownerTranscript.Count == 2, "the owner must get their full transcript");

    var stolen = await service.GetHistoryAsync(stranger, ownerChat, incognito: false, depth: null);
    Assert(stolen.Count == 0, "a foreign chat id must return an empty transcript");

    var strangerChats = await service.GetChatsAsync(stranger, 50);
    Assert(!strangerChats.Any(c => c.ChatId == ownerChat), "the chat list must not leak other users' chats");
}

// CHAT_KIND_SYNC: добавлено 2026-09-23 — режим вкладки должен переживать запись и возвращаться в
// списке чатов, иначе синхронизированный чат учеников уедет в общий чат. Заодно проверяем, что
// мусор от клиента не попадает в базу.
async Task TestChatKindPersistsAsync()
{
    await using var context = CreateContext("chatkind_" + Guid.NewGuid().ToString("N"));
    var (service, _, _) = CreateConversationService(context);
    var userId = Guid.NewGuid();

    var studentsChat = Guid.NewGuid();
    await service.PersistTurnAsync(
        new ConversationContext(Guid.NewGuid(), studentsChat, userId, "SYSTEM", "объясни теорему", ChatKind: "students"),
        "Вот объяснение.",
        TurnOutcome.Completed);

    var students = (await service.GetChatsAsync(userId, 50)).Single(c => c.ChatId == studentsChat);
    Assert(students.Kind == "students", $"the chat kind must round-trip through the history (got '{students.Kind}')");
    Assert(students.FirstUserMessage == "объясни теорему", "the title still comes from the first user message");

    // Неизвестное значение (старый клиент, опечатка, подделка) должно превратиться в null,
    // а не осесть в базе и не сломать раскладку по вкладкам.
    var oddChat = Guid.NewGuid();
    await service.PersistTurnAsync(
        new ConversationContext(Guid.NewGuid(), oddChat, userId, "SYSTEM", "привет", ChatKind: "definitely-not-a-tab"),
        "Ответ.",
        TurnOutcome.Completed);

    var odd = (await service.GetChatsAsync(userId, 50)).Single(c => c.ChatId == oddChat);
    Assert(odd.Kind is null, $"an unknown kind must be dropped, not stored (got '{odd.Kind}')");
}

// CHAT_DELETE: добавлено 2026-09-23 — удаление обязано быть физическим и только для владельца.
// До этого чат исчезал лишь в браузере, а строки оставались в базе и возвращались следующим синком.
async Task TestChatDeleteAsync()
{
    await using var context = CreateContext("chatdelete_" + Guid.NewGuid().ToString("N"));
    var (service, _, _) = CreateConversationService(context);
    var owner = Guid.NewGuid();
    var stranger = Guid.NewGuid();
    var chatId = Guid.NewGuid();

    await service.PersistTurnAsync(
        new ConversationContext(Guid.NewGuid(), chatId, owner, "SYSTEM", "привет"),
        "ответ",
        TurnOutcome.Completed);
    Assert((await service.GetChatsAsync(owner, 50)).Any(c => c.ChatId == chatId), "the chat should exist before the test");

    // A chat id belonging to somebody else must delete nothing: the workspace directory is keyed by
    // chat id alone, so the caller gates its cleanup on this count being non-zero.
    Assert(await service.DeleteChatAsync(stranger, chatId) == 0, "a foreign chat id must delete nothing");
    Assert((await service.GetChatsAsync(owner, 50)).Any(c => c.ChatId == chatId), "the owner's chat must survive a foreign delete");

    // The owner deletes it for real: the user turn and the assistant turn both go away.
    var deleted = await service.DeleteChatAsync(owner, chatId);
    Assert(deleted == 2, $"both stored rows must be removed (got {deleted})");
    Assert(!(await service.GetChatsAsync(owner, 50)).Any(c => c.ChatId == chatId), "the chat must leave the list");
    Assert((await service.GetHistoryAsync(owner, chatId, incognito: false, depth: null)).Count == 0,
        "the transcript must be physically empty after deletion");

    // Deleting twice is not an error, but it must not report a deletion either.
    Assert(await service.DeleteChatAsync(owner, chatId) == 0, "a second delete must report nothing removed");
}

// CHAT_RENAME: добавлено 2026-09-23 — имя чата живёт на сервере и доступно только владельцу.
async Task TestChatRenameAsync()
{
    await using var context = CreateContext("chatrename_" + Guid.NewGuid().ToString("N"));
    var (service, _, _) = CreateConversationService(context);
    var owner = Guid.NewGuid();
    var stranger = Guid.NewGuid();
    var chatId = Guid.NewGuid();

    await service.PersistTurnAsync(
        new ConversationContext(Guid.NewGuid(), chatId, owner, "SYSTEM", "первый вопрос"),
        "ответ",
        TurnOutcome.Completed);

    // Until a name is chosen the list falls back to the first user message (that projection lives in
    // the controller), so the stored title is still empty here.
    var before = (await service.GetChatsAsync(owner, 50)).Single(c => c.ChatId == chatId);
    Assert(before.Title is null, "no user-chosen name is stored yet");
    Assert(before.FirstUserMessage == "первый вопрос", "the fallback name comes from the first user message");

    // A foreign user must not be able to rename somebody else's chat.
    Assert(await service.RenameChatAsync(stranger, chatId, "чужое имя") == 0, "a foreign rename must change nothing");
    Assert((await service.GetChatsAsync(owner, 50)).Single(c => c.ChatId == chatId).Title is null,
        "the owner's chat must keep its name after a foreign rename attempt");

    Assert(await service.RenameChatAsync(owner, chatId, "Мои расчёты") == 2, "both stored rows must carry the new name");
    var renamed = (await service.GetChatsAsync(owner, 50)).Single(c => c.ChatId == chatId);
    Assert(renamed.Title == "Мои расчёты", $"the chosen name must win (got '{renamed.Title}')");

    // Later turns are written without a title, so they must not wipe the chosen one.
    await service.PersistTurnAsync(
        new ConversationContext(Guid.NewGuid(), chatId, owner, "SYSTEM", "второй вопрос"),
        "второй ответ",
        TurnOutcome.Completed);
    Assert((await service.GetChatsAsync(owner, 50)).Single(c => c.ChatId == chatId).Title == "Мои расчёты",
        "a new turn must not overwrite the chosen name");
}

// CHAT_HIDE: скрыть чат может только владелец; скрытый чат остаётся в ответе списка (для «Скрытых чатов»).
async Task TestChatHideAsync()
{
    await using var context = CreateContext("chathide_" + Guid.NewGuid().ToString("N"));
    var (service, _, _) = CreateConversationService(context);
    var owner = Guid.NewGuid();
    var stranger = Guid.NewGuid();
    var chatId = Guid.NewGuid();

    await service.PersistTurnAsync(
        new ConversationContext(Guid.NewGuid(), chatId, owner, "SYSTEM", "вопрос"),
        "ответ",
        TurnOutcome.Completed);

    Assert(!(await service.GetChatsAsync(owner, 50)).Single(c => c.ChatId == chatId).IsHidden,
        "a fresh chat must not be hidden");
    Assert(!await service.SetHiddenAsync(stranger, chatId, true), "a foreign hide must be refused");
    Assert(!(await service.GetChatsAsync(owner, 50)).Single(c => c.ChatId == chatId).IsHidden,
        "the owner's chat must stay visible after a foreign attempt");

    Assert(await service.SetHiddenAsync(owner, chatId, true), "the owner can hide the chat");
    Assert((await service.GetChatsAsync(owner, 50)).Single(c => c.ChatId == chatId).IsHidden,
        "the hidden flag must reach the chat list");

    Assert(await service.SetHiddenAsync(owner, chatId, false), "the owner can unhide the chat");
    Assert(!(await service.GetChatsAsync(owner, 50)).Single(c => c.ChatId == chatId).IsHidden,
        "an unhide must reach the chat list");
}

// CHAT_PIN: добавлено 2026-09-23 — закрепление чата живёт на сервере и доступно только владельцу.
// Для каждого чата берётся максимум по строкам, поэтому закрепление не слетает от новых сообщений,
// а снимается только явным unpin, который чистит все строки.
async Task TestChatPinAsync()
{
    await using var context = CreateContext("chatpin_" + Guid.NewGuid().ToString("N"));
    var (service, _, _) = CreateConversationService(context);
    var owner = Guid.NewGuid();
    var stranger = Guid.NewGuid();
    var chatId = Guid.NewGuid();

    await service.PersistTurnAsync(
        new ConversationContext(Guid.NewGuid(), chatId, owner, "SYSTEM", "первый вопрос"),
        "ответ",
        TurnOutcome.Completed);

    Assert(!(await service.GetChatsAsync(owner, 50)).Single(c => c.ChatId == chatId).IsPinned,
        "a fresh chat must not be pinned");

    // A foreign user must not be able to pin somebody else's chat.
    Assert(await service.SetPinnedAsync(stranger, chatId, true) == 0, "a foreign pin must change nothing");
    Assert(!(await service.GetChatsAsync(owner, 50)).Single(c => c.ChatId == chatId).IsPinned,
        "the owner's chat must stay unpinned after a foreign attempt");

    Assert(await service.SetPinnedAsync(owner, chatId, true) == 2, "both stored rows must carry the pin");
    Assert((await service.GetChatsAsync(owner, 50)).Single(c => c.ChatId == chatId).IsPinned,
        "the pinned flag must reach the chat list");

    // Later turns are written unpinned, so they must not clear the pin.
    await service.PersistTurnAsync(
        new ConversationContext(Guid.NewGuid(), chatId, owner, "SYSTEM", "второй вопрос"),
        "второй ответ",
        TurnOutcome.Completed);
    Assert((await service.GetChatsAsync(owner, 50)).Single(c => c.ChatId == chatId).IsPinned,
        "a new turn must not unpin the chat");

    // An explicit unpin clears every row, so the flag stays off.
    Assert(await service.SetPinnedAsync(owner, chatId, false) == 4, "unpinning must cover all rows");
    Assert(!(await service.GetChatsAsync(owner, 50)).Single(c => c.ChatId == chatId).IsPinned,
        "an unpin must reach the chat list");
}

async Task TestCrossChatDigestAsync()
{
    await using var context = CreateContext("crosschat_" + Guid.NewGuid().ToString("N"));
    var (service, _, history) = CreateConversationService(context);
    var userId = Guid.NewGuid();
    var otherUser = Guid.NewGuid();
    var planChat = Guid.NewGuid();
    var current = Guid.NewGuid();

    await history.AppendAsync(userId, planChat, "user", "Обсудим план запуска кофейни на Лесной");
    await history.AppendAsync(userId, planChat, "assistant", "План: аренда, оборудование, найм бариста.");
    await history.AppendAsync(userId, current, "user", "ТЕКУЩИЙ чат, первое сообщение");
    await history.AppendAsync(otherUser, Guid.NewGuid(), "user", "ЧУЖОЙ чат другого пользователя");

    var request = await service.BuildRequestAsync(
        new ConversationContext(Guid.NewGuid(), current, userId, "SYSTEM", "О чём мы говорили в прошлом чате?"));
    // PREFIX_CACHE: изменяемые блоки (память, другие чаты) — отдельным system-сообщением сразу перед
    // новым вопросом; стабильный устав остаётся первым system-сообщением.
    Assert(request[0].Role == "system" && (request[0].Text ?? "") == "SYSTEM",
        "the first system message must stay the stable charter");
    var volatileMessage = request[^2];
    var volatileSystem = volatileMessage.Text ?? "";
    Assert(volatileMessage.Role == "system" && volatileSystem.Contains("кофейни на Лесной") && volatileSystem.Contains("найм бариста"),
        "the other chat's start and last answer must reach the model as a separate system block");
    Assert(!volatileSystem.Contains("ТЕКУЩИЙ чат"), "the current chat is history, not an \"other chat\"");
    Assert(!volatileSystem.Contains("ЧУЖОЙ"), "another user's chats must never leak in");

    var incognito = await service.BuildRequestAsync(
        new ConversationContext(Guid.NewGuid(), Guid.NewGuid(), userId, "SYSTEM", "вопрос", Incognito: true));
    var incognitoVolatile = incognito.Count > 2 ? incognito[^2].Text ?? "" : "";
    Assert(!incognitoVolatile.Contains("кофейни"), "an incognito chat must not read other chats");
}

// PREFIX_CACHE: добавлено 2026-10-06, изменено 2026-10-18 — кэш префикса DeepSeek совпадает, пока
// совпадает префикс запроса. Изменяемые блоки (в т.ч. время) идут ПОСЛЕ истории, перед новым
// сообщением: тогда устав и вся прошлая история читаются из кэша на каждом новом сообщении.
async Task TestPrefixCacheOrderAsync()
{
    await using var context = CreateContext("prefixcache_" + Guid.NewGuid().ToString("N"));
    var (service, _, history) = CreateConversationService(context);
    var userId = Guid.NewGuid();

    // Память пользователя (изменяемый блок) должна доехать до модели.
    var memory = ((object)service);
    await history.AppendAsync(userId, Guid.NewGuid(), "user", "прошлый чат о маркетинге");

    var request = await service.BuildRequestAsync(
        new ConversationContext(Guid.NewGuid(), Guid.NewGuid(), userId, "СТАБИЛЬНЫЙ УСТАВ", "привет"));

    Assert(request.Count >= 3 && request[0].Role == "system" && request[^2].Role == "system" && request[^1].Role == "user",
        "the request must be: stable charter, history, volatile context, then the new user message");
    Assert((request[0].Text ?? "") == "СТАБИЛЬНЫЙ УСТАВ",
        "the first system message must be exactly the stable charter, so its prefix stays cacheable");
    Assert(!(request[0].Text ?? "").Contains("маркетинге"),
        "volatile context must never sit inside the stable charter");
    Assert((request[^2].Text ?? "").Contains("маркетинге"),
        "volatile context (recent chats) must be carried by the system message before the new question");
    Assert((request[^2].Text ?? "").Contains("Текущая дата"),
        "the current date is a volatile block, never part of the stable charter");

    // История текущего чата — часть стабильного префикса: следующий запрос начинается теми же
    // сообщениями (устав + прошлые ходы), даже если время и память изменились.
    var chat = Guid.NewGuid();
    await history.AppendAsync(userId, chat, "user", "первый вопрос");
    await history.AppendAsync(userId, chat, "assistant", "первый ответ");
    var first = await service.BuildRequestAsync(new ConversationContext(Guid.NewGuid(), chat, userId, "УСТАВ", "второй вопрос"));
    await history.AppendAsync(userId, chat, "user", "второй вопрос");
    await history.AppendAsync(userId, chat, "assistant", "второй ответ");
    var second = await service.BuildRequestAsync(new ConversationContext(Guid.NewGuid(), chat, userId, "УСТАВ", "третий вопрос"));
    var sharedPrefix = first.Count - 2; // всё до волатильного блока
    Assert(sharedPrefix >= 3 && Enumerable.Range(0, sharedPrefix).All(i =>
            first[i].Role == second[i].Role && (first[i].Text ?? "") == (second[i].Text ?? "")),
        "charter and earlier history must be an identical prefix across requests, so they hit the cache");
}

async Task TestMemoryExtractedAfterFirstMessageAsync()
{
    await using var context = CreateContext("memfirst_" + Guid.NewGuid().ToString("N"));
    var (service, memory, _) = CreateConversationService(context);
    var turn = new ConversationContext(Guid.NewGuid(), Guid.NewGuid(), Guid.NewGuid(), "SYSTEM", "Меня зовут Артём");

    await service.PersistTurnAsync(turn, "Приятно познакомиться", TurnOutcome.Completed);
    Assert(memory.Extractions == 1, $"the first message must be extracted, got {memory.Extractions}");

    await service.PersistTurnAsync(turn with { UserMessage = "второе" }, "ок", TurnOutcome.Completed);
    Assert(memory.Extractions == 1, "the second message is between batches");
    await service.PersistTurnAsync(turn with { UserMessage = "третье" }, "ок", TurnOutcome.Completed);
    Assert(memory.Extractions == 2, $"every BatchingThreshold-th message is extracted, got {memory.Extractions}");
}

// OFFICE_FORMATS: добавлено 2026-09-23
const string OfficeSampleMarkdown = """
# Отчёт по кофейням

Краткая **сводка** по рынку.

## Цены
| Кофейня | Капучино | Код |
|---|---|---|
| Бодрость | 250 | 007 |
| Утро | 1 290,50 | 2026-09-23 |

- Рынок растёт на 12%
1. Первый шаг
""";

Task TestOfficeRoundTripAsync()
{
    var docx = DocumentParser.Parse(OfficeDocumentWriter.Create(OfficeFormat.Docx, OfficeSampleMarkdown), "r.docx");
    Assert(docx.Contains("Отчёт по кофейням") && docx.Contains("| Бодрость | 250 | 007 |") && docx.Contains("Рынок растёт"),
        $"docx must keep headings, tables and lists, got: {docx}");
    // OFFICE_TEST_PORTABILITY: добавлено 2026-09-23 — парсер склеивает абзацы через Environment.NewLine,
    // поэтому на Windows это \r\n, а не \n. Раньше ассерт на \n проходил только на Linux/CI и падал
    // на Windows по причине, не связанной ни с писателем, ни с парсером. Нормализуем переносы.
    Assert(docx.Replace("\r\n", "\n").Contains("Краткая сводка по рынку.\n"),
        "docx paragraphs must stay separate lines, not one run-on string");

    var xlsx = DocumentParser.Parse(OfficeDocumentWriter.Create(OfficeFormat.Xlsx, OfficeSampleMarkdown), "r.xlsx");
    Assert(xlsx.Contains("Лист: Цены"), $"a table becomes a sheet named after its heading, got: {xlsx}");
    Assert(xlsx.Contains("| Утро | 1290.5 | 2026-09-23 |"), "numbers become numbers, dates stay text");
    Assert(xlsx.Contains("| Бодрость | 250 | 007 |"), "identifiers with leading zeros stay text");

    var csv = DocumentParser.Parse(OfficeDocumentWriter.Create(OfficeFormat.Xlsx, "Имя;Город\nАня;\"Москва; центр\""), "c.xlsx");
    Assert(csv.Contains("| Аня | Москва; центр |"), $"plain CSV text becomes a sheet, got: {csv}");

    var pptx = DocumentParser.Parse(OfficeDocumentWriter.Create(OfficeFormat.Pptx, OfficeSampleMarkdown, "Deck"), "r.pptx");
    // Same portability fix as the docx assertion above: the parsed text uses Environment.NewLine.
    Assert(pptx.Replace("\r\n", "\n").Contains("## Слайд 1\nОтчёт по кофейням") && pptx.Replace("\r\n", "\n").Contains("## Слайд 2\nЦены"),
        $"every #/## heading starts a slide, got: {pptx}");

    var longDeck = "## Пункты\n" + string.Join("\n", Enumerable.Range(1, 11).Select(i => $"- п{i}"));
    var slides = DocumentParser.Parse(OfficeDocumentWriter.Create(OfficeFormat.Pptx, longDeck), "l.pptx");
    Assert(slides.Contains("Пункты (продолжение)") && slides.Contains("п11"), "an overfull slide continues on the next one");

    foreach (var format in new[] { OfficeFormat.Docx, OfficeFormat.Xlsx, OfficeFormat.Pptx })
    {
        // Control characters from model output must not produce an unreadable file.
        var bytes = OfficeDocumentWriter.Create(format, "# Заголовок\u0001\n| a | b\u0007 |\n|---|---|\n| 1 | 2 |");
        var readBack = DocumentParser.Parse(bytes, "x" + OfficeDocumentWriter.Extension(format));
        var expected = format == OfficeFormat.Xlsx ? "| 1 | 2 |" : "Заголовок";
        Assert(readBack.Contains(expected), $"{format} must stay valid XML with control characters in the text, got: {readBack}");
    }
    return Task.CompletedTask;
}

Task TestAttachmentTextComposedAsync()
{
    TaskAttachment Attach(string name, string contentType, byte[] bytes) => new(name, Convert.ToBase64String(bytes), contentType);

    var docx = Attach("plan.docx", "application/vnd.openxmlformats-officedocument.wordprocessingml.document",
        OfficeDocumentWriter.Create(OfficeFormat.Docx, "# План\nОткрыть кофейню в марте."));
    var xlsx = Attach("budget.xlsx", "application/octet-stream",
        OfficeDocumentWriter.Create(OfficeFormat.Xlsx, "| Статья | Сумма |\n|---|---|\n| Аренда | 90000 |"));
    var legacy = Attach("old.doc", "application/msword", new byte[] { 0xD0, 0xCF, 0x11, 0xE0 });
    var image = Attach("photo.png", "image/png", new byte[] { 1, 2, 3 });

    var message = AttachmentText.ComposeUserMessage("Что в файлах?", new List<TaskAttachment> { docx, xlsx, legacy, image });
    Assert(message.StartsWith("Что в файлах?"), "the user's own text comes first");
    Assert(message.Contains("Открыть кофейню в марте.") && message.Contains("| Аренда | 90000 |"),
        $"document text must be in the message the model receives, got: {message}");
    Assert(message.Contains("«old.doc»") && message.Contains("не извлекается"), "a legacy binary format is named, not dumped as garbage");
    Assert(!message.Contains("photo.png"), "images keep going to the model as images");

    var big = Attach("big.txt", "text/plain", System.Text.Encoding.UTF8.GetBytes(new string('я', AttachmentText.MaxCharsPerAttachment + 500)));
    var capped = AttachmentText.ComposeUserMessage("?", new List<TaskAttachment> { big });
    Assert(capped.Contains("показаны первые"), "an oversized document is truncated with an explicit note");
    Assert(AttachmentText.ComposeUserMessage("без вложений", null) == "без вложений", "no attachments, no change");
    return Task.CompletedTask;
}

async Task TestAgentDocumentToolsAsync()
{
    var root = CreateTempWorkspaceRoot();
    try
    {
        var llm = new ScriptedAgentLlm
        {
            FirstTurnCalls = new()
            {
                new("call_doc", "function", new LlmFunctionCall("create_document",
                    "{\"path\":\"otchet.docx\",\"content\":\"# Отчёт\\n- пункт один\"}")),
                new("call_read", "function", new LlmFunctionCall("read_document_file", "{\"path\":\"otchet.docx\"}")),
            },
            FinalText = "Готово: otchet.docx.",
        };
        var hub = new RecordingHubContext();
        var (runner, job, context) = CreateAgentRunner(root, llm, hub, 30, ConexyModelType.ConexyCowork, CreateEditorService(root));

        using var guard = new CancellationTokenSource(TimeSpan.FromSeconds(30));
        var result = await runner.RunLoopAsync(job, context, guard.Token);

        Assert(llm.AdvertisedTools.Contains("create_document") && llm.AdvertisedTools.Contains("read_document_file"),
            "Cowork must be offered the document tools");
        var file = Path.Combine(CreateWorkspaceService(root).GetTaskWorkspacePath(job.ChatId), "otchet.docx");
        Assert(File.Exists(file), "create_document must write the file into the workspace");
        Assert(DocumentParser.Parse(File.ReadAllBytes(file), file).Contains("пункт один"), "the file must be a real .docx");
        Assert(result.Contains("otchet.docx"), "the created document is listed in the final answer");
        Assert(llm.AuditCalls == 0, "a binary document is never sent to the code auditor");
    }
    finally
    {
        DeleteDirBestEffort(root);
    }
}

// COWORK_MODE: добавлено 2026-09-23 — Cowork отличается от Coder только промптом и инструментами;
// всё остальное (очередь, раннер, лимит токенов агента) обязано быть общим.
async Task TestCoworkModeRoutingAsync()
{
    Assert(ConexyModelMapper.TryParse("conexy-cowork", out var cowork) && cowork == ConexyModelType.ConexyCowork,
        "conexy-cowork must parse");
    Assert(cowork.ToPublicName() == "conexy-cowork", "the public name must round-trip");
    Assert(cowork.IsAgent() && ConexyModelType.ConexyCoder.IsAgent(), "both agent modes go through the agent pipeline");
    Assert(!ConexyModelType.ConexyV1Flash.IsAgent() && !ConexyModelType.ConexyV1Pro.IsAgent(), "chat models stay chat");

    var root = CreateTempWorkspaceRoot();
    try
    {
        var (runner, _, _) = CreateAgentRunner(root, new ScriptedAgentLlm(), new RecordingHubContext(), 30);
        var coworkPrompt = runner.GetSystemPrompt(ConexyModelType.ConexyCowork);
        var coderPrompt = runner.GetSystemPrompt(ConexyModelType.ConexyCoder);
        Assert(coworkPrompt.Contains("ConexyAI Cowork"),
            "Cowork gets its own charter");
        // PREFIX_CACHE: дата волатильна и НЕ должна сидеть в стабильном уставе.
        Assert(!coworkPrompt.Contains("Текущая дата"),
            "the current date must not be part of the stable charter (it would break the prefix cache)");
        Assert(coderPrompt.Contains("ConexyAI Coder") && !coderPrompt.Contains("Cowork"), "Coder keeps its charter");
    }
    finally
    {
        DeleteDirBestEffort(root);
    }

    // The request path enqueues Cowork like any other model.
    await using var context = CreateContext("cowork_" + Guid.NewGuid().ToString("N"));
    var (service, queue) = CreateService(context);
    var response = await service.ExecuteAsync(Guid.NewGuid(), new ConexyRequest("conexy-cowork", "сводка"));
    Assert(response.Model == "conexy-cowork", $"the task row must record the mode, was {response.Model}");
    Assert(queue.Enqueued.Count == 1 && queue.Enqueued[0].ModelType == ConexyModelType.ConexyCowork, "the job must carry the Cowork mode");
}

async Task TestCoworkToolsAndNoCodeAuditAsync()
{
    var root = CreateTempWorkspaceRoot();
    try
    {
        var llm = new ScriptedAgentLlm
        {
            FirstTurnCalls = new()
            {
                // Not offered to Cowork, but a model can still name it: it must be refused, not run.
                new("call_bash", "function", new LlmFunctionCall("bash", "{\"description\":\"Run the command\",\"command\":\"echo SHOULD_NOT_RUN\"}")),
                new("call_doc", "function", new LlmFunctionCall("str_replace_editor",
                    "{\"command\":\"create\",\"path\":\"svodka.md\",\"file_text\":\"# Сводка\\n- пункт\"}")),
            },
            FinalText = "Сводка готова: svodka.md.",
        };
        var hub = new RecordingHubContext();
        var (runner, job, context) = CreateAgentRunner(
            root, llm, hub, 30, ConexyModelType.ConexyCowork, CreateEditorService(root));

        using var guard = new CancellationTokenSource(TimeSpan.FromSeconds(30));
        var result = await runner.RunLoopAsync(job, context, guard.Token);

        Assert(!llm.AdvertisedTools.Contains("bash") && !llm.AdvertisedTools.Contains("terminal_exec") &&
               !llm.AdvertisedTools.Contains("github_action") && !llm.AdvertisedTools.Contains("take_screenshot"),
            $"Cowork must not be offered code tools, got [{string.Join(", ", llm.AdvertisedTools)}]");
        Assert(llm.AdvertisedTools.Contains("edit") && !llm.AdvertisedTools.Contains("str_replace_editor") && llm.AdvertisedTools.Contains("web_search") &&
               llm.AdvertisedTools.Contains("search_documents"),
            "Cowork must be offered documents, the knowledge base and the web");
        Assert(llm.AuditCalls == 0, "the code auditor must not review a Cowork report");

        var document = Path.Combine(CreateWorkspaceService(root).GetTaskWorkspacePath(job.ChatId), "svodka.md");
        Assert(File.Exists(document) && File.ReadAllText(document).Contains("# Сводка"), "the document must be written to the workspace");
        Assert(result.Contains("Сводка готова") && result.Contains("svodka.md"), "the final answer lists the document");
        Assert(!result.Contains("SHOULD_NOT_RUN"), "a refused command must not appear among executed commands");
    }
    finally
    {
        DeleteDirBestEffort(root);
    }
}

// TASK_ORPHAN_RECOVERY: добавлено 2026-09-23 — рестарт бэкенда посреди задачи оставлял строку Running
// навсегда: очередь в памяти умерла вместе с процессом, закрыть задачу было некому, а сторож на клиенте
// бесконечно видел `running`. При старте воркер обязан закрыть такие строки, не трогая завершённые.
async Task TestWorkerStartupClosesOrphanedTasksAsync()
{
    var databaseRoot = new Microsoft.EntityFrameworkCore.Storage.InMemoryDatabaseRoot();
    var dbName = "orphans_" + Guid.NewGuid().ToString("N");
    var services = new ServiceCollection();
    services.AddDbContext<DbConexy>(o => o.UseTestDatabase(dbName, databaseRoot));
    services.AddScoped<IConexyRepository, ConexyRepository>();
    await using var provider = services.BuildServiceProvider();

    var ids = new Dictionary<ConexyStatus, Guid>();
    await using (var scope = provider.CreateAsyncScope())
    {
        var db = scope.ServiceProvider.GetRequiredService<DbConexy>();
        foreach (var status in Enum.GetValues<ConexyStatus>())
        {
            ids[status] = Guid.NewGuid();
            db.Conexy.Add(new ConexyEntity
            {
                Id = ids[status],
                UserId = Guid.NewGuid(),
                Model = "conexy-coder",
                Prompt = "p",
                Status = status,
                Result = status == ConexyStatus.Completed ? "done" : null
            });
        }
        await db.SaveChangesAsync();
    }

    // Only the start-up path is exercised: the queue is empty, so no job ever reaches the other deps.
    var worker = new ConexyBackgroundWorker(
        new ConexyQueue(),
        queueGuard: null!,
        cancellations: null!,
        todoService: null!,
        pendingActions: null!,
        provider.GetRequiredService<IServiceScopeFactory>(),
        new FakeHubContext(),
        workspaceService: null!,
        NullLogger<ConexyBackgroundWorker>.Instance);

    await worker.StartAsync(CancellationToken.None);
    await worker.StopAsync(CancellationToken.None);

    await using (var scope = provider.CreateAsyncScope())
    {
        var db = scope.ServiceProvider.GetRequiredService<DbConexy>();
        foreach (var status in new[] { ConexyStatus.Pending, ConexyStatus.Running })
        {
            var task = await db.Conexy.AsNoTracking().SingleAsync(x => x.Id == ids[status]);
            Assert(task.Status == ConexyStatus.Failed, $"a {status} task left by a dead process must be closed, was {task.Status}");
            Assert(task.Result?.Contains("перезапуск") == true, "the client must be told why the task ended");
            Assert(task.FinishedAt is not null, "a closed task must carry FinishedAt");
        }

        var completed = await db.Conexy.AsNoTracking().SingleAsync(x => x.Id == ids[ConexyStatus.Completed]);
        Assert(completed.Status == ConexyStatus.Completed && completed.Result == "done", "finished tasks must stay untouched");
        var cancelled = await db.Conexy.AsNoTracking().SingleAsync(x => x.Id == ids[ConexyStatus.Cancelled]);
        Assert(cancelled.Status == ConexyStatus.Cancelled, "cancelled tasks must stay untouched");
        var failed = await db.Conexy.AsNoTracking().SingleAsync(x => x.Id == ids[ConexyStatus.Failed]);
        Assert(failed.Status == ConexyStatus.Failed && failed.Result is null, "failed tasks keep their own error");
    }
}

sealed class FakeQueue : IConexyQueue
{
    public List<ConexyJob> Enqueued { get; } = new();

    public ValueTask EnqueueAsync(ConexyJob job, CancellationToken ct = default)
    {
        Enqueued.Add(job);
        return ValueTask.CompletedTask;
    }

    public IAsyncEnumerable<ConexyJob> ReadAllAsync(CancellationToken ct = default) =>
        throw new NotImplementedException();
}

sealed class FakeWebHostEnvironment : IWebHostEnvironment
{
    public string ApplicationName { get; set; } = "Test";
    public IFileProvider WebRootFileProvider { get; set; } = null!;
    public string WebRootPath { get; set; } = "";
    public string EnvironmentName { get; set; } = "Development";
    public string ContentRootPath { get; set; } = "";
    public IFileProvider ContentRootFileProvider { get; set; } = null!;
}

sealed class FakeHubContext : IHubContext<ConexyHub>
{
    public IHubClients Clients { get; } = new FakeHubClients();
    public IGroupManager Groups { get; } = new FakeGroupManager();
}

// Restores the test project to a compilable state after ConexyService and ConexyBashService gained
// constructor dependencies. Both stubs are deliberately minimal: these suites assert session
// ownership and the workspace path jail, so they never reach a real sandbox or a real limit check.
sealed class FakeSubscriptionService : ISubscriptionService
{
    public Task<SubscriptionUsageDto> GetUsageAsync(Guid userId, CancellationToken ct = default) =>
        Task.FromResult(new SubscriptionUsageDto(
            "Free",
            0, 0, DateTime.UtcNow,
            0, 0, DateTime.UtcNow,
            0, 0, DateTime.UtcNow,
            // COWORK_BUDGET: у заглушки нулевой бюджет Cowork — эти тесты лимиты не проверяют.
            0, 0, DateTime.UtcNow,
            // CACHE_STATS: заглушке показывать нечего.
            0, 0, 98, false));

    public Task<UsageDecision> CheckBeforeRunAsync(Guid userId, ConexyModelType modelType, CancellationToken ct = default) =>
        Task.FromResult(new UsageDecision(UsageDecisionKind.Allowed));

    // BUDGET_UNITS: этим тестам лимиты не важны — отдаём неограниченный токенный бюджет.
    public Task<UsagePoolBudget> GetRunBudgetAsync(Guid userId, ConexyModelType modelType, CancellationToken ct = default) =>
        Task.FromResult(new UsagePoolBudget("agent", UsageBudgetUnit.Tokens, 0, 0, DateTime.UtcNow));

    public Task<UsageDecision> AdmitAgentRunAsync(Guid userId, ConexyModelType modelType, CancellationToken ct = default) =>
        Task.FromResult(new UsageDecision(UsageDecisionKind.Allowed));

    public Task RecordRequestAsync(Guid userId, ConexyModelType modelType, CancellationToken ct = default) =>
        Task.CompletedTask;

    public Task<long> RecordAgentTokensAsync(Guid userId, ConexyModelType modelType, LlmTokenUsage usage, CancellationToken ct = default) =>
        Task.FromResult(usage.Total);

    public Task<SubscriptionUsageDto> ResetLimitsAsync(Guid userId, CancellationToken ct = default) =>
        GetUsageAsync(userId, ct);
}

sealed class FakeUserIntegrationsService : IUserIntegrationsService
{
    public string? Token { get; init; }
    public Task<bool> HasGitHubTokenAsync(Guid userId, CancellationToken ct = default) => Task.FromResult(false);
    public Task SaveGitHubTokenAsync(Guid userId, string token, CancellationToken ct = default) => Task.CompletedTask;
    public Task ClearGitHubTokenAsync(Guid userId, CancellationToken ct = default) => Task.CompletedTask;
    public Task<IReadOnlyList<McpServerInput>> GetMcpServersAsync(Guid userId, CancellationToken ct = default) =>
        Task.FromResult<IReadOnlyList<McpServerInput>>(Array.Empty<McpServerInput>());
    public Task SaveMcpServersAsync(Guid userId, IReadOnlyList<McpServerInput> servers, CancellationToken ct = default) =>
        Task.CompletedTask;
    public Task<StoredIntegrations> GetForRunAsync(Guid userId, CancellationToken ct = default) =>
        Task.FromResult(new StoredIntegrations(Token, Array.Empty<McpServerInput>()));
}

sealed class FakeSandboxRunner : IDockerSandboxRunner
{
    public Task<bool> IsDockerAvailableAsync(CancellationToken ct = default) => Task.FromResult(true);

    public Task<SandboxExecutionResult> RunAsync(
        string command,
        string workspaceHostPath,
        TimeSpan timeout,
        CancellationToken ct = default,
        string? sessionStateHostPath = null) =>
        Task.FromResult(new SandboxExecutionResult(true, 0, string.Empty, false, null));

    // BACKGROUND_JOB: фоновый запуск в тестовой песочнице считается успешным без контейнера.
    public Task<(bool Ok, string Output)> StartBackgroundAsync(
        string command,
        string workspaceHostPath,
        string? sessionStateHostPath,
        string containerName,
        CancellationToken ct = default) => Task.FromResult((true, string.Empty));
}

// SANDBOX_SESSIONS: добавлено 2026-09-23 — заглушка хранилища состояния песочницы для тестов,
// которым важна только изоляция команд, а не сам Docker.
sealed class FakeSandboxSessionStore : ISandboxSessionStore
{
    private readonly Dictionary<Guid, string> _paths = [];

    public string GetOrCreateStatePath(Guid sessionId)
    {
        if (!_paths.TryGetValue(sessionId, out var path))
        {
            path = Path.Combine(Path.GetTempPath(), "conexy-test-sandbox", sessionId.ToString("N"));
            _paths[sessionId] = path;
        }

        return path;
    }

    public void Touch(Guid sessionId) => GetOrCreateStatePath(sessionId);

    public IReadOnlyList<SandboxSessionSnapshot> CollectIdle(TimeSpan timeout) => [];

    public int ActiveSessionCount => _paths.Count;
}

sealed class FakeHubClients : IHubClients
{
    public IClientProxy All => NoopClientProxy.Instance;
    public IClientProxy AllExcept(IReadOnlyList<string> excludedConnectionIds) => NoopClientProxy.Instance;
    public IClientProxy Client(string connectionId) => NoopClientProxy.Instance;
    public IClientProxy Clients(IReadOnlyList<string> connectionIds) => NoopClientProxy.Instance;
    public IClientProxy Group(string groupName) => NoopClientProxy.Instance;
    public IClientProxy GroupExcept(string groupName, IReadOnlyList<string> excludedConnectionIds) => NoopClientProxy.Instance;
    public IClientProxy Groups(IReadOnlyList<string> groupNames) => NoopClientProxy.Instance;
    public IClientProxy User(string userId) => NoopClientProxy.Instance;
    public IClientProxy Users(IReadOnlyList<string> userIds) => NoopClientProxy.Instance;
}

sealed class NoopClientProxy : IClientProxy
{
    public static NoopClientProxy Instance { get; } = new();
    public Task SendCoreAsync(string method, object?[] args, CancellationToken cancellationToken = default) => Task.CompletedTask;
}

sealed class FakeGroupManager : IGroupManager
{
    public Task AddToGroupAsync(string connectionId, string groupName, CancellationToken cancellationToken = default) => Task.CompletedTask;
    public Task RemoveFromGroupAsync(string connectionId, string groupName, CancellationToken cancellationToken = default) => Task.CompletedTask;
}

sealed class RecordingHubContext : IHubContext<ConexyHub>
{
    public System.Collections.Concurrent.ConcurrentQueue<(string Method, object?[] Args)> Sent { get; } = new();
    public IHubClients Clients { get; }
    public IGroupManager Groups { get; } = new FakeGroupManager();

    public RecordingHubContext()
    {
        Clients = new RecordingHubClients(this);
    }
}

sealed class RecordingHubClients : IHubClients
{
    private readonly RecordingHubContext _hub;
    public RecordingHubClients(RecordingHubContext hub) { _hub = hub; }

    public IClientProxy All => new RecordingClientProxy(_hub);
    public IClientProxy AllExcept(IReadOnlyList<string> excludedConnectionIds) => new RecordingClientProxy(_hub);
    public IClientProxy Client(string connectionId) => new RecordingClientProxy(_hub);
    public IClientProxy Clients(IReadOnlyList<string> connectionIds) => new RecordingClientProxy(_hub);
    public IClientProxy Group(string groupName) => new RecordingClientProxy(_hub);
    public IClientProxy GroupExcept(string groupName, IReadOnlyList<string> excludedConnectionIds) => new RecordingClientProxy(_hub);
    public IClientProxy Groups(IReadOnlyList<string> groupNames) => new RecordingClientProxy(_hub);
    public IClientProxy User(string userId) => new RecordingClientProxy(_hub);
    public IClientProxy Users(IReadOnlyList<string> userIds) => new RecordingClientProxy(_hub);
}

sealed class RecordingClientProxy : IClientProxy
{
    private readonly RecordingHubContext _hub;
    public RecordingClientProxy(RecordingHubContext hub) { _hub = hub; }

    public Task SendCoreAsync(string method, object?[] args, CancellationToken cancellationToken = default)
    {
        _hub.Sent.Enqueue((method, args));
        return Task.CompletedTask;
    }
}

// AUDITOR_BUDGET: добавлено 2026-09-23 — модель агента, которая за два хода пишет app.js и сдаёт
// ответ, и аудитор, который либо отвечает сразу, либо молчит до отмены (как зависший upstream).
sealed class ScriptedAgentLlm : IConexyLlmClient
{
    private int _turn;

    // COWORK_MODE: the first turn's tool calls and the final text are scriptable per test.
    public List<LlmToolCall> FirstTurnCalls { get; init; } = new()
    {
        new("call_1", "function", new LlmFunctionCall("file_write", "{\"path\":\"app.js\",\"content\":\"console.log('app');\"}"))
    };
    public string FinalText { get; init; } = "app.js готов.";
    public List<string> AdvertisedTools { get; } = new();

    public bool HangAudit { get; init; }
    public string AuditReply { get; init; } = "{\"verdict\":\"APPROVED\"}";
    public int AuditCalls { get; private set; }
    public string AuditPrompt { get; private set; } = string.Empty;

    public async Task<LlmChatResult> SendChatAsync(
        ConexyModelType modelType,
        List<ChatMessage> messages,
        List<object> tools,
        string? reasoningEffort = null,
        Guid? taskId = null,
        CancellationToken ct = default,
        LlmRoute? route = null)
    {
        AuditCalls++;
        AuditPrompt = messages.LastOrDefault()?.Text ?? string.Empty;
        if (HangAudit)
        {
            await Task.Delay(Timeout.Infinite, ct);
        }

        return new LlmChatResult(new ChatMessage("assistant", AuditReply), 10);
    }

    public async IAsyncEnumerable<StreamDelta> StreamChatAsync(
        List<ChatMessage> messages,
        ConexyModelType modelType,
        string? reasoningEffort = null,
        List<object>? tools = null,
        string? toolChoice = null,
        Guid? taskId = null,
        [System.Runtime.CompilerServices.EnumeratorCancellation] CancellationToken ct = default,
        LlmRoute? route = null)
    {
        await Task.Yield();
        if (Interlocked.Increment(ref _turn) == 1)
        {
            foreach (var schema in tools ?? new List<object>())
            {
                AdvertisedTools.Add(System.Text.Json.JsonSerializer.SerializeToElement(schema)
                    .GetProperty("function").GetProperty("name").GetString() ?? "");
            }

            yield return new StreamDelta(ToolCalls: FirstTurnCalls);
            yield break;
        }

        yield return new StreamDelta(Content: FinalText);
    }
}

// CROSS_CHAT_CONTEXT: memory stand-in that counts extraction requests and injects no facts.
sealed class RecordingMemoryService : IUserMemoryService
{
    public int Extractions { get; private set; }
    public Task<IReadOnlyList<string>> GetFactsAsync(Guid userId, CancellationToken ct = default) =>
        Task.FromResult<IReadOnlyList<string>>(Array.Empty<string>());
    public void EnqueueExtraction(Guid userId, Guid chatId) => Extractions++;
    public Task<string> BuildPromptBlockAsync(Guid userId, CancellationToken ct = default) => Task.FromResult(string.Empty);
    // MEMORY_CONTROL: управление памятью этому стабу не нужно.
    public Task<IReadOnlyList<UserMemoryFactEntity>> GetFactEntriesAsync(Guid userId, CancellationToken ct = default) =>
        Task.FromResult<IReadOnlyList<UserMemoryFactEntity>>(Array.Empty<UserMemoryFactEntity>());
    public Task<bool> DeleteFactAsync(Guid userId, Guid factId, CancellationToken ct = default) => Task.FromResult(false);
    public Task ClearAsync(Guid userId, CancellationToken ct = default) => Task.CompletedTask;
}

sealed class UnavailableVisionService : IConexyVisionService
{
    public Task<bool> IsAvailableAsync(CancellationToken ct = default) => Task.FromResult(false);

    public Task<string> CaptureScreenshotBase64Async(
        Guid chatId,
        string targetUrlOrPath,
        int viewportWidth = 1280,
        int viewportHeight = 800,
        CancellationToken ct = default) =>
        throw new NotSupportedException("Chromium is not available in tests.");
}

sealed class StaticConversationService : IConversationService
{
    public Task<List<ChatMessage>> BuildRequestAsync(ConversationContext context, CancellationToken ct = default) =>
        Task.FromResult(new List<ChatMessage> { new("system", context.SystemPrompt), new("user", context.UserMessage) });

    public Task PersistTurnAsync(ConversationContext context, string assistantText, TurnOutcome outcome, CancellationToken ct = default) =>
        Task.CompletedTask;

    public Task<IReadOnlyList<ConexyChatMessageEntity>> GetHistoryAsync(
        Guid userId,
        Guid chatId,
        bool incognito,
        int? depth,
        CancellationToken ct = default) =>
        Task.FromResult<IReadOnlyList<ConexyChatMessageEntity>>(Array.Empty<ConexyChatMessageEntity>());

    // CHAT_SYNC: список чатов этому стабу не нужен — он подменяет собой обращение к модели.
    public Task<IReadOnlyList<ChatListSummary>> GetChatsAsync(
        Guid userId, int limit, CancellationToken ct = default) =>
        Task.FromResult<IReadOnlyList<ChatListSummary>>(Array.Empty<ChatListSummary>());

    // CHAT_DELETE: удаления у стаба тоже нет — он не владеет историей.
    public Task<int> DeleteChatAsync(Guid userId, Guid chatId, CancellationToken ct = default) =>
        Task.FromResult(0);

    // CHAT_SYNC_COMPLETE: и полного списка id тоже.
    public Task<IReadOnlyList<Guid>> GetChatIdsAsync(Guid userId, CancellationToken ct = default) =>
        Task.FromResult<IReadOnlyList<Guid>>(Array.Empty<Guid>());

    // CHAT_SHARE_LINK: и отдельного чата тоже.
    public Task<ChatListSummary?> GetChatAsync(Guid userId, Guid chatId, CancellationToken ct = default) =>
        Task.FromResult<ChatListSummary?>(null);

    // SHARE_PUBLIC: публичный доступ этому стабу не нужен.
    public Task<bool> SetChatShareTokenAsync(Guid userId, Guid chatId, string? token, CancellationToken ct = default) =>
        Task.FromResult(false);

    public Task<SharedChatResult?> GetSharedChatAsync(string token, CancellationToken ct = default) =>
        Task.FromResult<SharedChatResult?>(null);

    // CHAT_RENAME: и переименования тоже — история не у него.
    public Task<int> RenameChatAsync(Guid userId, Guid chatId, string title, CancellationToken ct = default) =>
        Task.FromResult(0);

    // CHAT_PIN: и закрепления тоже.
    public Task<int> SetPinnedAsync(Guid userId, Guid chatId, bool isPinned, CancellationToken ct = default) =>
        Task.FromResult(0);

    public Task<bool> SetHiddenAsync(Guid userId, Guid chatId, bool isHidden, CancellationToken ct = default) =>
        Task.FromResult(false);
}

sealed class FakeHttpMessageHandler : HttpMessageHandler
{
    public Func<HttpRequestMessage, HttpResponseMessage> Responder { get; set; } = _ =>
        new HttpResponseMessage(System.Net.HttpStatusCode.OK)
        {
            Content = new StringContent("{}", System.Text.Encoding.UTF8, "application/json")
        };

    public HttpRequestMessage? LastRequest { get; private set; }

    protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
    {
        LastRequest = request;
        return Task.FromResult(Responder(request));
    }
}
