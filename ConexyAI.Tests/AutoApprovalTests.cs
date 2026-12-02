using ConexyAI.Contract;
using ConexyAI.DbContext;
using ConexyAI.Entity;
using ConexyAI.Repository;
using ConexyAI.Service;
using ConexyAI.Service.Device;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Storage;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging.Abstractions;

// AUTO_APPROVAL: добавлено 2026-12-02 — при включённом «разрешить всё» подтверждение с ПК
// («Жду вашего подтверждения…») появляться не должно: раньше статус ожидания отправлялся ДО проверки
// флага, короткий путь одобрял команду, а плашка ожидания оставалась в чате до конца хода.
// Чувствительные действия («важное действие») авто-подтверждением не покрываются — у них остаётся
// и плашка ожидания, и карточка.
internal static class AutoApprovalTests
{
    [System.Runtime.CompilerServices.ModuleInitializer]
    internal static void Register()
    {
        TestRegistry.Add("auto-approval: device approval answers at once, without the waiting status or a card", DeviceAutoApprovedAsync);
        TestRegistry.Add("auto-approval: a sensitive device action still waits and shows its card", DeviceSensitiveStillWaitsAsync);
        TestRegistry.Add("auto-approval: off keeps the waiting card, and turning it on replaces the stale waiting status", DeviceWaitingThenAutoApprovedAsync);
        TestRegistry.Add("auto-approval: switched on between the check and the wait — no card, the waiting status is replaced", RaceWhenAutoApprovalTurnsOnAsync);
        TestRegistry.Add("auto-approval: the pending-action service creates no card for an ordinary approved request", PendingActionServiceSkipsCardAsync);
    }

    // ПК спрашивает подтверждение при включённом «разрешить всё»: ответ приходит сразу, а плашки
    // «Жду вашего подтверждения…» и карточки нет вообще — ни сейчас, ни позже из фонового ожидания.
    private static async Task DeviceAutoApprovedAsync()
    {
        await using var h = await Harness.CreateAsync();
        h.Pending.SetTaskAutoApproval(h.TaskId, true);

        var requestId = Guid.NewGuid();
        var accepted = await h.Remote.RequestApprovalAsync(
            h.User, "pc", requestId, h.TaskId, "Bash", "npm test", @"C:\work", false, CancellationToken.None);

        Assert(accepted, "a registered device of the task owner is accepted");
        var results = h.Hub.Sent.Where(s => s.Method == HubEvents.DeviceApprovalResult).ToArray();
        Assert(results.Length == 1, $"the device is answered at once, got {results.Length} result(s)");
        Assert((Guid)results[0].Args[0]! == requestId, "the result belongs to this request");
        Assert((bool)results[0].Args[1]!, "the command is auto-approved");

        Assert(!StatusLabels(h.Hub).Any(l => l.Contains("Жду")),
            "the waiting status must never be sent for an auto-approved command");
        Assert(StatusLabels(h.Hub).LastOrDefault()?.Contains(DeviceRemoteInteractionService.AutoApprovedStatus) == true,
            "a neutral status tells the user the command is running");
        Assert(!h.Hub.Sent.Any(s => s.Method == HubEvents.OnPendingActionCreated), "no confirmation card is created");

        // Фонового ожидания здесь нет; если бы оно было, карточка появилась бы следом. Ждём и проверяем.
        await Task.Delay(150);
        Assert(!h.Hub.Sent.Any(s => s.Method == HubEvents.OnPendingActionCreated), "no card appears afterwards either");
        Assert(await h.PendingActionCountAsync() == 0, "no pending-action row is persisted");
    }

