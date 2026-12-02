using System.Runtime.CompilerServices;
using ConexyAI.Contract;
using ConexyAI.Model;
using ConexyAI.Service;
using ConexyAI.Service.Device;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging.Abstractions;

// WEB_DEVICE: добавлено 2026-10-18 — запуск из веба «на моём ПК»: проекты устройства, маршрутизация
// вызовов (ToolProject/ToolRemote), очередь задач до подключения ПК и итоговый diff.
internal static class DeviceWebTests
{
    [ModuleInitializer]
    internal static void Register()
    {
        TestRegistry.Add("web device: projects are sanitized, capped and bound to the device connection", ProjectsAsync);
        TestRegistry.Add("web device: ToolProject and ToolRemote precede ExecuteTool", RoutingAsync);
        TestRegistry.Add("web device: queued task keeps its reservation and is dispatched on connect", QueueDispatchAsync);
        TestRegistry.Add("web device: queued task can be moved to the sandbox only by its owner", QueueSandboxAsync);
        TestRegistry.Add("web device: turn diff is parsed and stored as a short summary, not a patch", TurnDiffAsync);
        TestRegistry.Add("web device: the turn diff summary is capped and keeps binaries readable", TurnDiffSummaryCapAsync);
        TestRegistry.Add("web device: the stored answer is model text plus a short summary; the full diff stays live", TurnDiffLiveOnlyAsync);
        TestRegistry.Add("web device: local MCP tools of the device are registered and sanitized", DeviceToolsAsync);
        TestRegistry.Add("web device: the window outranks the daemon and a dropped connection falls back", FallbackAsync);
        TestRegistry.Add("web device: a tool call waits for re-registration instead of polling", ReconnectWaitAsync);
        TestRegistry.Add("web device: the presence wait has no 5-second deadline", NoDeadlineWaitAsync);
        TestRegistry.Add("web device: a cancelled presence wait is cleaned up", CancelledWaitAsync);
        TestRegistry.Add("web device: one registration wakes every waiting call", WaitersWakeAsync);
    }

    // WEB_DEVICE: обрыв одного подключения не должен терять ПК, а демон — перехватывать задачи у окна клиента.
    private static Task FallbackAsync()
    {
        var bridge = new DeviceToolBridge(new FakeHubContext(), NullLogger<DeviceToolBridge>.Instance);
        var user = Guid.NewGuid();

        bridge.Register(user, "window", "pc", "Windows", @"C:\work");
        bridge.SetMode(user, "window", "interactive");
        bridge.Register(user, "daemon", "pc", "Windows", @"C:\default");
        bridge.SetMode(user, "daemon", "daemon");
        Assert(bridge.GetInfo(user)!.Workspace == @"C:\work", "the window owns the device even after the daemon registers");

        bridge.Register(user, "daemon", "pc", "Windows", @"C:\default");
        Assert(bridge.GetInfo(user)!.Workspace == @"C:\work", "the daemon's periodic re-registration must not steal the window");

        bridge.Register(user, "window2", "pc", "Windows", @"C:\work2");
        bridge.SetMode(user, "window2", "interactive");
        Assert(bridge.GetInfo(user)!.Workspace == @"C:\work2", "the newest window wins between windows");

        bridge.Unregister("window2");
        Assert(bridge.GetInfo(user)!.Workspace == @"C:\work", "a dropped window falls back to the other window, not offline");

        bridge.Unregister("window");
        Assert(bridge.GetInfo(user)!.Workspace == @"C:\default", "with no windows the daemon takes over");

        bridge.Unregister("daemon");
        Assert(!bridge.IsOnline(user), "no connections left — offline");
        Assert(bridge.GetInfo(user) is null, "no device info when offline");
        Assert(!bridge.SetMode(user, "daemon", "daemon"), "a disconnected connection cannot set its mode");
        return Task.CompletedTask;
    }

