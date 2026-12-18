using System.Runtime.CompilerServices;
using ConexyAI.Contract;
using ConexyAI.DbContext;
using ConexyAI.Entity;
using ConexyAI.Hub;
using ConexyAI.Model;
using ConexyAI.Repository;
using ConexyAI.Service;
using ConexyAI.Service.Web;
using Microsoft.AspNetCore.SignalR;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Diagnostics;
using Microsoft.EntityFrameworkCore.Storage;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging.Abstractions;

internal static class WorkerTurnCommitTests
{
    [ModuleInitializer]
    internal static void Register()
    {
        TestRegistry.Add("worker commit: history precedes task status and SignalR",
            () => VerifyAsync(false, false));
        TestRegistry.Add("worker commit: history failure preserves generated answer but emits no success",
            () => VerifyAsync(true, false));
        TestRegistry.Add("worker commit: disconnected client cannot undo incognito success or expose the answer",
            () => VerifyAsync(false, true));
    }

    private const string Answer = "Проверка завершена.";
    private static readonly TimeSpan Limit = TimeSpan.FromSeconds(10);

    private static async Task VerifyAsync(bool failHistory, bool incognito)
    {
        var job = new ConexyJob(Guid.NewGuid(), Guid.NewGuid(), Guid.NewGuid(), ConexyModelType.ConexyV1Flash,
            "Привет", Incognito: incognito);
        var name = Guid.NewGuid().ToString();
        var root = new InMemoryDatabaseRoot();
        var pause = new PauseAssistantSave(failHistory);
        var services = new ServiceCollection();
        services.AddLogging();
        services.AddDbContext<DbConexy>(o => o.UseTestDatabase(name, root).AddInterceptors(pause));
        services.AddScoped<IConexyRepository, ConexyRepository>();
        services.AddScoped<IUserRepository, UserRepository>();
        services.AddScoped<IChatHistoryRepository, ChatHistoryRepository>();
        services.AddScoped<IConversationService, ConversationService>();
        services.AddSingleton<IIncognitoChatStore, IncognitoChatStore>();
        services.AddSingleton<IUserMemoryService>(new RecordingMemoryService());
        services.AddSingleton<ISubscriptionService>(new FakeSubscriptionService());
        services.AddSingleton<IConexyAgentRunner>(new NoWorkerRunner());
        services.AddSingleton<IConexyLlmClient>(new TurnAnswerTests.TurnScriptLlm((null, Answer)));
        services.AddSingleton<IWebSearchService>(new NoWeb());
        services.AddSingleton<IWebPageFetcher>(new NoWeb());
        await using var di = services.BuildServiceProvider();
        using var observer = di.CreateScope();
        var db = observer.ServiceProvider.GetRequiredService<DbConexy>();
        var memory = di.GetRequiredService<IIncognitoChatStore>();
        var hub = new TerminalHub(disconnect: incognito);
        var queue = new ConexyQueue();
        var guard = new ConexyQueueGuard(queue, NullLogger<ConexyQueueGuard>.Instance);
        var scopes = di.GetRequiredService<IServiceScopeFactory>();
        using var worker = new ConexyBackgroundWorker(queue, guard,
            new ConexyCancellationRegistry(NullLogger<ConexyCancellationRegistry>.Instance),
            new ConexyTodoService(hub, NullLogger<ConexyTodoService>.Instance),
            new PendingActionService(scopes, hub, NullLogger<PendingActionService>.Instance),
            scopes, hub, null!, NullLogger<ConexyBackgroundWorker>.Instance);

        await worker.StartAsync(default);
        try
        {
            db.Users.Add(new User { Id = job.UserId, Email = "check@example.invalid", EmailConfirmed = true });
            db.Conexy.Add(new ConexyEntity { Id = job.TaskId, ChatId = job.ChatId, UserId = job.UserId,
                Model = "ConexyV1-flash", Prompt = incognito ? "(incognito)" : job.Prompt });
            await db.SaveChangesAsync();
            await queue.EnqueueAsync(job);
            if (!incognito)
            {
                await pause.Entered.Task.WaitAsync(Limit);
                TestRegistry.Assert((await db.Conexy.AsNoTracking().SingleAsync()).Status == ConexyStatus.Running,
                    "GET task must still report Running before the assistant row is committed");
                TestRegistry.Assert(!hub.Terminal.Task.IsCompleted, "no terminal notification before history is written");
                pause.Release.TrySetResult();
            }
            var terminal = await hub.Terminal.Task.WaitAsync(Limit);
            TestRegistry.Assert(terminal == (failHistory ? HubEvents.OnError : HubEvents.OnCompleted),
                "SignalR terminal event must agree with persistence");
        }
        finally
        {
            pause.Release.TrySetResult();
            await worker.StopAsync(default).WaitAsync(Limit);
        }

        var row = await db.Conexy.AsNoTracking().SingleAsync();
        var messages = await db.ChatMessages.AsNoTracking().Where(m => m.UserId == job.UserId && m.ChatId == job.ChatId)
            .OrderBy(m => m.CreatedAt).ToListAsync();
        if (failHistory)
        {
            TestRegistry.Assert(row.Status == ConexyStatus.Failed && row.Result?.Contains(Answer) == true,
                "generated answer still recoverable on owner's task, not reported as successful");
            TestRegistry.Assert(hub.CompletedCount == 0, "a missing answer in history must never yield a success event");
        }
        else
        {
            TestRegistry.Assert(row.Status == ConexyStatus.Completed && hub.CompletedCount == 1 && hub.ErrorCount == 0,
                "a throwing SignalR transport cannot turn committed success into failure");
            TestRegistry.Assert(incognito
                ? messages.Count == 0 && row.Result == "(incognito)" && memory.GetMessages(job.ChatId, job.UserId).Any(m => m.Content == Answer)
                : row.Result == Answer && messages.Count == 2 && messages[1].Role == "assistant" && messages[1].Content == Answer,
                "correct final task and transcript for this privacy mode");
        }
    }

