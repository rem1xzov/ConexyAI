using System.Runtime.CompilerServices;
using ConexyAI.Contract;
using ConexyAI.DbContext;
using ConexyAI.Desktop;
using ConexyAI.Entity;
using ConexyAI.Repository;
using ConexyAI.Service;
using ConexyAI.Service.Device;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Storage;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging.Abstractions;

// APPROVAL_CANCEL: добавлено 2026-12-02 — баг со «застрявшим» значком подтверждения на круге-компаньоне.
// Удаление чата останавливало только токен генерации, а ожидание подтверждения висит на TCS с
// CancellationToken.None; на ПК до 5-минутного таймаута не закрывалась область ApprovalBadge.Enter(),
// файл approvals.pending оставался > 0. Теперь CancelChat/CancelTask завершают ожидание результатом
// false → устройство получает DeviceApprovalResult(false) и значок гаснет.
internal static class ApprovalCancellationTests
{
    [ModuleInitializer]
    internal static void Register()
    {
        TestRegistry.Add(
            "approvals: deleting a chat cancels only its confirmations and answers the device with false",
            DeleteChatCancelsOnlyItsChatAsync);
        TestRegistry.Add(
            "approvals: stopping a task cancels only that task's confirmations",
            CancelTaskIsTaskScopedAsync);
        TestRegistry.Add(
            "approvals: delete-chat and stop-generation call the cancellation API",
            WiringGuardAsync);
        TestRegistry.Add(
            "approvals: bubble click acknowledges both badge files and a new approval rewrites the counter",
            BubbleClickAcknowledgesBadgesAsync);
    }

    private static void Assert(bool condition, string message) => TestRegistry.Assert(condition, message);

    /// <summary>
    /// Главный сценарий бага: два чата ждут подтверждения (оба — задачи с ПК). Удаление первого чата
    /// отменяет ровно его ожидание, устройство получает DeviceApprovalResult(false) (по нему на ПК
    /// освобождается ApprovalBadge.Enter и гаснет значок), а второй чат продолжает ждать решения.
    /// </summary>
    private static async Task DeleteChatCancelsOnlyItsChatAsync()
    {
        await using var h = await Harness.CreateAsync();
        var (task1, chat1) = (h.First.TaskId, h.First.ChatId);
        var (task2, chat2) = (h.Second.TaskId, h.Second.ChatId);

        var request1 = Guid.NewGuid();
        var request2 = Guid.NewGuid();
        Assert(await h.Remote.RequestApprovalAsync(
                h.User, "pc", request1, task1, "Bash", "npm test", @"C:\work", false, CancellationToken.None),
            "the first device request is accepted");
        Assert(await WaitUntilAsync(() => CardFor(h.Hub, request1) is not null),
            "the first confirmation card is shown");

        Assert(await h.Remote.RequestApprovalAsync(
                h.User, "pc", request2, task2, "Bash", "npm run build", @"C:\work", false, CancellationToken.None),
            "the second device request is accepted");
        Assert(await WaitUntilAsync(() => CardFor(h.Hub, request2) is not null),
            "the second confirmation card is shown");

        // «Разрешить всё» для другого хода не должно сбрасываться отменой чужого чата.
        h.Pending.SetTaskAutoApproval(task2, true);

        Assert(h.Pending.CancelChat(chat1) == 1, "exactly one waiter belongs to the deleted chat");
        Assert(h.Pending.CancelChat(chat1) == 0, "the cancellation is idempotent");

        Assert(await WaitUntilAsync(() => DeviceResultFor(h.Hub, request1) is not null),
            "the device is answered for the deleted chat's request");
        var result1 = DeviceResultFor(h.Hub, request1)!.Value;
        Assert(!(bool)result1.Args[1]!, "the deleted chat's approval resolves to false (the badge scope is disposed)");
        Assert(DeviceResultFor(h.Hub, request2) is null, "the other chat's device request is still unanswered");

        // Второй чат жив: его карточку всё ещё можно подтвердить, и ожидание завершается штатно.
        Assert(await h.Pending.ConfirmActionAsync(request2, h.User, true, false, CancellationToken.None),
            "the other chat's confirmation can still be resolved");
        Assert(await WaitUntilAsync(() => DeviceResultFor(h.Hub, request2) is not null), "the second device request is answered");
        Assert((bool)DeviceResultFor(h.Hub, request2)!.Value.Args[1]!, "the other chat's approval is applied");

        Assert(await WaitForStatusAsync(h, request1, PendingActionStatus.Cancelled) == PendingActionStatus.Cancelled,
            "the deleted chat's pending-action row is marked Cancelled");
        Assert(await h.StatusAsync(request2) == PendingActionStatus.Approved,
            "the other chat's pending-action row keeps its real decision");
        Assert(h.Pending.IsTaskAutoApproved(task2), "cancelling another chat must not clear the allow-all flag");
        Assert(!h.Pending.IsTaskAutoApproved(task1), "cancelling a chat must not turn allow-all on by itself");
        Assert(h.Pending.CancelTask(task1) == 0, "nothing is left waiting for the deleted chat's task");
    }