    // LOCAL_MCP: без этого агент с сайта не видел Gmail/почту/MCP, хотя на ПК они подключены.
    private static Task DeviceToolsAsync()
    {
        var bridge = new DeviceToolBridge(new FakeHubContext(), NullLogger<DeviceToolBridge>.Instance);
        var user = Guid.NewGuid();

        Assert(bridge.GetTools(user) is null, "no device — no tools");
        Assert(!bridge.RegisterTools(user, "c1", "[]"), "an unregistered connection must be refused");

        bridge.Register(user, "c1", "pc");
        Assert(bridge.RegisterTools(user, "c1", """
            [
              {"name":"local__google__gmail_search","description":"Gmail: поиск писем","inputSchema":{"type":"object","properties":{"query":{"type":"string"}}}},
              {"name":"file_read","description":"not a device tool","inputSchema":{"type":"object"}},
              {"name":"local__mail__search","description":"","inputSchema":"junk"},
              {"name":"local__google__gmail_search","description":"duplicate","inputSchema":{"type":"object"}}
            ]
            """), "device connection accepted");

        var tools = bridge.GetTools(user)!;
        Assert(tools.Select(t => t.Name).SequenceEqual(new[] { "local__google__gmail_search", "local__mail__search" }),
            $"only local tools, no duplicates, got {string.Join(",", tools.Select(t => t.Name))}");
        Assert(tools[0].Description!.Contains("Gmail"), "description kept");
        Assert(tools[0].InputSchema!.Value.TryGetProperty("properties", out _), "schema kept");
        Assert(tools[1].InputSchema is { ValueKind: System.Text.Json.JsonValueKind.Object }, "broken schema replaced");

        Assert(!bridge.RegisterTools(user, "other", "[]"), "another connection cannot overwrite tools");
        bridge.Register(user, "c1", "pc");
        Assert(bridge.GetTools(user)!.Count == 2, "re-registering the same connection keeps tools");
        bridge.Register(user, "c2", "pc");
        Assert(bridge.GetTools(user) is null, "a new connection starts without tools");
        return Task.CompletedTask;
    }

    private static void Assert(bool condition, string message) => TestRegistry.Assert(condition, message);

    private static Task ProjectsAsync()
    {
        var bridge = new DeviceToolBridge(new FakeHubContext(), NullLogger<DeviceToolBridge>.Instance);
        var user = Guid.NewGuid();

        Assert(!bridge.RegisterProjects(user, "c1", "[{\"id\":\"a\",\"name\":\"A\"}]"), "an unregistered connection must be refused");

        bridge.Register(user, "c1", "pc");
        var items = string.Join(",", Enumerable.Range(0, 80).Select(i => $"{{\"id\":\"p{i}\",\"name\":\"{new string('n', 150)}\"}}"));
        Assert(bridge.RegisterProjects(user, "c1", $"[{{\"id\":\"x\",\"name\":\"X\\u0007\",\"path\":\"C:\\\\x\"}},{{\"id\":\"x\"}},{{\"name\":\"no id\"}},{items}]"), "device connection accepted");
        var projects = bridge.GetInfo(user)!.Projects!;
        Assert(projects.Count == DeviceToolBridge.MaxProjects, $"capped to 50, got {projects.Count}");
        Assert(projects[0] is { Id: "x", Name: "X", Path: @"C:\x" }, "control chars stripped, path kept");
        Assert(projects.Count(p => p.Id == "x") == 1, "duplicate ids dropped");
        Assert(projects.All(p => p.Name.Length <= 100), "names capped to 100 chars");

        Assert(!bridge.RegisterProjects(user, "other", "[]"), "another connection cannot overwrite projects");
        bridge.Register(user, "c1", "pc");
        Assert(bridge.GetInfo(user)!.Projects!.Count == 50, "re-registering the same connection keeps projects");
        bridge.Register(user, "c2", "pc");
        Assert(bridge.GetInfo(user)!.Projects!.Count == 0, "a new connection starts without projects");
        Assert(DeviceToolBridge.ParseProjects("not json").Count == 0, "broken json is an empty list");
        return Task.CompletedTask;
    }