    // «Разрешить всё» не отменяет проверку для чувствительных действий: карточка и плашка ожидания
    // остаются, автоматического решения нет.
    private static async Task DeviceSensitiveStillWaitsAsync()
    {
        await using var h = await Harness.CreateAsync();
        h.Pending.SetTaskAutoApproval(h.TaskId, true);

        var accepted = await h.Remote.RequestApprovalAsync(
            h.User, "pc", Guid.NewGuid(), h.TaskId, "Отправка письма", "кому-то@example.com", "Почта", true, CancellationToken.None);

        Assert(accepted, "a registered device of the task owner is accepted");
        Assert(await WaitUntilAsync(() => h.Hub.Sent.Any(s => s.Method == HubEvents.OnPendingActionCreated)),
            "a sensitive action still gets its confirmation card");
        Assert(StatusLabels(h.Hub).Any(l => l.Contains(DeviceRemoteInteractionService.SensitiveWaitingStatus)),
            "the sensitive waiting status is shown");
        Assert(!h.Hub.Sent.Any(s => s.Method == HubEvents.DeviceApprovalResult),
            "a sensitive action is never auto-approved");
        Assert(await h.PendingActionCountAsync() == 1, "the pending-action row is created for a sensitive request");

        var card = (PendingActionEvent)h.Hub.Sent.First(s => s.Method == HubEvents.OnPendingActionCreated).Args[0]!;
        Assert(await h.Pending.ConfirmActionAsync(card.ActionId, h.User, true, false, CancellationToken.None),
            "the user's decision is applied");
        Assert(await WaitUntilAsync(() => h.Hub.Sent.Any(s => s.Method == HubEvents.DeviceApprovalResult)),
            "the device gets the decision");
        Assert((bool)h.Hub.Sent.First(s => s.Method == HubEvents.DeviceApprovalResult).Args[1]!,
            "the sensitive action runs after the user approves it");
        Assert(!StatusLabels(h.Hub).Any(l => l.Contains(DeviceRemoteInteractionService.AutoApprovedStatus)),
            "the sensitive path keeps the waiting semantics and never reports auto-approval");
    }

    // Сначала обычное ожидание (статус «Жду…» + карточка), затем «разрешить всё»: следующее
    // подтверждение отвечает сразу и заменяет оставшийся статус ожидания нейтральным.
    private static async Task DeviceWaitingThenAutoApprovedAsync()
    {
        await using var h = await Harness.CreateAsync();

        var firstId = Guid.NewGuid();
        Assert(await h.Remote.RequestApprovalAsync(
                h.User, "pc", firstId, h.TaskId, "Bash", "npm install", @"C:\work", false, CancellationToken.None),
            "the first device request is accepted");
        Assert(await WaitUntilAsync(() => h.Hub.Sent.Any(s => s.Method == HubEvents.OnPendingActionCreated)),
            "the first command shows the confirmation card");
        Assert(StatusLabels(h.Hub).Any(l => l.Contains(DeviceRemoteInteractionService.WaitingStatus)),
            "the first command shows the waiting status");

        var firstCard = (PendingActionEvent)h.Hub.Sent.First(s => s.Method == HubEvents.OnPendingActionCreated).Args[0]!;
        Assert(await h.Pending.ConfirmActionAsync(firstCard.ActionId, h.User, true, false, CancellationToken.None),
            "the first card is confirmed");
        Assert(await WaitUntilAsync(() => h.Hub.Sent.Any(s => s.Method == HubEvents.DeviceApprovalResult)),
            "the first command runs after the decision");

        // Пользователь включил автоподтверждение на этом ходу.
        h.Pending.SetTaskAutoApproval(h.TaskId, true);
        var secondId = Guid.NewGuid();
        Assert(await h.Remote.RequestApprovalAsync(
                h.User, "pc", secondId, h.TaskId, "Bash", "npm run build", @"C:\work", false, CancellationToken.None),
            "the second device request is accepted");

        Assert(h.Hub.Sent.Count(s => s.Method == HubEvents.OnPendingActionCreated) == 1,
            "the second, auto-approved command creates no new card");
        var secondResult = h.Hub.Sent.Where(s => s.Method == HubEvents.DeviceApprovalResult)
            .FirstOrDefault(r => (Guid)r.Args[0]! == secondId);
        Assert(secondResult.Args is not null && (bool)secondResult.Args[1]!, "the second command is answered with `approved` at once");

        var latestStatus = StatusLabels(h.Hub).Last();
        Assert(latestStatus.Contains(DeviceRemoteInteractionService.AutoApprovedStatus),
            $"the stale waiting status is replaced by the neutral one, got '{latestStatus}'");
        Assert(!latestStatus.Contains("Жду"), "the newest status is not a waiting one");
        Assert(await h.PendingActionCountAsync() == 1, "only the first (manual) confirmation has a pending-action row");
    }