    /// <summary>
    /// «Стоп» на одном ходе не трогает ожидания другого хода. Оба ожидания завершаются результатом
    /// false, а не исключением: иначе вызывающий оставил бы строку «ожидающей» до таймаута.
    /// </summary>
    private static async Task CancelTaskIsTaskScopedAsync()
    {
        await using var h = await Harness.CreateAsync();
        var action1 = Guid.NewGuid();
        var action2 = Guid.NewGuid();

        var waiter1 = h.Pending.WaitForDecisionAsync(
            action1, h.User, h.First.ChatId, h.First.TaskId, "echo one", @"C:\work", false, CancellationToken.None);
        var waiter2 = h.Pending.WaitForDecisionAsync(
            action2, h.User, h.Second.ChatId, h.Second.TaskId, "echo two", @"C:\work", false, CancellationToken.None);
        Assert(await WaitUntilAsync(() => h.Hub.Sent.Count(s => s.Method == HubEvents.OnPendingActionCreated) >= 2),
            "both confirmation cards are shown");

        Assert(h.Pending.CancelTask(h.First.TaskId) == 1, "exactly one waiter belongs to the stopped task");
        Assert(!await waiter1.WaitAsync(TimeSpan.FromSeconds(5)), "the stopped task's confirmation resolves to false");
        Assert(!waiter2.IsCompleted, "the other task's confirmation keeps waiting");
        Assert(await WaitForStatusAsync(h, action1, PendingActionStatus.Cancelled) == PendingActionStatus.Cancelled,
            "the stopped task's row is marked Cancelled");
        Assert(await h.StatusAsync(action2) == PendingActionStatus.Pending, "the other task's row is untouched");

        Assert(h.Pending.CancelTask(Guid.NewGuid()) == 0, "an unknown task cancels nothing");
        Assert(h.Pending.CancelTask(h.Second.TaskId) == 1, "the second task can be cancelled on its own");
        Assert(!await waiter2.WaitAsync(TimeSpan.FromSeconds(5)), "the second confirmation resolves to false as well");
        Assert(await WaitForStatusAsync(h, action2, PendingActionStatus.Cancelled) == PendingActionStatus.Cancelled,
            "the second row is marked Cancelled");
    }

    /// <summary>
    /// Проводка на уровне API: удаление чата снимает подтверждения в обеих ветках (инкогнито и обычной),
    /// «стоп» хода снимает подтверждения задачи до возврата "stopping"/"cancelled", включая ветку
    /// очереди устройства. Источники читаем текстом: полный контейнер контроллера/хаба для этого тяжёл.
    /// </summary>
    private static Task WiringGuardAsync()
    {
        var root = RepoRoot();
        var controller = File.ReadAllText(Path.Combine(root, "ConexyAI", "Controller", "ConexyController.cs"));
        var deleteChat = Slice(controller, "public async Task<IActionResult> DeleteChat", "// CHAT_RENAME");
        Assert(Count(deleteChat, "_pendingActions.CancelChat(chatId)") == 2,
            "both the incognito and the recorded delete path must cancel pending confirmations");
        Assert(deleteChat.IndexOf("_pendingActions.CancelChat(chatId)", StringComparison.Ordinal)
               < deleteChat.IndexOf("_conversation.DeleteChatAsync", StringComparison.Ordinal),
            "the cancellation is wired before the history rows are deleted");
        Assert(controller.Contains("IPendingActionService pendingActions", StringComparison.Ordinal),
            "the controller takes IPendingActionService so the calls compile");

        var hub = File.ReadAllText(Path.Combine(root, "ConexyAI", "Hub", "ConexyHub.cs"));
        var stopGeneration = Slice(hub, "public async Task<string> StopGeneration", "// COMMAND_CONFIRM");
        var cancelTask = stopGeneration.IndexOf("_pendingActions.CancelTask(taskId)", StringComparison.Ordinal);
        Assert(cancelTask >= 0, "StopGeneration must cancel the task's pending confirmations");
        Assert(cancelTask < stopGeneration.IndexOf("_deviceQueue.CancelAsync", StringComparison.Ordinal),
            "the cancellation covers the device-queue stop path as well");
        return Task.CompletedTask;
    }