    private static async Task RoutingAsync()
    {
        var hub = new RecordingHubContext();
        var bridge = new DeviceToolBridge(hub, NullLogger<DeviceToolBridge>.Instance);
        var user = Guid.NewGuid();
        bridge.Register(user, "c1", "pc");

        var call = bridge.ExecuteAsync(user, Guid.NewGuid(), "bash", "{}", CancellationToken.None, "proj-1", remoteApprovals: true);
        for (var i = 0; i < 50 && !hub.Sent.Any(s => s.Method == HubEvents.ExecuteTool); i++)
            await Task.Delay(10);

        var sent = hub.Sent.ToArray();
        Assert(sent.Select(s => s.Method).SequenceEqual(new[] { HubEvents.ToolProject, HubEvents.ToolRemote, HubEvents.ExecuteTool }),
            $"order was {string.Join(",", sent.Select(s => s.Method))}");
        var callId = (Guid)sent[2].Args[0]!;
        Assert((Guid)sent[0].Args[0]! == callId && (string)sent[0].Args[1]! == "proj-1", "ToolProject(callId, projectId)");
        Assert((Guid)sent[1].Args[0]! == callId, "ToolRemote(callId)");
        Assert(bridge.Complete("c1", callId, "ok", false), "result accepted");
        Assert((await call).Output == "ok", "result returned");

        // Без проекта и без удалённых подтверждений — только ExecuteTool (как у CLI).
        while (hub.Sent.TryDequeue(out _)) { }
        var plain = bridge.ExecuteAsync(user, Guid.NewGuid(), "bash", "{}", CancellationToken.None);
        for (var i = 0; i < 50 && hub.Sent.IsEmpty; i++)
            await Task.Delay(10);
        var only = hub.Sent.ToArray();
        Assert(only.Length == 1 && only[0].Method == HubEvents.ExecuteTool, "CLI calls are unchanged");
        bridge.Complete("c1", (Guid)only[0].Args[0]!, "", false);
        await plain;
    }

    private static (DeviceTaskQueue Queue, ConexyQueueGuard Guard, FakeQueue Inner) CreateQueue()
    {
        var inner = new FakeQueue();
        var guard = new ConexyQueueGuard(inner, NullLogger<ConexyQueueGuard>.Instance);
        var scopes = new ServiceCollection().BuildServiceProvider().GetRequiredService<IServiceScopeFactory>();
        return (new DeviceTaskQueue(guard, scopes, new FakeHubContext(), NullLogger<DeviceTaskQueue>.Instance), guard, inner);
    }

    private static ConexyJob Job(Guid user, Guid task, Guid chat) =>
        new(task, chat, user, ConexyModelType.ConexyCoder, "prompt", UseDevice: true, DeviceProjectId: "p", RemoteApprovals: true);

    private static async Task QueueDispatchAsync()
    {
        var (queue, guard, inner) = CreateQueue();
        var user = Guid.NewGuid();
        var task = Guid.NewGuid();
        var chat = Guid.NewGuid();
        Assert(guard.TryReserve(task, chat), "reserved");
        queue.Hold(Job(user, task, chat));

        Assert(guard.IsInFlight(task), "reservation is kept while waiting");
        Assert(!guard.TryReserve(Guid.NewGuid(), chat), "the chat stays busy while waiting");
        Assert(queue.List(user).Count == 1 && queue.List(Guid.NewGuid()).Count == 0, "listed only for the owner");

        Assert(await queue.DispatchAsync(Guid.NewGuid()) == 0, "another user's device dispatches nothing");
        Assert(await queue.DispatchAsync(user) == 1, "dispatched on connect");
        Assert(inner.Enqueued.Count == 1 && inner.Enqueued[0].UseDevice && inner.Enqueued[0].DeviceProjectId == "p", "device job enqueued as-is");
        Assert(guard.IsInFlight(task), "still in flight until the worker finishes");
        Assert(!queue.Contains(task), "removed from the device queue");
    }

    private static async Task QueueSandboxAsync()
    {
        var (queue, guard, inner) = CreateQueue();
        var user = Guid.NewGuid();
        var task = Guid.NewGuid();
        guard.TryReserve(task, Guid.NewGuid());
        queue.Hold(Job(user, task, Guid.NewGuid()));

        Assert(!await queue.MoveToSandboxAsync(Guid.NewGuid(), task), "a stranger cannot move it");
        Assert(!await queue.CancelAsync(Guid.NewGuid(), task), "a stranger cannot cancel it");
        Assert(await queue.MoveToSandboxAsync(user, task), "the owner can move it");
        var job = inner.Enqueued.Single();
        Assert(!job.UseDevice && job.DeviceProjectId is null && !job.RemoteApprovals && job.DeviceTools is null, "runs in the sandbox");
        Assert(!await queue.MoveToSandboxAsync(user, task), "not queued anymore");
    }