    // Гонка: «разрешить всё» включили ровно между проверкой при входе (флаг ещё выключен) и фоновым
    // ожиданием. Второй проверки достаточно, чтобы карточка не открылась, а плашка ожидания была заменена.
    private static async Task RaceWhenAutoApprovalTurnsOnAsync()
    {
        var pending = new FlagFlipsPending();
        await using var h = await Harness.CreateAsync(pending);

        Assert(await h.Remote.RequestApprovalAsync(
                h.User, "pc", Guid.NewGuid(), h.TaskId, "Bash", "npm test", @"C:\work", false, CancellationToken.None),
            "the request is accepted");
        Assert(await WaitUntilAsync(() => h.Hub.Sent.Any(s => s.Method == HubEvents.DeviceApprovalResult)),
            "the race still answers the device");
        Assert((bool)h.Hub.Sent.First(s => s.Method == HubEvents.DeviceApprovalResult).Args[1]!,
            "the command is approved once allow-all is on");
        Assert(!pending.WaitCalled, "no waiting card is opened once allow-all is on");
        Assert(!h.Hub.Sent.Any(s => s.Method == HubEvents.OnPendingActionCreated), "no card is created");

        var labels = StatusLabels(h.Hub);
        Assert(labels.Any(l => l.Contains(DeviceRemoteInteractionService.WaitingStatus)),
            "the first check still shows a waiting status");
        Assert(labels.Last().Contains(DeviceRemoteInteractionService.AutoApprovedStatus) && !labels.Last().Contains("Жду"),
            $"the background re-check replaces the waiting status, got '{labels.Last()}'");
    }

    // Жёсткая гарантия сервиса: при включённом «разрешить всё» обычный запрос не пишет строку в БД
    // и не рассылает карточку; чувствительный (isDangerous) — по-прежнему ждёт решения человека.
    private static async Task PendingActionServiceSkipsCardAsync()
    {
        await using var h = await Harness.CreateAsync();
        h.Pending.SetTaskAutoApproval(h.TaskId, true);

        var approved = await h.Pending.WaitForDecisionAsync(
            Guid.NewGuid(), h.User, h.ChatId, h.TaskId, "echo hi", @"C:\work", false, CancellationToken.None);
        Assert(approved, "an ordinary request is approved at once");
        Assert(!h.Hub.Sent.Any(s => s.Method == HubEvents.OnPendingActionCreated),
            "no card is broadcast for an auto-approved request");
        Assert(await h.PendingActionCountAsync() == 0, "no pending-action row is created for an auto-approved request");

        var sensitive = h.Pending.WaitForDecisionAsync(
            Guid.NewGuid(), h.User, h.ChatId, h.TaskId, "send mail", "Почта", true, CancellationToken.None);
        Assert(await WaitUntilAsync(() => h.Hub.Sent.Any(s => s.Method == HubEvents.OnPendingActionCreated)),
            "a sensitive request still waits for the user");
        Assert(!sensitive.IsCompleted, "a sensitive request is not auto-approved");
        Assert(await h.PendingActionCountAsync() == 1, "only the sensitive request has a pending-action row");

        var card = (PendingActionEvent)h.Hub.Sent.First(s => s.Method == HubEvents.OnPendingActionCreated).Args[0]!;
        Assert(await h.Pending.ConfirmActionAsync(card.ActionId, h.User, false, false, CancellationToken.None),
            "the user's refusal is applied");
        Assert(!await sensitive, "the sensitive request follows the user's refusal");
    }

    private static void Assert(bool condition, string message) => TestRegistry.Assert(condition, message);

    private static string[] StatusLabels(RecordingHubContext hub) =>
        hub.Sent
            .Where(s => s.Method == HubEvents.OnAgentStatus && s.Args.Length > 0)
            .Select(s => s.Args[0]?.ToString() ?? string.Empty)
            .ToArray();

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