    private sealed class PauseAssistantSave(bool fail) : SaveChangesInterceptor
    {
        internal readonly TaskCompletionSource Entered = new(TaskCreationOptions.RunContinuationsAsynchronously);
        internal readonly TaskCompletionSource Release = new(TaskCreationOptions.RunContinuationsAsynchronously);

        public override async ValueTask<InterceptionResult<int>> SavingChangesAsync(DbContextEventData eventData,
            InterceptionResult<int> result, CancellationToken ct = default)
        {
            if (eventData.Context!.ChangeTracker.Entries<ConexyChatMessageEntity>()
                    .Any(e => e.State == EntityState.Added && e.Entity.Role == "assistant"))
            {
                Entered.TrySetResult();
                await Release.Task.WaitAsync(Limit);
                if (fail) throw new InvalidOperationException("simulated failure to commit assistant row");
            }
            return result;
        }
    }

    private sealed class TerminalHub(bool disconnect) : IHubContext<ConexyHub>, IHubClients, IClientProxy
    {
        internal readonly TaskCompletionSource<string> Terminal = new(TaskCreationOptions.RunContinuationsAsynchronously);
        internal int CompletedCount, ErrorCount;
        public Task SendCoreAsync(string method, object?[] args, CancellationToken ct = default)
        {
            if (method == HubEvents.OnError) { Interlocked.Increment(ref ErrorCount); Terminal.TrySetResult(method); }
            if (method == HubEvents.OnCompleted)
            {
                Interlocked.Increment(ref CompletedCount);
                Terminal.TrySetResult(method);
                if (disconnect) return Task.FromException(new IOException("disconnected test client"));
            }
            return Task.CompletedTask;
        }
        public IHubClients Clients => this;
        public IGroupManager Groups { get; } = new FakeGroupManager();
        public IClientProxy All => this;
        public IClientProxy AllExcept(IReadOnlyList<string> ids) => this;
        public IClientProxy Client(string id) => this;
        IClientProxy IHubClients<IClientProxy>.Clients(IReadOnlyList<string> ids) => this;
        public IClientProxy Group(string id) => this;
        public IClientProxy GroupExcept(string group, IReadOnlyList<string> ids) => this;
        IClientProxy IHubClients<IClientProxy>.Groups(IReadOnlyList<string> ids) => this;
        public IClientProxy User(string id) => this;
        public IClientProxy Users(IReadOnlyList<string> ids) => this;
    }

    private sealed class NoWeb : IWebSearchService, IWebPageFetcher
    {
        public Task<WebSearchResult> SearchAsync(string query, CancellationToken ct = default) => throw new NotSupportedException();
        public Task<WebPageFetchResult> FetchAsync(string url, int? limit, CancellationToken ct = default) => throw new NotSupportedException();
    }
}