    // SHORT_DIFF_SUMMARY: в сохранённый ответ попадает короткая сводка (заголовок + пути), а НЕ полный
    // diff. Это и был продовый баг: системный блок до 100 000 символов уезжал после ответа модели и
    // прятал её собственный diff.
    private static Task TurnDiffAsync()
    {
        var (files, truncated) = DeviceTurnDiff.Parse(
            "{\"files\":[{\"path\":\"a.txt\",\"status\":\"added\",\"diff\":\"+hi\\n\"},{\"path\":\"b\",\"status\":\"weird\",\"diff\":\"-x\"},{\"status\":\"deleted\"}],\"truncated\":true}");
        Assert(files.Count == 2 && truncated, "files without a path are dropped");
        Assert(files[1].Status == "modified", "unknown status normalized");

        var summary = DeviceTurnDiff.BuildStoredSummary(files);
        Assert(summary.Contains(DeviceTurnDiff.Heading, StringComparison.Ordinal),
            $"the short summary keeps the system heading, got '{summary}'");
        Assert(summary.Contains("a.txt", StringComparison.Ordinal) && summary.Contains("`b`", StringComparison.Ordinal),
            $"every changed path is named, got '{summary}'");
        Assert(summary.Contains("добавлен", StringComparison.Ordinal) &&
               summary.Contains("изменён", StringComparison.Ordinal),
            $"statuses are human-readable, got '{summary}'");
        Assert(!summary.Contains("+hi", StringComparison.Ordinal) &&
               !summary.Contains("-x", StringComparison.Ordinal),
            $"no diff bodies in the stored answer, got '{summary}'");
        Assert(!summary.Contains("```", StringComparison.Ordinal),
            $"no code fences: the patch is live-only, got '{summary}'");

        Assert(DeviceTurnDiff.BuildStoredSummary([]) == string.Empty, "no files — nothing appended");
        return Task.CompletedTask;
    }

    private static Task TurnDiffSummaryCapAsync()
    {
        var many = DeviceTurnDiff.BuildStoredSummary(Enumerable.Range(0, 25)
            .Select(i => new DeviceTurnDiff.FileDiff($"src/f{i:00}.cs", "modified", "@@ -1 +1 @@\n-old\n+new\n"))
            .ToList());
        Assert(many.Contains($"src/f{DeviceTurnDiff.MaxSummaryFiles - 1:00}.cs", StringComparison.Ordinal),
            "the last file inside the cap is listed");
        Assert(!many.Contains($"src/f{DeviceTurnDiff.MaxSummaryFiles:00}.cs", StringComparison.Ordinal),
            "files beyond the cap are not listed");
        Assert(many.Contains($"… и ещё {25 - DeviceTurnDiff.MaxSummaryFiles}.", StringComparison.Ordinal),
            $"the remainder is summarised by count, got '{many}'");
        Assert(!many.Contains("```", StringComparison.Ordinal) && !many.Contains("\n-old", StringComparison.Ordinal),
            $"the cap never degrades into a patch, got '{many}'");

        // Один файл — «1 файл», несколько — «N файлов»: сводка читается как человеческая строка.
        var one = DeviceTurnDiff.BuildStoredSummary([new DeviceTurnDiff.FileDiff("a.cs", "modified", "+x")]);
        Assert(one.Contains("1 файл.", StringComparison.Ordinal), $"singular count, got '{one}'");

        var binary = DeviceTurnDiff.BuildStoredSummary([
            new DeviceTurnDiff.FileDiff("resume_Kravtsov.docx", "added", DeviceTurnDiff.BinaryPlaceholder),
            new DeviceTurnDiff.FileDiff("setup.exe", "modified", DeviceTurnDiff.BinaryPlaceholder),
        ]);
        Assert(binary.Contains("resume_Kravtsov.docx", StringComparison.Ordinal) &&
               binary.Contains("документ Word", StringComparison.Ordinal),
            $".docx stays a readable Word document line, got '{binary}'");
        Assert(binary.Contains("setup.exe", StringComparison.Ordinal) &&
               binary.Contains("бинарный файл", StringComparison.Ordinal),
            $"a non-document binary keeps a readable explanation, got '{binary}'");
        Assert(!binary.Contains(DeviceTurnDiff.BinaryPlaceholder + "\n", StringComparison.Ordinal),
            $"the bare 'Бинарный файл' placeholder is not dumped as a body, got '{binary}'");
        return Task.CompletedTask;
    }