    /// <summary>
    /// Заглушка канала подтверждений для гонки: первая проверка «разрешить всё» (в начале запроса)
    /// отвечает «выключено», все следующие (фоновые) — «включено». Ожидание при этом не требуется.
    /// </summary>
    private sealed class FlagFlipsPending : IPendingActionService
    {
        private int _checks;

        public bool WaitCalled { get; private set; }

        public Task<bool> WaitForDecisionAsync(Guid actionId, Guid userId, Guid chatId, Guid taskId, string command,
            string workingDirectory, bool isDangerous, CancellationToken ct, string? description = null)
        {
            WaitCalled = true;
            return Task.FromResult(false);
        }

        public Task<bool> ConfirmActionAsync(Guid actionId, Guid userId, bool approved, bool approveAll, CancellationToken ct) =>
            Task.FromResult(false);

        public bool IsTaskAutoApproved(Guid taskId) => Interlocked.Increment(ref _checks) > 1;

        public void SetTaskAutoApproval(Guid taskId, bool enabled) { }

        public int CancelChat(Guid chatId) => 0;

        public int CancelTask(Guid taskId) => 0;
    }

    /// <summary>Сервер, подтверждение устройства и настоящий сервис ожиданий поверх in-memory БД.</summary>
    private sealed class Harness : IAsyncDisposable
    {
        private readonly ServiceProvider _provider;

        public RecordingHubContext Hub { get; }
        public IPendingActionService Pending { get; }
        public DeviceRemoteInteractionService Remote { get; }
        public Guid User { get; }
        public Guid TaskId { get; }
        public Guid ChatId { get; }

        private Harness(ServiceProvider provider, RecordingHubContext hub, IPendingActionService pending,
            DeviceRemoteInteractionService remote, Guid user, Guid taskId, Guid chatId)
        {
            _provider = provider;
            Hub = hub;
            Pending = pending;
            Remote = remote;
            User = user;
            TaskId = taskId;
            ChatId = chatId;
        }

        public static async Task<Harness> CreateAsync(IPendingActionService? pendingOverride = null)
        {
            var services = new ServiceCollection();
            // Один InMemoryDatabaseRoot на весь harness: иначе lambda AddDbContext выполняется на каждый
            // scope и создаёт НОВУЮ базу — засеянная задача не видна сервису подтверждений.
            var databaseRoot = new InMemoryDatabaseRoot();
            var databaseName = "auto_approval_" + Guid.NewGuid().ToString("N");
            services.AddDbContext<DbConexy>(o => o.UseTestDatabase(databaseName, databaseRoot));
            services.AddScoped<IConexyRepository, ConexyRepository>();
            services.AddScoped<IPendingActionRepository, PendingActionRepository>();
            var provider = services.BuildServiceProvider();

            var user = Guid.NewGuid();
            var taskId = Guid.NewGuid();
            var chatId = Guid.NewGuid();
            await using (var scope = provider.CreateAsyncScope())
            {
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
            }

            var hub = new RecordingHubContext();
            var bridge = new DeviceToolBridge(hub, NullLogger<DeviceToolBridge>.Instance);
            bridge.Register(user, "pc", "pc");
            var scopeFactory = provider.GetRequiredService<IServiceScopeFactory>();
            var pending = pendingOverride
                          ?? new PendingActionService(scopeFactory, hub, NullLogger<PendingActionService>.Instance);
            var remote = new DeviceRemoteInteractionService(
                bridge, pending, scopeFactory, hub, NullLogger<DeviceRemoteInteractionService>.Instance);
            return new Harness(provider, hub, pending, remote, user, taskId, chatId);
        }

        public async Task<int> PendingActionCountAsync()
        {
            await using var scope = _provider.CreateAsyncScope();
            var db = scope.ServiceProvider.GetRequiredService<DbConexy>();
            return await db.PendingActions.AsNoTracking().CountAsync();
        }

        public async ValueTask DisposeAsync() => await _provider.DisposeAsync();
    }
}