    /// <summary>
    /// Клик по кругу — это подтверждение «увидел». Скрипт круга в отдельном процессе, поэтому проверяем
    /// маркеры скрипта (оба файла снимаются именно в Open-Conexy, а не при перетаскивании/закрытии) и
    /// поведение счётчика: после ручного удаления файла новое подтверждение снова его создаёт.
    /// </summary>
    private static Task BubbleClickAcknowledgesBadgesAsync()
    {
        var bubble = File.ReadAllText(Path.Combine(RepoRoot(), "ConexyAI.Desktop", "Bubble.cs"));
        var clearBadges = Slice(bubble, "function Clear-Badges", "function Open-Conexy");
        Assert(clearBadges.Contains("Remove-Item -LiteralPath $ApprovalFile", StringComparison.Ordinal),
            "the click acknowledgement removes the approval counter file");
        Assert(clearBadges.Contains("Remove-Item -LiteralPath $AttentionFile", StringComparison.Ordinal),
            "the click acknowledgement also removes the attention file");
        var open = Slice(bubble, "function Open-Conexy", "function Close-Conexy");
        Assert(Count(open, "Clear-Badges") >= 3,
            "the acknowledgement runs when the client window is found, signalled or started");
        var close = Slice(bubble, "function Close-Conexy", "$form.Add_MouseDown");
        Assert(!close.Contains("$ApprovalFile", StringComparison.Ordinal)
               && !close.Contains("$AttentionFile", StringComparison.Ordinal),
            "closing the client must not clear the badges (only opening/focusing does)");
        var mouseUp = Slice(bubble, "$form.Add_MouseUp", "# Файлы, брошенные на круг");
        Assert(mouseUp.Contains("Open-Conexy", StringComparison.Ordinal), "the click goes through the open/focus action");
        Assert(!mouseUp.Contains("Clear-Badges", StringComparison.Ordinal)
               && !mouseUp.Contains("Remove-Item", StringComparison.Ordinal),
            "dragging the bubble must not clear the badges");

        // Счётчик, который читает круг: ручное удаление файла (то же, что делает скрипт) скрывает значок,
        // а следующее подтверждение снова пишет файл — то есть «до нового подтверждения», как и ожидается.
        var previousHome = Environment.GetEnvironmentVariable("CONEXY_HOME");
        var home = Path.Combine(Path.GetTempPath(), "conexy-approval-badge-" + Guid.NewGuid().ToString("N"));
        IDisposable? first = null;
        IDisposable? second = null;
        IDisposable? third = null;
        try
        {
            Environment.SetEnvironmentVariable("CONEXY_HOME", home);
            Directory.CreateDirectory(home);
            var file = ApprovalBadge.FilePath;
            Assert(!File.Exists(file), "no badge file before any confirmation");

            first = ApprovalBadge.Enter();
            second = ApprovalBadge.Enter();
            Assert(File.Exists(file) && File.ReadAllText(file).Trim() == "2", "two pending approvals are counted");

            File.Delete(file); // клик по кругу удаляет файл так же, из другого процесса
            Assert(!File.Exists(file), "the click acknowledgement hides the badge");

            third = ApprovalBadge.Enter();
            Assert(File.Exists(file) && File.ReadAllText(file).Trim() == "3",
                "a new approval after the click writes the counter again");

            third.Dispose();
            third = null;
            second.Dispose();
            second = null;
            first.Dispose();
            first = null;
            Assert(!File.Exists(file), "the file disappears once every approval is answered");
        }
        finally
        {
            third?.Dispose();
            second?.Dispose();
            first?.Dispose();
            Environment.SetEnvironmentVariable("CONEXY_HOME", previousHome);
            try { Directory.Delete(home, recursive: true); } catch (IOException) { } catch (UnauthorizedAccessException) { }
        }

        return Task.CompletedTask;
    }

    // ---- helpers ----

    private static PendingActionEvent? CardFor(RecordingHubContext hub, Guid actionId)
    {
        foreach (var sent in hub.Sent)
        {
            if (sent.Method == HubEvents.OnPendingActionCreated
                && sent.Args[0] is PendingActionEvent card && card.ActionId == actionId)
                return card;
        }

        return null;
    }

    private static (string Method, object?[] Args)? DeviceResultFor(RecordingHubContext hub, Guid requestId)
    {
        foreach (var sent in hub.Sent)
        {
            if (sent.Method == HubEvents.DeviceApprovalResult && (Guid)sent.Args[0]! == requestId)
                return (sent.Method, sent.Args);
        }

        return null;
    }

    private static async Task<PendingActionStatus?> WaitForStatusAsync(
        Harness h, Guid actionId, PendingActionStatus expected, int timeoutMs = 5_000)
    {
        var deadline = Environment.TickCount64 + timeoutMs;
        PendingActionStatus? status = null;
        while (Environment.TickCount64 <= deadline)
        {
            status = await h.StatusAsync(actionId);
            if (status == expected)
                return status;
            await Task.Delay(10);
        }

        return status;
    }