    // PRESENTATION_SPLIT: сохранённый ответ = текст модели БАЙТ-В-БАЙТ + короткая сводка. Полный diff
    // (с телами патчей) уходит только событием OnDeviceDiff — из него рисуется живая карточка.
    private static async Task TurnDiffLiveOnlyAsync()
    {
        var hub = new RecordingHubContext();
        var bridge = new DeviceToolBridge(hub, NullLogger<DeviceToolBridge>.Instance);
        var user = Guid.NewGuid();
        bridge.Register(user, "c1", "pc");
        using var services = new ServiceCollection()
            .AddSingleton<IDeviceToolBridge>(bridge)
            .BuildServiceProvider();
        var job = Job(user, Guid.NewGuid(), Guid.NewGuid());

        // Ответ модели, в котором УЖЕ есть свой markdown-diff: он не должен быть обрезан или переписан.
        const string modelAnswer =
            "Готово. Вот патч, который я применил:\n\n```diff\n--- a/src/other.ts\n+++ b/src/other.ts\n@@ -1 +1 @@\n-model old\n+model new\n```\n\nКонец.";
        const string patch = "@@ -1 +1 @@\n-device old\n+device new\n";
        const string devicePayload = "{\"files\":[{\"path\":\"src/app.ts\",\"status\":\"modified\",\"diff\":\"@@ -1 +1 @@\\n-device old\\n+device new\\n\"}],\"truncated\":false}";

        var collect = DeviceTurnDiff.CollectAsync(services, hub, job, NullLogger.Instance, CancellationToken.None);
        var callId = await WaitForToolCallAsync(hub, "the device is asked for turn_diff");
        var call = hub.Sent.Single(s => s.Method == HubEvents.ExecuteTool);
        Assert((string)call.Args[2]! == DeviceTurnDiff.Tool, $"the service tool is turn_diff, got '{call.Args[2]}'");
        Assert(bridge.Complete("c1", callId, devicePayload, false), "the device returns its diff");

        var summary = await collect;
        var stored = modelAnswer + summary; // ровно то, что воркер сохранит: result += CollectAsync(...)

        Assert(stored.StartsWith(modelAnswer, StringComparison.Ordinal),
            "the model's own text (including its code block) survives byte-for-byte");
        Assert(stored.Contains("+model new", StringComparison.Ordinal),
            "the model's own diff body is still there, it belongs to the model");
        Assert(summary.Contains(DeviceTurnDiff.Heading, StringComparison.Ordinal) &&
               summary.Contains("src/app.ts", StringComparison.Ordinal),
            $"the stored answer gets the short summary, got '{summary}'");
        Assert(!stored.Contains(patch, StringComparison.Ordinal),
            "the system never appends the full patch to the model's answer");
        Assert(!summary.Contains("```", StringComparison.Ordinal), "the summary is not a fenced diff");

        // Живая карточка работает: событие всё ещё несёт полный diff каждого файла.
        var diffEvent = hub.Sent.Single(s => s.Method == HubEvents.OnDeviceDiff);
        var payload = System.Text.Json.JsonSerializer.SerializeToElement(diffEvent.Args[0]);
        var eventFiles = payload.GetProperty("files");
        Assert(eventFiles.GetArrayLength() == 1, "OnDeviceDiff still carries every changed file");
        Assert(eventFiles[0].GetProperty("path").GetString() == "src/app.ts", "the event names the path");
        Assert(eventFiles[0].GetProperty("diff").GetString() == patch, "the event carries the full patch for the live card");
    }

    // DESKTOP_PRESENCE: обрыв между вызовами инструментов не должен ронять задачу. Вызов ждёт присутствия ПК
    // событием (без опроса и без 5-секундного дедлайна) и уходит уже на переподключённое соединение.
    private static async Task ReconnectWaitAsync()
    {
        var hub = new RecordingHubContext();
        var bridge = new DeviceToolBridge(hub, NullLogger<DeviceToolBridge>.Instance);
        var user = Guid.NewGuid();

        bridge.Register(user, "old", "pc");
        bridge.Unregister("old");

        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(10));
        var call = bridge.ExecuteAsync(user, Guid.NewGuid(), "bash", "{}", timeout.Token);
        Assert(await WaitUntilAsync(() => bridge.PresenceWaitersForTests(user) == 1), "the call waits for the PC instead of failing");
        Assert(hub.Sent.IsEmpty, "nothing is sent to the dropped connection");