    private static async Task<bool> WaitUntilAsync(Func<bool> condition, int timeoutMs = 5_000)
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

    private static int Count(string text, string value)
    {
        var count = 0;
        for (var i = text.IndexOf(value, StringComparison.Ordinal); i >= 0; i = text.IndexOf(value, i + value.Length, StringComparison.Ordinal))
            count++;
        return count;
    }

    /// <summary>Текст метода: от маркера начала до маркера начала следующего метода/секции.</summary>
    private static string Slice(string text, string start, string end)
    {
        var from = text.IndexOf(start, StringComparison.Ordinal);
        Assert(from >= 0, "source marker not found: " + start);
        var to = text.IndexOf(end, from + start.Length, StringComparison.Ordinal);
        return to > from ? text[from..to] : text[from..];
    }

    private static string RepoRoot()
    {
        for (DirectoryInfo? directory = new(AppContext.BaseDirectory); directory is not null; directory = directory.Parent)
        {
            if (File.Exists(Path.Combine(directory.FullName, "ConexyAI.sln")))
                return directory.FullName;
        }

        throw new InvalidOperationException(
            "Cannot find the repository root (ConexyAI.sln) above " + AppContext.BaseDirectory);
    }

    /// <summary>Сервер, устройство и настоящий сервис ожиданий поверх in-memory БД (как в AutoApprovalTests).</summary>
    private sealed class Harness : IAsyncDisposable
    {
        private readonly ServiceProvider _provider;

        public RecordingHubContext Hub { get; }
        public PendingActionService Pending { get; }
        public DeviceRemoteInteractionService Remote { get; }
        public Guid User { get; }
        public (Guid TaskId, Guid ChatId) First { get; }
        public (Guid TaskId, Guid ChatId) Second { get; }

        private Harness(ServiceProvider provider, RecordingHubContext hub, PendingActionService pending,
            DeviceRemoteInteractionService remote, Guid user, (Guid, Guid) first, (Guid, Guid) second)
        {
            _provider = provider;
            Hub = hub;
            Pending = pending;
            Remote = remote;
            User = user;
            First = first;
            Second = second;
        }

        public static async Task<Harness> CreateAsync()
        {
            var services = new ServiceCollection();
            // Один InMemoryDatabaseRoot на harness: иначе каждый scope создаёт НОВУЮ базу и засеянные
            // задачи не видны сервису подтверждений.
            var databaseRoot = new InMemoryDatabaseRoot();
            var databaseName = "approval_cancel_" + Guid.NewGuid().ToString("N");
            services.AddDbContext<DbConexy>(o => o.UseTestDatabase(databaseName, databaseRoot));
            services.AddScoped<IConexyRepository, ConexyRepository>();
            services.AddScoped<IPendingActionRepository, PendingActionRepository>();
            var provider = services.BuildServiceProvider();

            var user = Guid.NewGuid();
            var first = await SeedTaskAsync(provider, user);
            var second = await SeedTaskAsync(provider, user);

            var hub = new RecordingHubContext();
            var bridge = new DeviceToolBridge(hub, NullLogger<DeviceToolBridge>.Instance);
            bridge.Register(user, "pc", "pc");
            var scopeFactory = provider.GetRequiredService<IServiceScopeFactory>();
            var pending = new PendingActionService(scopeFactory, hub, NullLogger<PendingActionService>.Instance);
            var remote = new DeviceRemoteInteractionService(
                bridge, pending, scopeFactory, hub, NullLogger<DeviceRemoteInteractionService>.Instance);
            return new Harness(provider, hub, pending, remote, user, first, second);
        }

        private static async Task<(Guid TaskId, Guid ChatId)> SeedTaskAsync(ServiceProvider provider, Guid user)
        {
            var taskId = Guid.NewGuid();
            var chatId = Guid.NewGuid();
            await using var scope = provider.CreateAsyncScope();
            var db = scope.ServiceProvider.GetRequiredService<DbConexy>();
            db.Conexy.Add(new ConexyEntity
            {
                Id = taskId,
                ChatId = chatId,
                UserId = user,
                Model = "conexy-coder",
                Prompt = "p",
                Status = ConexyStatus.Running,
            });
            await db.SaveChangesAsync();
            return (taskId, chatId);
        }

        public async Task<PendingActionStatus?> StatusAsync(Guid actionId)
        {
            await using var scope = _provider.CreateAsyncScope();
            var db = scope.ServiceProvider.GetRequiredService<DbConexy>();
            var entity = await db.PendingActions.AsNoTracking().FirstOrDefaultAsync(a => a.Id == actionId);
            return entity?.Status;
        }

        public async ValueTask DisposeAsync() => await _provider.DisposeAsync();
    }
}