        bridge.Register(user, "new", "pc");
        var callId = await WaitForToolCallAsync(hub, "the call is dispatched once the PC re-registers");
        Assert(!bridge.Complete("old", callId, "stale", false), "the dropped connection cannot complete the call");
        Assert(bridge.Complete("new", callId, "ok", false), "the re-registered connection completes the call");
        Assert((await call).Output == "ok", "the waiting call returns the result of the reconnected PC");
    }

    // DESKTOP_PRESENCE: старый костыль сдавался через 5 секунд, хотя десктоп переподключается бесконечно
    // (ForeverRetryPolicy). Переподключение дольше 5 секунд больше не роняет задачу.
    private static async Task NoDeadlineWaitAsync()
    {
        var hub = new RecordingHubContext();
        var bridge = new DeviceToolBridge(hub, NullLogger<DeviceToolBridge>.Instance);
        var user = Guid.NewGuid();

        bridge.Register(user, "c1", "pc");
        bridge.Unregister("c1");

        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(20));
        var call = bridge.ExecuteAsync(user, Guid.NewGuid(), "bash", "{}", timeout.Token);
        await Task.Delay(TimeSpan.FromSeconds(5.5));
        Assert(!call.IsCompleted, "the wait must not expire on the old 5-second deadline");
        Assert(hub.Sent.IsEmpty, "nothing was sent while the PC was away");

        bridge.Register(user, "c2", "pc");
        var callId = await WaitForToolCallAsync(hub, "the call is dispatched after a long reconnect");
        Assert(bridge.Complete("c2", callId, "ok", false), "result accepted");
        Assert((await call).Output == "ok", "the call proceeds after the long reconnect");
    }

    // DESKTOP_PRESENCE: единственный выход из ожидания — отмена. Отменённое ожидание снимается с набора
    // (не течёт) и не отправляет вызов мёртвому подключению.
    private static async Task CancelledWaitAsync()
    {
        var hub = new RecordingHubContext();
        var bridge = new DeviceToolBridge(hub, NullLogger<DeviceToolBridge>.Instance);
        var user = Guid.NewGuid();
        bridge.Register(user, "c1", "pc");
        bridge.Unregister("c1");

        using var cts = new CancellationTokenSource();
        var call = bridge.ExecuteAsync(user, Guid.NewGuid(), "bash", "{}", cts.Token);
        Assert(await WaitUntilAsync(() => bridge.PresenceWaitersForTests(user) == 1), "the call waits for presence");
        cts.Cancel();
        try
        {
            await call;
            Assert(false, "a cancelled presence wait must not return an outcome");
        }
        catch (OperationCanceledException)
        {
        }
        Assert(await WaitUntilAsync(() => bridge.PresenceWaitersForTests(user) == 0), "the cancelled waiter is removed from the set");
        Assert(hub.Sent.IsEmpty, "a cancelled wait never sends the tool call");

        bridge.Register(user, "c2", "pc");
        Assert(bridge.IsOnline(user), "a later registration still works after a cancelled wait");
    }

    // DESKTOP_PRESENCE: одно подключение будит ВСЕ ожидающие вызовы, а регистрация сразу после начала
    // ожидания не теряется (проверка активного устройства и подписка идут под одним lock с Register).
    private static async Task WaitersWakeAsync()
    {
        var hub = new RecordingHubContext();
        var bridge = new DeviceToolBridge(hub, NullLogger<DeviceToolBridge>.Instance);
        var user = Guid.NewGuid();

        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(10));
        var calls = Enumerable.Range(0, 3)
            .Select(_ => bridge.ExecuteAsync(user, Guid.NewGuid(), "bash", "{}", timeout.Token))
            .ToArray();
        Assert(await WaitUntilAsync(() => bridge.PresenceWaitersForTests(user) == 3), "all three calls wait for the PC");

        bridge.Register(user, "c1", "pc");
        Assert(await WaitUntilAsync(() => hub.Sent.Count(s => s.Method == HubEvents.ExecuteTool) == 3),
            "one registration wakes every waiting call");
        foreach (var callId in hub.Sent.Where(s => s.Method == HubEvents.ExecuteTool).Select(s => (Guid)s.Args[0]!))
            Assert(bridge.Complete("c1", callId, "ok", false), "result accepted");
        foreach (var call in calls)
            Assert((await call).Output == "ok", "every waiting call proceeds after the single registration");
    }

    private static async Task<Guid> WaitForToolCallAsync(RecordingHubContext hub, string message)
    {
        Assert(await WaitUntilAsync(() => hub.Sent.Any(s => s.Method == HubEvents.ExecuteTool)), message);
        return (Guid)hub.Sent.First(s => s.Method == HubEvents.ExecuteTool).Args[0]!;
    }

    private static async Task<bool> WaitUntilAsync(Func<bool> condition, int timeoutMs = 5000)
    {
        var deadline = Environment.TickCount64 + timeoutMs;
        while (!condition())
        {
            if (Environment.TickCount64 > deadline)
                return false;
            await Task.Delay(10);
        }
        return true;
    }
}
