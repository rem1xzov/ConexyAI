using System.Runtime.CompilerServices;
using ConexyAI.Configuration;
using ConexyAI.Contract;
using ConexyAI.DbContext;
using ConexyAI.Entity;
using ConexyAI.Model;
using ConexyAI.Repository;
using ConexyAI.Service;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Diagnostics;
using Microsoft.EntityFrameworkCore.Storage;
using Microsoft.Extensions.DependencyInjection;
using Npgsql;

// TIER_GO / COWORK_BUDGET: добавлено 2026-09-26
/// <summary>
/// Правила тарифов: промежуточный Go, отдельный бюджет Cowork, запрет Cowork на бесплатном тарифе и
/// главное — тариф пользователя должен реально доезжать до счётчика лимитов.
/// </summary>
internal static class SubscriptionTests
{
    private const int K = 1_000;

    [ModuleInitializer]
    internal static void Register()
    {
        TestRegistry.Add("subs TIER_SYNC: the counter follows the user's tier, its limits and windows", TierSyncAsync);
        TestRegistry.Add("subs COWORK: paid plans only, counted in requests", CoworkAsync);
        TestRegistry.Add("subs DAILY: the daily agent cap stops a single-day burn, purchased tokens bypass it", AgentDailyCapAsync);
        TestRegistry.Add("subs ADMIN: admins are unlimited but their usage is tracked", AdminAsync);
        TestRegistry.Add("subs BUDGET_UNITS: GetRunBudgetAsync names the unit of every pool", RunBudgetUnitsAsync);
        TestRegistry.Add("subs COWORK_ADMISSION: one admitted run charges exactly one request", CoworkAdmissionAsync);
        TestRegistry.Add("subs COWORK_ADMISSION: request-mode Cowork never spends purchased tokens", CoworkRequestModeKeepsTopUpAsync);
        TestRegistry.Add("subs COWORK_ADMISSION: legacy token Cowork keeps its own budget and reason", CoworkLegacyTokenAdmissionAsync);
        TestRegistry.Add("subs BILLING: cache hits are cheap and output is priced up (weighted tokens)", BillingAsync);
        TestRegistry.Add("subs LIMIT_RESET: Pro+ resets every pool once, others cannot", LimitResetAsync);
        // SEC_RESET_ATOMIC: одноразовое право на сброс гасится условным UPDATE ДО сброса счётчиков,
        // поэтому «проигравший» параллельный запрос не может обнулить лимиты без права.
        TestRegistry.Add(
            "subs LIMIT_RESET: the paid reset is consumed before counters are cleared",
            ResetConsumedBeforeCountersAsync);
        // Настоящая параллельность проверяется только на реляционном провайдере (InMemory не умеет
        // ExecuteUpdate), поэтому тест пропускается, когда Postgres из docker-compose недоступен.
        TestRegistry.Add(
            "subs LIMIT_RESET_ATOMIC: parallel resets on Postgres consume the paid reset exactly once",
            PostgresParallelResetAsync,
            PostgresSkipReason);
        // LIMIT_ATOMIC: счётчик меняется атомарной UPDATE вместо read-modify-write под процессным локом.
        TestRegistry.Add("subs LIMIT_ATOMIC: the request charge stops exactly at the pool limit", RequestChargeGuardAsync);
        TestRegistry.Add("subs LIMIT_ATOMIC: tokens cap at the tier budget and spill into the purchased pool", TokenChargeCapAsync);
        TestRegistry.Add("subs LIMIT_ATOMIC: an expired window rotates before the charge lands", WindowRotationAsync);
        // Настоящая параллельность проверяется только на реляционном провайдере (InMemory не умеет
        // ExecuteUpdate), поэтому тест пропускается, когда Postgres из docker-compose недоступен.
        TestRegistry.Add(
            "subs LIMIT_ATOMIC: parallel charges on Postgres never exceed the limit and lose nothing",
            PostgresParallelChargingAsync,
            PostgresSkipReason);
    }

    private static void Assert(bool condition, string message) => TestRegistry.Assert(condition, message);

    /// <summary>
    /// Лимиты ровно так, как их собирает Program.cs. По умолчанию — на InMemory-базе; с именем
    /// базы — на реальном Postgres (для теста настоящей параллельности LIMIT_ATOMIC).
    /// </summary>
    private static ServiceProvider BuildServices(
        string? postgresDatabaseName = null,
        Action<SubscriptionLimitsOptions>? configure = null)
    {
        var services = new ServiceCollection();
        services.AddLogging();
        if (postgresDatabaseName is null)
        {
            // Имя базы и корень считаются ЗАРАНЕЕ: внутри лямбды-настройки они пересоздавались бы на
            // каждый scope, и второй scope видел бы пустую базу (тест ловил бы «пользователь исчез»).
            var dbName = "subs_" + Guid.NewGuid().ToString("N");
            var root = new InMemoryDatabaseRoot();
            services.AddDbContext<DbConexy>(o => o.UseTestDatabase(dbName, root));
        }
        else
        {
            services.AddDbContext<DbConexy>(o => o.UseNpgsql(TestConnectionString(postgresDatabaseName))
                .ConfigureWarnings(w => w.Ignore(CoreEventId.ManyServiceProvidersCreatedWarning)));
        }

        services.AddScoped<IUsageRepository, UsageRepository>();
        services.AddScoped<IUserRepository, UserRepository>();
        services.Configure<SubscriptionLimitsOptions>(o =>
        {
            // Числа те же, что в appsettings.json, но заданы здесь явно: этот тест проверяет ЛОГИКУ
            // лимитов, а не то, что кто-то не переписал конфиг.
            o.Free = Limits(100, 20, 300 * K, coworkRequests: 0, coworkEnabled: false, agentWindowDays: 30);
            o.Go = Limits(150, 50, 2_000 * K, coworkRequests: 10, coworkEnabled: true);
            o.Pro = Limits(250, 150, 3_000 * K, coworkRequests: 2, coworkEnabled: true, agentDaily: 1_000);
            o.Max = Limits(300, 200, 5_000 * K, coworkRequests: 200, coworkEnabled: true);
            o.Ultra = Limits(300, 200, 5_500 * K, coworkRequests: 300, coworkEnabled: true);
            // Точечные отклонения для отдельных тестов (legacy-конфиг Cowork и т. п.).
            configure?.Invoke(o);
        });
        services.AddScoped<ISubscriptionService, SubscriptionService>();
        return services.BuildServiceProvider();
    }

    private static TierLimits Limits(
        int flash, int pro, int agent, int coworkRequests, bool coworkEnabled, int agentWindowDays = 7, int agentDaily = 0) => new()
    {
        FlashRequestsPerWindow = flash,
        ProRequestsPerWindow = pro,
        AgentTokenBudget = agent,
        AgentDailyTokenBudget = agentDaily,
        // COWORK_REQUESTS: с 2026-10-27 Cowork ограничен запросами, токены больше не лимит.
        CoworkRequestsPerWindow = coworkRequests,
        CoworkEnabled = coworkEnabled,
        FlashWindowDays = 7,
        ProWindowDays = 7,
        AgentWindowDays = agentWindowDays,
        CoworkWindowDays = 7
    };

    /// <summary>Заводит подтверждённого пользователя нужного тарифа и возвращает его id.</summary>
    private static async Task<Guid> AddUserAsync(IServiceProvider sp, SubscriptionTier tier)
    {
        var user = new User
        {
            Id = Guid.NewGuid(),
            Email = $"{Guid.NewGuid():N}@example.com",
            EmailConfirmed = true,
            SubscriptionTier = tier
        };
        await sp.GetRequiredService<IUserRepository>().AddAsync(user);
        return user.Id;
    }

    private static async Task TierSyncAsync()
    {
        await using var provider = BuildServices();
        await using var scope = provider.CreateAsyncScope();
        var sp = scope.ServiceProvider;
        var subs = sp.GetRequiredService<ISubscriptionService>();

        // Max: счётчик создаётся сразу с тарифом пользователя, а не с бесплатным.
        var max = await AddUserAsync(sp, SubscriptionTier.Max);
        var maxUsage = await subs.GetUsageAsync(max);
        Assert(maxUsage.Tier == "Max", $"the counter must adopt the user's tier, got {maxUsage.Tier}");
        Assert(maxUsage.AgentLimit == 5_000 * K, $"Max agent budget must be 5M, got {maxUsage.AgentLimit}");
        Assert(maxUsage.CoworkLimit == 200, $"Max cowork limit is counted in requests, got {maxUsage.CoworkLimit}");
        Assert(maxUsage.FlashLimit == 300 && maxUsage.ProLimit == 200,
            "the flash/pro request limits must stay as they were");

        // ANNUAL_ULTRA: годовой тариф — самая большая полка.
        var ultra = await AddUserAsync(sp, SubscriptionTier.Ultra);
        var ultraUsage = await subs.GetUsageAsync(ultra);
        Assert(ultraUsage.Tier == "Ultra", $"Ultra must be a tier of its own, got {ultraUsage.Tier}");
        Assert(ultraUsage.AgentLimit == 5_500 * K && ultraUsage.CoworkLimit == 300, "Ultra limits");

        // Go: свои числа запросов и токенов.
        var go = await AddUserAsync(sp, SubscriptionTier.Go);
        var goUsage = await subs.GetUsageAsync(go);
        Assert(goUsage.Tier == "Go", $"Go must be a tier of its own, got {goUsage.Tier}");
        Assert(goUsage.FlashLimit == 150 && goUsage.ProLimit == 50, "Go request limits");
        Assert(goUsage.AgentLimit == 2_000 * K && goUsage.CoworkLimit == 10, "Go limits");

        // Смена тарифа (как после оплаты): счётчик переезжает, старый расход не переносится.
        await subs.RecordRequestAsync(go, ConexyModelType.ConexyV1Flash);
        await using (var second = provider.CreateAsyncScope())
        {
            var users = second.ServiceProvider.GetRequiredService<IUserRepository>();
            var row = await users.GetByIdAsync(go);
            Assert(row is not null, "the user must still be readable in a fresh scope");
            row!.SubscriptionTier = SubscriptionTier.Pro;
            await users.UpdateAsync(row);
        }

        var upgraded = await subs.GetUsageAsync(go);
        Assert(upgraded.Tier == "Pro", $"the upgrade must reach the counter, got {upgraded.Tier}");
        Assert(upgraded.FlashUsed == 0, $"a tier change must reset the counters, got {upgraded.FlashUsed}");
        Assert(upgraded.AgentLimit == 3_000 * K, $"Pro agent budget must be 3M, got {upgraded.AgentLimit}");
    }

    private static async Task CoworkAsync()
    {
        await using var provider = BuildServices();
        await using var scope = provider.CreateAsyncScope();
        var sp = scope.ServiceProvider;
        var subs = sp.GetRequiredService<ISubscriptionService>();

        // Free: режим заперт по тарифу, и причина названа отдельно — это не «лимит исчерпан».
        var free = await AddUserAsync(sp, SubscriptionTier.Free);
        var denied = await subs.CheckBeforeRunAsync(free, ConexyModelType.ConexyCowork);
        Assert(denied.Kind == UsageDecisionKind.LimitExceeded && denied.LimitName == "cowork_plan",
            $"Cowork must be paid-only, got {denied.Kind}/{denied.LimitName}");

        // AGENT_FREE_ACCESS: Coder — НЕ платный режим. У Free свой бюджет токенов, поэтому запуск
        // агента и его рабочей области на бесплатном тарифе разрешён (платным является только Cowork).
        Assert((await subs.CheckBeforeRunAsync(free, ConexyModelType.ConexyCoder)).Kind == UsageDecisionKind.Allowed,
            "Coder must stay available on the free tier");

        // Платный тариф: режим открыт.
        var pro = await AddUserAsync(sp, SubscriptionTier.Pro);
        Assert((await subs.CheckBeforeRunAsync(pro, ConexyModelType.ConexyCowork)).Kind == UsageDecisionKind.Allowed,
            "Cowork must be allowed on a paid plan");

        // COWORK_REQUESTS: Cowork теперь считает запросы и не трогает бюджет агента.
        await subs.RecordRequestAsync(pro, ConexyModelType.ConexyCowork);
        await subs.RecordRequestAsync(pro, ConexyModelType.ConexyCowork);
        var usage = await subs.GetUsageAsync(pro);
        Assert(usage.CoworkUsed == 2, $"cowork requests must land in the cowork counter, got {usage.CoworkUsed}");
        Assert(usage.AgentUsed == 0, $"cowork must not spend the agent budget, got {usage.AgentUsed}");

        // Исчерпанный лимит Cowork: своя причина и дата сброса.
        var spent = await subs.CheckBeforeRunAsync(pro, ConexyModelType.ConexyCowork);
        Assert(spent.Kind == UsageDecisionKind.LimitExceeded && spent.LimitName == "cowork" && spent.ResetsAt is not null,
            $"an exhausted cowork limit must report itself, got {spent.LimitName}");

        // Агент-кодер того же пользователя продолжает работать: пулы независимы.
        Assert((await subs.CheckBeforeRunAsync(pro, ConexyModelType.ConexyCoder)).Kind == UsageDecisionKind.Allowed,
            "the coding agent must be unaffected by the cowork limit");
    }

    /// <summary>
    /// DAILY_CAP: недельный бюджет ещё есть, но суточный потолок уже закрыт — запуск блокируется со
    /// своей причиной «agent_daily». Купленные токены дневной потолок не держат.
    /// </summary>
    private static async Task AgentDailyCapAsync()
    {
        await using var provider = BuildServices();
        await using var scope = provider.CreateAsyncScope();
        var sp = scope.ServiceProvider;
        var subs = sp.GetRequiredService<ISubscriptionService>();

        var userId = await AddUserAsync(sp, SubscriptionTier.Pro);

        // Суточный потолок в тесте — 1 000 токенов (в конфиге теста он задан ниже через Limits).
        await subs.RecordAgentTokensAsync(userId, ConexyModelType.ConexyCoder, new LlmTokenUsage(UncachedInput: 1_000));

        var blocked = await subs.CheckBeforeRunAsync(userId, ConexyModelType.ConexyCoder);
        Assert(blocked.Kind == UsageDecisionKind.LimitExceeded && blocked.LimitName == "agent_daily"
               && blocked.ResetsAt is not null,
            $"the daily cap must report itself, got {blocked.Kind}/{blocked.LimitName}");

        // Дневной потолок не должен мешать чату: он про агента.
        Assert((await subs.CheckBeforeRunAsync(userId, ConexyModelType.ConexyV1Flash)).Kind == UsageDecisionKind.Allowed,
            "the daily agent cap must not affect chat models");
    }

    // ADMIN_UNLIMITED: с 2026-10-01 расход админа учитывается (для кружка), но ни на что не влияет.
    private static async Task AdminAsync()
    {
        await using var provider = BuildServices();
        await using var scope = provider.CreateAsyncScope();
        var sp = scope.ServiceProvider;
        var subs = sp.GetRequiredService<ISubscriptionService>();

        var admin = new User
        {
            Id = Guid.NewGuid(),
            Email = $"admin-{Guid.NewGuid():N}@example.com",
            EmailConfirmed = true,
            IsAdmin = true,
            SubscriptionTier = SubscriptionTier.Free,
        };
        await sp.GetRequiredService<IUserRepository>().AddAsync(admin);

        await subs.RecordAgentTokensAsync(admin.Id, ConexyModelType.ConexyCoder, new LlmTokenUsage(UncachedInput: 123_456));
        var usage = await subs.GetUsageAsync(admin.Id);
        Assert(usage.Tier == "Admin", $"an admin must read as Admin, got {usage.Tier}");
        Assert(usage.AgentUsed == 123_456, $"admin usage must be tracked, got {usage.AgentUsed}");
        Assert(usage.AgentLimit == long.MaxValue, "the admin agent limit must be infinite");
        Assert(usage.CoworkLimit == long.MaxValue, "the admin cowork limit must be infinite (Cowork is open)");

        // Безлимит — запуск разрешён даже при огромном расходе.
        await subs.RecordAgentTokensAsync(admin.Id, ConexyModelType.ConexyCoder, new LlmTokenUsage(UncachedInput: 1_000_000_000L));
        Assert((await subs.CheckBeforeRunAsync(admin.Id, ConexyModelType.ConexyCoder)).Kind == UsageDecisionKind.Allowed,
            "an admin must never be blocked by the agent budget");
        Assert((await subs.CheckBeforeRunAsync(admin.Id, ConexyModelType.ConexyCowork)).Kind == UsageDecisionKind.Allowed,
            "an admin always has Cowork");
    }

    // BUDGET_UNITS: добавлено 2026-11-30 — регрессия на «Cowork 0/300, а написано, что лимит токенов
    // исчерпан». GetRunBudgetAsync обязан называть ЕДИНИЦУ пула, а не отдавать смешанные поля UI-снапшота.
    private static async Task RunBudgetUnitsAsync()
    {
        await using var provider = BuildServices();
        await using (var scope = provider.CreateAsyncScope())
        {
            var sp = scope.ServiceProvider;
            var subs = sp.GetRequiredService<ISubscriptionService>();
            var users = sp.GetRequiredService<IUserRepository>();
            var db = sp.GetRequiredService<DbConexy>();

            // ── Cowork на платном тарифе: и расход, и лимит — ЗАПРОСЫ (тарифная единица с 2026-10-27).
            var ultra = await AddUserAsync(sp, SubscriptionTier.Ultra);
            await subs.RecordRequestAsync(ultra, ConexyModelType.ConexyCowork);
            await subs.RecordRequestAsync(ultra, ConexyModelType.ConexyCowork);

            var usage = await subs.GetUsageAsync(ultra);
            var cowork = await subs.GetRunBudgetAsync(ultra, ConexyModelType.ConexyCowork);
            var counter = await db.UserUsageCounters.AsNoTracking().SingleAsync(x => x.UserId == ultra);
            Assert(cowork.Unit == UsageBudgetUnit.Requests,
                $"a request-based Cowork tier must report Requests, got {cowork.Unit}");
            Assert(cowork.Pool == "cowork", $"the cowork pool must be named, got {cowork.Pool}");
            Assert(cowork.Used == 2 && usage.CoworkUsed == 2,
                $"the budget must carry the request count, got budget={cowork.Used} dto={usage.CoworkUsed}");
            Assert(cowork.Limit == 300 && usage.CoworkLimit == 300,
                $"the limit must be the tier's request quota, got budget={cowork.Limit} dto={usage.CoworkLimit}");
            Assert(cowork.ResetsAt == counter.CoworkWindowResetAt,
                "the cowork budget must report the cowork window reset");
            Assert(cowork.Remaining == 298,
                $"the remaining requests must be 298, got {cowork.Remaining}");

            // ── Coder/Worker: ТОКЕНЫ пула агента (тарифное окно + докупка).
            var coderUsage = await subs.GetUsageAsync(ultra);
            var agent = await subs.GetRunBudgetAsync(ultra, ConexyModelType.ConexyCoder);
            Assert(agent.Unit == UsageBudgetUnit.Tokens && agent.Pool == "agent",
                $"the coding agent must report a token budget, got {agent.Unit}/{agent.Pool}");
            Assert(agent.Limit == 5_500 * K && agent.Limit == coderUsage.AgentLimit,
                $"the agent budget must be the tier token budget, got {agent.Limit}");
            Assert(agent.Used == 0 && agent.ResetsAt == coderUsage.AgentResetsAt,
                "the agent budget must report the agent window with no spend");

            // TOKEN_TOPUP: докупленные токены расширяют лимит пула агента, а расход остаётся суммой обоих.
            var ultraRow = (await users.GetByIdAsync(ultra))!;
            ultraRow.CoderTokenTopUp = 1_000 * K;
            await users.UpdateAsync(ultraRow);
            await subs.RecordAgentTokensAsync(ultra, ConexyModelType.ConexyCoder, new LlmTokenUsage(UncachedInput: 500 * K));
            var agentWithTopUp = await subs.GetRunBudgetAsync(ultra, ConexyModelType.ConexyCoder);
            Assert(agentWithTopUp.Used == 500 * K && agentWithTopUp.Limit == 6_500 * K,
                $"a Coder top-up must extend the agent token limit, got {agentWithTopUp.Used}/{agentWithTopUp.Limit}");
            Assert(agentWithTopUp.Remaining == 6_000 * K,
                $"the remaining agent tokens must include the top-up, got {agentWithTopUp.Remaining}");

            // ── Legacy Cowork на Free: режим открыт КУПЛЕННЫМИ токенами => единица — токены.
            var free = await AddUserAsync(sp, SubscriptionTier.Free);
            var freeRow = (await users.GetByIdAsync(free))!;
            freeRow.CoworkTokenTopUp = 1_000 * K;
            await users.UpdateAsync(freeRow);

            var legacy = await subs.GetRunBudgetAsync(free, ConexyModelType.ConexyCowork);
            Assert(legacy.Unit == UsageBudgetUnit.Tokens,
                $"legacy Cowork lives on tokens, got {legacy.Unit}");
            Assert(legacy.Used == 0 && legacy.Limit == 1_000 * K,
                $"the legacy Cowork budget must be the purchased tokens, got {legacy.Used}/{legacy.Limit}");

            await subs.RecordAgentTokensAsync(free, ConexyModelType.ConexyCowork,
                new LlmTokenUsage(UncachedInput: 250 * K));
            var legacyAfter = await subs.GetRunBudgetAsync(free, ConexyModelType.ConexyCowork);
            Assert(legacyAfter.Used == 250 * K && legacyAfter.Remaining == 750 * K,
                $"the legacy token spend must land in the Cowork budget, got {legacyAfter.Used}");
        }

        // ── Конфиг с CoworkTokenBudget>0 и без запросов: тоже legacy-токены, а не «0 запросов».
        await using (var configured = BuildServices(configure: o =>
        {
            o.Pro.CoworkRequestsPerWindow = 0;
            o.Pro.CoworkTokenBudget = 500 * K;
        }))
        {
            await using var scope = configured.CreateAsyncScope();
            var sp = scope.ServiceProvider;
            var subs = sp.GetRequiredService<ISubscriptionService>();
            var pro = await AddUserAsync(sp, SubscriptionTier.Pro);
            var budget = await subs.GetRunBudgetAsync(pro, ConexyModelType.ConexyCowork);
            Assert(budget.Unit == UsageBudgetUnit.Tokens && budget.Limit == 500 * K,
                $"a configured CoworkTokenBudget must map to tokens, got {budget.Unit}/{budget.Limit}");
        }

        // ── Админ: любая единица, но бюджет НЕ ограничен (Limit=0 => unlimited в терминах контракта).
        await using (var adminProvider = BuildServices())
        {
            await using var scope = adminProvider.CreateAsyncScope();
            var sp = scope.ServiceProvider;
            var subs = sp.GetRequiredService<ISubscriptionService>();
            var users = sp.GetRequiredService<IUserRepository>();
            var admin = new User
            {
                Id = Guid.NewGuid(),
                Email = $"admin-{Guid.NewGuid():N}@example.com",
                EmailConfirmed = true,
                IsAdmin = true,
                SubscriptionTier = SubscriptionTier.Free,
            };
            await users.AddAsync(admin);

            var adminAgent = await subs.GetRunBudgetAsync(admin.Id, ConexyModelType.ConexyCoder);
            Assert(adminAgent.Unit == UsageBudgetUnit.Tokens && adminAgent.IsUnlimited && adminAgent.Limit == 0,
                $"an admin token budget must be unlimited, got {adminAgent.Unit}/{adminAgent.Limit}");
            Assert(adminAgent.Remaining == long.MaxValue,
                "an unlimited budget must report unconstrained remaining");

            var adminCowork = await subs.GetRunBudgetAsync(admin.Id, ConexyModelType.ConexyCowork);
            Assert(adminCowork.IsUnlimited && adminCowork.Limit == 0,
                $"an admin Cowork budget must be unlimited, got {adminCowork.Limit}");
        }
    }

    // COWORK_REQUESTS: добавлено 2026-11-30 — квота Cowork обязана РАСХОДОВАТЬСЯ на агентском пути.
    // RecordRequestAsync вызывался только для чата, поэтому CoworkRequestsUsed всегда оставался 0 и
    // лимит не срабатывал никогда. Допуск запуска теперь списывает ровно один запрос атомарно.
    private static async Task CoworkAdmissionAsync()
    {
        await using var provider = BuildServices();
        await using var scope = provider.CreateAsyncScope();
        var sp = scope.ServiceProvider;
        var subs = sp.GetRequiredService<ISubscriptionService>();
        var db = sp.GetRequiredService<DbConexy>();

        // В тестовом конфиге у Pro квота Cowork — 2 запроса.
        var pro = await AddUserAsync(sp, SubscriptionTier.Pro);

        var first = await subs.AdmitAgentRunAsync(pro, ConexyModelType.ConexyCowork);
        var second = await subs.AdmitAgentRunAsync(pro, ConexyModelType.ConexyCowork);
        Assert(first.Kind == UsageDecisionKind.Allowed && second.Kind == UsageDecisionKind.Allowed,
            $"the first two Cowork runs must be admitted, got {first.Kind}/{second.Kind}");

        var counter = await db.UserUsageCounters.AsNoTracking().SingleAsync(x => x.UserId == pro);
        Assert(counter.CoworkRequestsUsed == 2,
            $"each admitted run must charge exactly one request, got {counter.CoworkRequestsUsed}");
        Assert(counter.CoworkTokensUsed == 0 && counter.CoworkTopUpUsed == 0,
            "request-mode admission must not touch the token pools");

        // 300/300 (в тесте 2/2): следующий запуск не допускается, и CheckBeforeRunAsync читает тот же
        // счётчик, который инкрементирует допуск.
        var refused = await subs.AdmitAgentRunAsync(pro, ConexyModelType.ConexyCowork);
        Assert(refused.Kind == UsageDecisionKind.LimitExceeded && refused.LimitName == "cowork"
               && refused.ResetsAt is not null,
            $"an exhausted Cowork quota must refuse admission, got {refused.Kind}/{refused.LimitName}");
        var check = await subs.CheckBeforeRunAsync(pro, ConexyModelType.ConexyCowork);
        Assert(check.Kind == UsageDecisionKind.LimitExceeded && check.LimitName == "cowork",
            $"CheckBeforeRunAsync must read the charged request counter, got {check.Kind}/{check.LimitName}");

        var afterRefusal = await db.UserUsageCounters.AsNoTracking().SingleAsync(x => x.UserId == pro);
        Assert(afterRefusal.CoworkRequestsUsed == 2,
            $"a refused admission must not overcharge, got {afterRefusal.CoworkRequestsUsed}");

        // Coder/Worker не должны получать запросную квоту даже когда квота Cowork выбрана.
        var coder = await subs.AdmitAgentRunAsync(pro, ConexyModelType.ConexyCoder);
        Assert(coder.Kind == UsageDecisionKind.Allowed,
            $"Coder stays on tokens and must not be blocked by the Cowork quota, got {coder.Kind}");
        Assert((await db.UserUsageCounters.AsNoTracking().SingleAsync(x => x.UserId == pro)).CoworkRequestsUsed == 2,
            "a Coder admission must not charge a Cowork request");

        // Бюджет прогона обязан быть запросным и указывать на тот же счётчик.
        var budget = await subs.GetRunBudgetAsync(pro, ConexyModelType.ConexyCowork);
        Assert(budget.Unit == UsageBudgetUnit.Requests && budget.Used == 2 && budget.Limit == 2 && budget.Remaining == 0,
            $"the run budget must report the exhausted request quota, got {budget.Unit} {budget.Used}/{budget.Limit}");
    }

    // COWORK_ADMISSION: request-режим считает ЗАПРОСЫ, поэтому токены Cowork — только показ (кэш) и
    // НЕ должны молча съедать купленный legacy-кредит CoworkTokenTopUp.
    private static async Task CoworkRequestModeKeepsTopUpAsync()
    {
        await using var provider = BuildServices();
        await using var scope = provider.CreateAsyncScope();
        var sp = scope.ServiceProvider;
        var subs = sp.GetRequiredService<ISubscriptionService>();
        var users = sp.GetRequiredService<IUserRepository>();
        var db = sp.GetRequiredService<DbConexy>();

        var pro = await AddUserAsync(sp, SubscriptionTier.Pro);
        var row = (await users.GetByIdAsync(pro))!;
        row.CoworkTokenTopUp = 1_000 * K; // купленный legacy-кредит, который не должен тратиться
        await users.UpdateAsync(row);

        var billed = await subs.RecordAgentTokensAsync(pro, ConexyModelType.ConexyCowork,
            new LlmTokenUsage(CachedInput: 100 * K, UncachedInput: 500 * K));
        Assert(billed > 0, "the priced token amount is still reported to the token breaker");

        var counter = await db.UserUsageCounters.AsNoTracking().SingleAsync(x => x.UserId == pro);
        Assert(counter.CoworkTokensUsed == 0 && counter.CoworkTopUpUsed == 0,
            $"request-mode Cowork must not bill tokens or spend purchased credit, got {counter.CoworkTokensUsed}/{counter.CoworkTopUpUsed}");
        Assert(counter.CoworkCachedTokens == 100 * K,
            $"the cached display volume must still be recorded, got {counter.CoworkCachedTokens}");
        Assert((await users.GetByIdAsync(pro))!.CoworkTokenTopUp == 1_000 * K,
            "the purchased Cowork credit must stay untouched");

        var usage = await subs.GetUsageAsync(pro);
        Assert(usage.CoworkLimit == 2 && usage.CoworkUsed == 0,
            $"the request quota stays the tariff unit, got {usage.CoworkUsed}/{usage.CoworkLimit}");
        Assert(usage.CoworkCachedTokens == 100 * K, "the UI still shows the cached volume");
    }

    // COWORK_ADMISSION: единый резолвер режима. Конфиг CoworkEnabled=true + RequestsPerWindow=0 +
    // CoworkTokenBudget>0 раньше давал три разных ответа (допуск без лимита, брейкер по токенам,
    // начисление в токенный бюджет). Теперь допуск и брейкер читают один legacy-токенный бюджет.
    private static async Task CoworkLegacyTokenAdmissionAsync()
    {
        await using (var provider = BuildServices(configure: o =>
        {
            o.Pro.CoworkRequestsPerWindow = 0;
            o.Pro.CoworkTokenBudget = 500 * K;
        }))
        {
            await using var scope = provider.CreateAsyncScope();
            var sp = scope.ServiceProvider;
            var subs = sp.GetRequiredService<ISubscriptionService>();
            var db = sp.GetRequiredService<DbConexy>();
            var pro = await AddUserAsync(sp, SubscriptionTier.Pro);

            var admitted = await subs.AdmitAgentRunAsync(pro, ConexyModelType.ConexyCowork);
            Assert(admitted.Kind == UsageDecisionKind.Allowed,
                $"a funded legacy Cowork token budget must admit, got {admitted.Kind}");

            await subs.RecordAgentTokensAsync(pro, ConexyModelType.ConexyCowork,
                new LlmTokenUsage(UncachedInput: 500 * K));
            var counter = await db.UserUsageCounters.AsNoTracking().SingleAsync(x => x.UserId == pro);
            Assert(counter.CoworkRequestsUsed == 0, "legacy token Cowork must not charge requests");
            Assert(counter.CoworkTokensUsed == 500 * K,
                $"the legacy token budget must absorb the spend, got {counter.CoworkTokensUsed}");

            var refused = await subs.AdmitAgentRunAsync(pro, ConexyModelType.ConexyCowork);
            Assert(refused.Kind == UsageDecisionKind.LimitExceeded && refused.LimitName == "cowork",
                $"an exhausted legacy token budget must refuse admission, got {refused.Kind}/{refused.LimitName}");
            var check = await subs.CheckBeforeRunAsync(pro, ConexyModelType.ConexyCowork);
            Assert(check.Kind == UsageDecisionKind.LimitExceeded && check.LimitName == "cowork",
                $"the pre-run check must agree with admission, got {check.Kind}/{check.LimitName}");
            var budget = await subs.GetRunBudgetAsync(pro, ConexyModelType.ConexyCowork);
            Assert(budget.Unit == UsageBudgetUnit.Tokens && budget.Used == 500 * K && budget.Limit == 500 * K,
                $"the breaker must see the same legacy token budget, got {budget.Unit} {budget.Used}/{budget.Limit}");
        }

        // Legacy-путь Free: режим открывают купленные токены, они же его и закрывают — запросов нет.
        await using (var provider = BuildServices())
        {
            await using var scope = provider.CreateAsyncScope();
            var sp = scope.ServiceProvider;
            var subs = sp.GetRequiredService<ISubscriptionService>();
            var users = sp.GetRequiredService<IUserRepository>();
            var db = sp.GetRequiredService<DbConexy>();
            var free = await AddUserAsync(sp, SubscriptionTier.Free);
            var row = (await users.GetByIdAsync(free))!;
            row.CoworkTokenTopUp = 1_000 * K;
            await users.UpdateAsync(row);

            var admitted = await subs.AdmitAgentRunAsync(free, ConexyModelType.ConexyCowork);
            Assert(admitted.Kind == UsageDecisionKind.Allowed,
                "purchased Cowork tokens must admit the run on Free");
            Assert((await db.UserUsageCounters.AsNoTracking().SingleAsync(x => x.UserId == free)).CoworkRequestsUsed == 0,
                "purchased-token Cowork must not charge a request");

            await subs.RecordAgentTokensAsync(free, ConexyModelType.ConexyCowork,
                new LlmTokenUsage(UncachedInput: 1_000 * K));
            var refused = await subs.AdmitAgentRunAsync(free, ConexyModelType.ConexyCowork);
            Assert(refused.Kind == UsageDecisionKind.LimitExceeded && refused.LimitName == "cowork_plan",
                $"spent purchased tokens keep closing Cowork with the plan reason, got {refused.Kind}/{refused.LimitName}");
        }
    }

    // PRICED_BILLING: добавлено 2026-10-06 — бюджет считается по цене, а не по сырому total_tokens.
    private static async Task BillingAsync()
    {
        await using var provider = BuildServices();
        await using var scope = provider.CreateAsyncScope();
        var sp = scope.ServiceProvider;
        var subs = sp.GetRequiredService<ISubscriptionService>();
        var user = await AddUserAsync(sp, SubscriptionTier.Pro);

        // Кэш-хит 100k (×0.02), обычный вход 10k (×1), выход 1k (×4):
        // 10 000 + 2 000 + 4 000 = 16 000 «эквивалентных» токенов вместо сырых 111 000.
        var billed = await subs.RecordAgentTokensAsync(user, ConexyModelType.ConexyCoder,
            new LlmTokenUsage(CachedInput: 100 * K, UncachedInput: 10 * K, Output: 1 * K));
        Assert(billed == 16 * K, $"the billed amount must be weighted, got {billed}");

        var usage = await subs.GetUsageAsync(user);
        Assert(usage.AgentUsed == 16 * K, $"the pool must hold the weighted amount, got {usage.AgentUsed}");
        // CACHE_STATS: для показа отдаётся сырой объём из кэша и процент скидки.
        Assert(usage.AgentCachedTokens == 100 * K, $"the cached volume must be reported, got {usage.AgentCachedTokens}");
        Assert(usage.CacheHitDiscountPercent == 98, $"the cache discount must read 98%, got {usage.CacheHitDiscountPercent}");

        // Чистый кэш-хит почти ничего не стоит: 100k хитов ≈ 2k бюджетных токенов.
        var cacheOnly = await subs.RecordAgentTokensAsync(user, ConexyModelType.ConexyCoder,
            new LlmTokenUsage(CachedInput: 100 * K));
        Assert(cacheOnly == 2 * K, $"cache-only turns must be heavily discounted, got {cacheOnly}");

        // Выход дороже входа: те же 10k входом и выходом дают разный счёт.
        var inputOnly = await subs.RecordAgentTokensAsync(user, ConexyModelType.ConexyCoder,
            new LlmTokenUsage(UncachedInput: 10 * K));
        var outputOnly = await subs.RecordAgentTokensAsync(user, ConexyModelType.ConexyCoder,
            new LlmTokenUsage(Output: 10 * K));
        Assert(outputOnly == 4 * inputOnly, $"output must cost 4x input, got {outputOnly} vs {inputOnly}");
    }

    // LIMIT_RESET: добавлено 2026-10-07 — акция сброса всех лимитов для Pro+ (одна на период).
    private static async Task LimitResetAsync()
    {
        await using var provider = BuildServices();
        await using var scope = provider.CreateAsyncScope();
        var sp = scope.ServiceProvider;
        var subs = sp.GetRequiredService<ISubscriptionService>();
        var users = sp.GetRequiredService<IUserRepository>();

        // Pro: акция есть, расход обнуляется по всем пулам.
        var pro = await AddUserAsync(sp, SubscriptionTier.Pro);
        var proRow = (await users.GetByIdAsync(pro))!;
        proRow.LimitResetAvailable = true;
        await users.UpdateAsync(proRow);

        await subs.RecordAgentTokensAsync(pro, ConexyModelType.ConexyCoder, new LlmTokenUsage(UncachedInput: 1_000 * K));
        await subs.RecordRequestAsync(pro, ConexyModelType.ConexyV1Flash);
        var before = await subs.GetUsageAsync(pro);
        Assert(before.AgentUsed > 0 && before.FlashUsed > 0 && before.LimitResetAvailable,
            "usage accrued and the promo is offered");

        var after = await subs.ResetLimitsAsync(pro);
        Assert(after.AgentUsed == 0 && after.FlashUsed == 0 && after.ProUsed == 0 && after.CoworkUsed == 0,
            "the reset must clear every pool");
        Assert(!after.LimitResetAvailable, "the promo is single-use");

        // Повторный сброс недоступен (до следующей оплаты).
        var secondRefused = false;
        try { await subs.ResetLimitsAsync(pro); }
        catch (AuthException) { secondRefused = true; }
        Assert(secondRefused, "a second reset must be refused");

        // Free: даже с флагом акция не предлагается и не выполняется.
        var free = await AddUserAsync(sp, SubscriptionTier.Free);
        var freeRow = (await users.GetByIdAsync(free))!;
        freeRow.LimitResetAvailable = true;
        await users.UpdateAsync(freeRow);
        Assert(!(await subs.GetUsageAsync(free)).LimitResetAvailable, "Free must not be offered the reset");

        var freeRefused = false;
        try { await subs.ResetLimitsAsync(free); }
        catch (AuthException) { freeRefused = true; }
        Assert(freeRefused, "Free must not be allowed to reset");

        // ADMIN: у админа кнопка сброса есть — как у платных, но возобновляется раз в месяц.
        var admin = new User
        {
            Id = Guid.NewGuid(),
            Email = $"admin-{Guid.NewGuid():N}@example.com",
            EmailConfirmed = true,
            IsAdmin = true,
            SubscriptionTier = SubscriptionTier.Free,
        };
        await users.AddAsync(admin);
        await subs.RecordAgentTokensAsync(admin.Id, ConexyModelType.ConexyCoder, new LlmTokenUsage(UncachedInput: 5_000 * K));
        Assert((await subs.GetUsageAsync(admin.Id)).LimitResetAvailable, "an admin is offered the reset");

        var adminAfter = await subs.ResetLimitsAsync(admin.Id);
        Assert(adminAfter.AgentUsed == 0, "the admin reset must clear usage");

        // Повторный сброс админу в течение месяца недоступен.
        var adminSecondRefused = false;
        try { await subs.ResetLimitsAsync(admin.Id); }
        catch (AuthException) { adminSecondRefused = true; }
        Assert(adminSecondRefused, "a second admin reset within the month must be refused");
    }

    // SEC_RESET_ATOMIC: главное требование фикса — право на сброс гасится ПЕРВЫМ и атомарно, а не после
    // сброса счётчиков. Если «проигравший» параллельный запрос всё-таки дошёл до сброса, он обнулил бы
    // счётчики, не имея права. Здесь проверяется последовательность на InMemory: уже израсходованное
    // право обязано отбить ResetLimitsAsync ДО сброса, а расход пользователя — остаться на месте.
    private static async Task ResetConsumedBeforeCountersAsync()
    {
        await using var provider = BuildServices();
        await using var scope = provider.CreateAsyncScope();
        var sp = scope.ServiceProvider;
        var subs = sp.GetRequiredService<ISubscriptionService>();
        var users = sp.GetRequiredService<IUserRepository>();

        var pro = await AddUserAsync(sp, SubscriptionTier.Pro);
        var row = (await users.GetByIdAsync(pro))!;
        row.LimitResetAvailable = true;
        await users.UpdateAsync(row);
        await subs.RecordAgentTokensAsync(pro, ConexyModelType.ConexyCoder, new LlmTokenUsage(UncachedInput: 500 * K));
        await subs.RecordRequestAsync(pro, ConexyModelType.ConexyV1Flash);

        // Так выглядит «другой параллельный запрос, который уже победил в гонке»: право погашено
        // ровно один раз, повторное гашение невозможно.
        var now = DateTime.UtcNow;
        Assert(await users.TryConsumeLimitResetAsync(pro, isAdmin: false, now),
            "the first consume must take the one-shot entitlement");
        Assert(!await users.TryConsumeLimitResetAsync(pro, isAdmin: false, now),
            "the second consume must find nothing — otherwise two parallel requests both win");

        // Права нет: сброс обязан быть отбит ДО ResetAllCountersAsync, расход остаётся нетронутым.
        var refused = false;
        try { await subs.ResetLimitsAsync(pro); }
        catch (AuthException) { refused = true; }
        Assert(refused, "a reset without an entitlement must be refused");
        var afterRefused = await subs.GetUsageAsync(pro);
        Assert(afterRefused.AgentUsed == 500 * K && afterRefused.FlashUsed == 1,
            $"a refused reset must not clear usage, got agent={afterRefused.AgentUsed} flash={afterRefused.FlashUsed}");

        // Новая оплата Pro+ возвращает право — и тогда сброс проходит, по-прежнему один раз.
        var refreshed = (await users.GetByIdAsync(pro))!;
        refreshed.LimitResetAvailable = true;
        await users.UpdateAsync(refreshed);

        var cleared = await subs.ResetLimitsAsync(pro);
        Assert(cleared.AgentUsed == 0 && cleared.FlashUsed == 0,
            "the winning reset must clear every pool");
        Assert(!cleared.LimitResetAvailable, "the paid reset is single-use");
        var used = (await users.GetByIdAsync(pro))!;
        Assert(used.LimitResetUsedAt is not null, "the reset time must be remembered");

        var secondRefused = false;
        try { await subs.ResetLimitsAsync(pro); }
        catch (AuthException) { secondRefused = true; }
        Assert(secondRefused, "the consumed reset must not be usable a second time");
    }

    // SEC_RESET_ATOMIC: настоящая параллельность. Несколько контекстов (как реплики бэкенда) одновременно
    // вызывают сброс одному пользователю с ОДНИМ купленным правом: счётчики обнуляет ровно один запрос,
    // остальные получают 409, а право не тратится дважды. InMemory не умеет условный UPDATE, поэтому
    // тест идёт на Postgres и пропускается, когда его нет (skip-причина в реестре).
    private static async Task PostgresParallelResetAsync()
    {
        var databaseName = "subs_reset_" + Guid.NewGuid().ToString("N");
        try
        {
            await using (var admin = new NpgsqlConnection(AdminConnectionString()))
            {
                await admin.OpenAsync();
                await using var create = admin.CreateCommand();
                create.CommandText = $"CREATE DATABASE {databaseName}";
                await create.ExecuteNonQueryAsync();
            }

            await using var provider = BuildServices(databaseName);
            await using (var schema = provider.CreateAsyncScope())
                await schema.ServiceProvider.GetRequiredService<DbConexy>().Database.EnsureCreatedAsync();

            var userId = await AddUserInNewScopeAsync(provider, SubscriptionTier.Pro);
            await using (var setup = provider.CreateAsyncScope())
            {
                var users = setup.ServiceProvider.GetRequiredService<IUserRepository>();
                var user = (await users.GetByIdAsync(userId))!;
                user.LimitResetAvailable = true; // одно-единственное купленное право на сброс
                await users.UpdateAsync(user);
                // Строку счётчика и расход создаём заранее: проверяем гонку гашения права, а не вставку.
                var subs = setup.ServiceProvider.GetRequiredService<ISubscriptionService>();
                await subs.RecordAgentTokensAsync(userId, ConexyModelType.ConexyCoder,
                    new LlmTokenUsage(UncachedInput: 500 * K));
                await subs.RecordRequestAsync(userId, ConexyModelType.ConexyV1Flash);
            }

            // 8 одновременных сбросов: победить должен ровно один.
            var attempts = Enumerable.Range(0, 8).Select(_ => Task.Run(async () =>
            {
                await using var scope = provider.CreateAsyncScope();
                try
                {
                    await scope.ServiceProvider.GetRequiredService<ISubscriptionService>().ResetLimitsAsync(userId);
                    return true;
                }
                catch (AuthException)
                {
                    return false;
                }
            })).ToArray();
            var results = await Task.WhenAll(attempts);

            Assert(results.Count(won => won) == 1,
                $"exactly one parallel reset must win, got {results.Count(won => won)}");
            Assert(results.Count(won => !won) == 7,
                "the other parallel resets must be refused");

            await using var verify = provider.CreateAsyncScope();
            var db = verify.ServiceProvider.GetRequiredService<DbConexy>();
            var counter = await db.UserUsageCounters.AsNoTracking().SingleAsync(x => x.UserId == userId);
            var userAfter = await db.Users.AsNoTracking().SingleAsync(x => x.Id == userId);
            Assert(counter.AgentTokensUsed == 0 && counter.FlashRequestsUsed == 0,
                $"the winner must clear every pool once, got agent={counter.AgentTokensUsed} flash={counter.FlashRequestsUsed}");
            Assert(!userAfter.LimitResetAvailable && userAfter.LimitResetUsedAt is not null,
                "the paid reset must be consumed exactly once");
        }
        finally
        {
            try
            {
                await using var admin = new NpgsqlConnection(AdminConnectionString());
                await admin.OpenAsync();
                await using var drop = admin.CreateCommand();
                drop.CommandText = $"DROP DATABASE IF EXISTS {databaseName} WITH (FORCE)";
                await drop.ExecuteNonQueryAsync();
            }
            catch
            {
                // Best-effort cleanup; never mask the original test result.
            }
        }
    }

    // LIMIT_ATOMIC: начисление запроса — атомарный инкремент с проверкой лимита в WHERE, поэтому
    // счётчик останавливается ровно на лимите и не переливается (старый read-modify-write умел 20 → 40).
    private static async Task RequestChargeGuardAsync()
    {
        await using var provider = BuildServices();
        await using var scope = provider.CreateAsyncScope();
        var sp = scope.ServiceProvider;
        var subs = sp.GetRequiredService<ISubscriptionService>();
        var db = sp.GetRequiredService<DbConexy>();

        var userId = await AddUserAsync(sp, SubscriptionTier.Pro);
        // В тестовом конфиге у Pro лимит Cowork — 2 запроса.
        for (var i = 0; i < 5; i++)
            await subs.RecordRequestAsync(userId, ConexyModelType.ConexyCowork);

        var counter = await db.UserUsageCounters.FirstAsync(x => x.UserId == userId);
        Assert(counter.CoworkRequestsUsed == 2,
            $"the request counter must stop at the limit, got {counter.CoworkRequestsUsed}");

        // Отказ по лимиту по-прежнему приходит из CheckBeforeRunAsync с тем же кодом/датой сброса.
        var denied = await subs.CheckBeforeRunAsync(userId, ConexyModelType.ConexyCowork);
        Assert(denied.Kind == UsageDecisionKind.LimitExceeded && denied.LimitName == "cowork" && denied.ResetsAt is not null,
            $"the over-limit decision must stay the same, got {denied.Kind}/{denied.LimitName}");
    }

    // LIMIT_ATOMIC: токены, как и раньше, сначала закрывают окно тарифа, перелив уходит в купленное;
    // атомарная запись не даёт переполнить бюджет и не теряет расход.
    private static async Task TokenChargeCapAsync()
    {
        await using var provider = BuildServices();
        await using var scope = provider.CreateAsyncScope();
        var sp = scope.ServiceProvider;
        var subs = sp.GetRequiredService<ISubscriptionService>();
        var users = sp.GetRequiredService<IUserRepository>();
        var db = sp.GetRequiredService<DbConexy>();

        var userId = await AddUserAsync(sp, SubscriptionTier.Pro);
        var row = (await users.GetByIdAsync(userId))!;
        row.CoderTokenTopUp = 1_000 * K; // куплено 1M сверх тарифных 3M
        await users.UpdateAsync(row);

        // 4M одним пулом: 3M — в окно тарифа, 1M — в купленный.
        for (var i = 0; i < 4; i++)
            await subs.RecordAgentTokensAsync(userId, ConexyModelType.ConexyCoder,
                new LlmTokenUsage(UncachedInput: 1_000 * K));

        var counter = await db.UserUsageCounters.FirstAsync(x => x.UserId == userId);
        Assert(counter.AgentTokensUsed == 3_000 * K,
            $"the tier window must be capped at its budget, got {counter.AgentTokensUsed}");
        Assert(counter.CoderTopUpUsed == 1_000 * K,
            $"the overflow must land in the purchased pool, got {counter.CoderTopUpUsed}");
        // DAILY_CAP: суточный счётчик считает только расход по тарифу, купленное его не двигает.
        Assert(counter.AgentTokensToday == 3_000 * K,
            $"the daily counter must count tier usage only, got {counter.AgentTokensToday}");

        var usage = await subs.GetUsageAsync(userId);
        Assert(usage.AgentUsed == 4_000 * K && usage.AgentLimit == 4_000 * K,
            "usage must report tier + purchased spend against the extended budget");

        // Оба пула закрыты: следующий расход не пишется никуда (старое поведение «перелив никуда»).
        await subs.RecordAgentTokensAsync(userId, ConexyModelType.ConexyCoder,
            new LlmTokenUsage(UncachedInput: 1_000 * K));
        var afterFull = await db.UserUsageCounters.FirstAsync(x => x.UserId == userId);
        Assert(afterFull.AgentTokensUsed == 3_000 * K && afterFull.CoderTopUpUsed == 1_000 * K,
            "tokens over both pools must be dropped, not overdrawn");
    }

    // LIMIT_ATOMIC: ленивый сброс окна выполняется в одной инструкции с guard'ом по метке окна, а не
    // записью всей строки из устаревшего снапшота — поэтому начисление не теряется на сбросе.
    private static async Task WindowRotationAsync()
    {
        await using var provider = BuildServices();
        await using var scope = provider.CreateAsyncScope();
        var sp = scope.ServiceProvider;
        var subs = sp.GetRequiredService<ISubscriptionService>();
        var db = sp.GetRequiredService<DbConexy>();

        var userId = await AddUserAsync(sp, SubscriptionTier.Pro);
        await subs.RecordRequestAsync(userId, ConexyModelType.ConexyV1Flash);
        await subs.RecordAgentTokensAsync(userId, ConexyModelType.ConexyCoder, new LlmTokenUsage(UncachedInput: 1_000));

        // Просрочиваем окна ровно так, как это случилось бы по времени.
        var expiredAt = DateTime.UtcNow.AddHours(-1);
        var counter = await db.UserUsageCounters.FirstAsync(x => x.UserId == userId);
        counter.FlashWindowResetAt = expiredAt;
        counter.AgentWindowResetAt = expiredAt;
        counter.AgentDailyResetAt = expiredAt;
        await db.SaveChangesAsync();

        await subs.RecordRequestAsync(userId, ConexyModelType.ConexyV1Flash);
        await subs.RecordAgentTokensAsync(userId, ConexyModelType.ConexyCoder, new LlmTokenUsage(UncachedInput: 1_000));

        var fresh = await db.UserUsageCounters.FirstAsync(x => x.UserId == userId);
        Assert(fresh.FlashRequestsUsed == 1,
            $"the expired flash window must rotate before the charge, got {fresh.FlashRequestsUsed}");
        Assert(fresh.AgentTokensUsed == 1_000 && fresh.AgentTokensToday == 1_000,
            $"the expired agent window must rotate before the charge, got {fresh.AgentTokensUsed}/{fresh.AgentTokensToday}");
        Assert(fresh.FlashWindowResetAt > DateTime.UtcNow && fresh.AgentWindowResetAt > DateTime.UtcNow,
            "the rotated windows must be open again");
    }

    // LIMIT_ATOMIC: настоящая параллельность. Несколько контекстов (как несколько реплик бэкенда)
    // одновременно начисляют расход одному пользователю; счётчик обязан быть точным до лимита и не
    // потерять ни одного начисления ниже лимита. InMemory-база не умеет ExecuteUpdate, поэтому тест
    // идёт на Postgres и пропускается, когда его нет (skip-причина в реестре).
    private static async Task PostgresParallelChargingAsync()
    {
        var databaseName = "subs_atomic_" + Guid.NewGuid().ToString("N");
        try
        {
            await using (var admin = new NpgsqlConnection(AdminConnectionString()))
            {
                await admin.OpenAsync();
                await using var create = admin.CreateCommand();
                create.CommandText = $"CREATE DATABASE {databaseName}";
                await create.ExecuteNonQueryAsync();
            }

            await using var provider = BuildServices(databaseName);
            await using (var schema = provider.CreateAsyncScope())
                await schema.ServiceProvider.GetRequiredService<DbConexy>().Database.EnsureCreatedAsync();

            var userId = await AddUserInNewScopeAsync(provider, SubscriptionTier.Pro);
            await using (var setup = provider.CreateAsyncScope())
            {
                // Строку счётчика создаём заранее: проверяем гонку начисления, а не гонку вставки.
                _ = await setup.ServiceProvider.GetRequiredService<ISubscriptionService>().GetUsageAsync(userId);
            }

            // Фаза 1: 40 параллельных начислений ниже лимита — все обязаны дойти до счётчика.
            await RunParallelAsync(provider, 40,
                subscription => subscription.RecordRequestAsync(userId, ConexyModelType.ConexyV1Flash));
            var afterAllowed = await ReadCounterAsync(provider, userId);
            Assert(afterAllowed.FlashRequestsUsed == 40,
                $"parallel charges below the limit must not lose usage, got {afterAllowed.FlashRequestsUsed}");

            // Фаза 2: ещё 230 попыток при остатке 210 — счётчик встаёт ровно на 250, лишние 20
            // отбиваются guard'ом (лимит ни при каком порядке выполнения не переполняется).
            await RunParallelAsync(provider, 230,
                subscription => subscription.RecordRequestAsync(userId, ConexyModelType.ConexyV1Flash));
            var afterLimit = await ReadCounterAsync(provider, userId);
            Assert(afterLimit.FlashRequestsUsed == 250,
                $"parallel charges must never exceed the flash limit, got {afterLimit.FlashRequestsUsed}");

            // Фаза 2б: просроченное окно под параллельными начислениями — сброс/поворот атомарный,
            // все 7 запросов обязаны попасть в новое окно (никто не обнулил уже начисленное).
            await using (var expire = provider.CreateAsyncScope())
            {
                var db = expire.ServiceProvider.GetRequiredService<DbConexy>();
                var row = await db.UserUsageCounters.SingleAsync(x => x.UserId == userId);
                row.FlashWindowResetAt = DateTime.UtcNow.AddHours(-1);
                await db.SaveChangesAsync();
            }
            await RunParallelAsync(provider, 7,
                subscription => subscription.RecordRequestAsync(userId, ConexyModelType.ConexyV1Flash));
            var afterRotation = await ReadCounterAsync(provider, userId);
            Assert(afterRotation.FlashRequestsUsed == 7,
                $"an expired window must rotate atomically before parallel charges, got {afterRotation.FlashRequestsUsed}");
            Assert(afterRotation.FlashWindowResetAt > DateTime.UtcNow, "the flash window must be open again");

            // Фаза 3: 20 параллельных ходов по 100k = 2M при бюджете 3M — ни один токен не теряется.
            await RunParallelAsync(provider, 20,
                subscription => subscription.RecordAgentTokensAsync(userId, ConexyModelType.ConexyCoder,
                    new LlmTokenUsage(UncachedInput: 100 * K)));
            var afterTokens = await ReadCounterAsync(provider, userId);
            Assert(afterTokens.AgentTokensUsed == 2_000 * K,
                $"parallel token charges below the budget must not lose usage, got {afterTokens.AgentTokensUsed}");

            // Докупленные 1M: следующие 2M billed должны закрыть остаток тарифа (1M) и перелиться
            // в купленное (1M) — и ни один из двух счётчиков не переполняется под параллелью.
            await using (var topUp = provider.CreateAsyncScope())
            {
                var users = topUp.ServiceProvider.GetRequiredService<IUserRepository>();
                var user = (await users.GetByIdAsync(userId))!;
                user.CoderTokenTopUp = 1_000 * K;
                await users.UpdateAsync(user);
            }
            await RunParallelAsync(provider, 20,
                subscription => subscription.RecordAgentTokensAsync(userId, ConexyModelType.ConexyCoder,
                    new LlmTokenUsage(UncachedInput: 100 * K)));
            var afterCap = await ReadCounterAsync(provider, userId);
            Assert(afterCap.AgentTokensUsed == 3_000 * K && afterCap.CoderTopUpUsed == 1_000 * K,
                $"parallel token charges must cap the tier budget and spill into the purchased pool, " +
                $"got {afterCap.AgentTokensUsed} (top-up {afterCap.CoderTopUpUsed})");

            // Фаза 4: атомарный сброс тарифных счётчиков сохраняет расход купленных токенов.
            await using (var flag = provider.CreateAsyncScope())
            {
                var users = flag.ServiceProvider.GetRequiredService<IUserRepository>();
                var user = (await users.GetByIdAsync(userId))!;
                user.LimitResetAvailable = true;
                await users.UpdateAsync(user);
            }
            await using (var reset = provider.CreateAsyncScope())
                _ = await reset.ServiceProvider.GetRequiredService<ISubscriptionService>().ResetLimitsAsync(userId);
            var afterReset = await ReadCounterAsync(provider, userId);
            Assert(afterReset.AgentTokensUsed == 0
                && afterReset.FlashRequestsUsed == 0 && afterReset.CoworkRequestsUsed == 0,
                "the reset must clear the plan counters atomically");
            Assert(afterReset.CoderTopUpUsed == afterCap.CoderTopUpUsed,
                $"reset changed purchased usage from {afterCap.CoderTopUpUsed} to {afterReset.CoderTopUpUsed}");

            // Фаза 5: у нового пользователя строки счётчика ещё нет — параллельные первые начисления
            // гоняются не только за инкремент, но и за вставку строки. Проигравший вставку не имеет
            // права затирать уже начисленное на строке победителя, поэтому все 12 обязаны досчитаться.
            var freshUserId = await AddUserInNewScopeAsync(provider, SubscriptionTier.Pro);
            await RunParallelAsync(provider, 12,
                subscription => subscription.RecordRequestAsync(freshUserId, ConexyModelType.ConexyV1Flash));
            var freshCounter = await ReadCounterAsync(provider, freshUserId);
            Assert(freshCounter.FlashRequestsUsed == 12,
                $"parallel first charges on a brand-new row must not lose usage, got {freshCounter.FlashRequestsUsed}");

            // Фаза 6: параллельные ДОПУСКИ Cowork (агентский путь) не переливают квоту: у Pro она 2.
            // Допуск — атомарный инкремент с guard'ом в WHERE, поэтому ровно два запуска получают
            // «Allowed», остальные — «LimitExceeded», а счётчик встаёт ровно на лимит.
            var admitUserId = await AddUserInNewScopeAsync(provider, SubscriptionTier.Pro);
            await using (var seed = provider.CreateAsyncScope())
                _ = await seed.ServiceProvider.GetRequiredService<ISubscriptionService>().GetUsageAsync(admitUserId);
            var admissions = await RunParallelAdmissionsAsync(provider, 8, admitUserId);
            var allowedAdmissions = admissions.Count(d => d.Kind == UsageDecisionKind.Allowed);
            Assert(allowedAdmissions == 2,
                $"parallel Cowork admissions must admit exactly the request limit, got {allowedAdmissions}");
            Assert(admissions.Count(d => d.Kind == UsageDecisionKind.LimitExceeded) == 6,
                "the remaining parallel admissions must be refused with the limit decision");
            var admitCounter = await ReadCounterAsync(provider, admitUserId);
            Assert(admitCounter.CoworkRequestsUsed == 2,
                $"parallel admissions must never exceed the limit, got {admitCounter.CoworkRequestsUsed}");
        }
        finally
        {
            try
            {
                await using var admin = new NpgsqlConnection(AdminConnectionString());
                await admin.OpenAsync();
                await using var drop = admin.CreateCommand();
                drop.CommandText = $"DROP DATABASE IF EXISTS {databaseName} WITH (FORCE)";
                await drop.ExecuteNonQueryAsync();
            }
            catch
            {
                // Best-effort cleanup; never mask the original test result.
            }
        }
    }

    private static string AdminConnectionString() =>
        "Host=localhost;Port=5433;Database=postgres;Username=postgres;Password=postgres";

    private static string TestConnectionString(string databaseName) =>
        // Keep 230 concurrent charge attempts without exhausting the shared local PostgreSQL server.
        $"Host=localhost;Port=5433;Database={databaseName};Username=postgres;Password=postgres;Maximum Pool Size=32";

    /// <summary>Skip-причина для тестов, которым нужен реальный Postgres из docker-compose.</summary>
    private static string? PostgresSkipReason()
    {
        try
        {
            using var connection = new NpgsqlConnection(AdminConnectionString());
            connection.Open();
            return null;
        }
        catch
        {
            return "requires Postgres on localhost:5433 (docker compose up)";
        }
    }

    private static async Task<Guid> AddUserInNewScopeAsync(ServiceProvider provider, SubscriptionTier tier)
    {
        await using var scope = provider.CreateAsyncScope();
        return await AddUserAsync(scope.ServiceProvider, tier);
    }

    private static async Task RunParallelAsync(
        ServiceProvider provider,
        int count,
        Func<ISubscriptionService, Task> charge)
    {
        var tasks = new Task[count];
        for (var i = 0; i < count; i++)
        {
            tasks[i] = Task.Run(async () =>
            {
                await using var scope = provider.CreateAsyncScope();
                await charge(scope.ServiceProvider.GetRequiredService<ISubscriptionService>());
            });
        }

        await Task.WhenAll(tasks);
    }

    private static async Task<UserUsageCounterEntity> ReadCounterAsync(ServiceProvider provider, Guid userId)
    {
        await using var scope = provider.CreateAsyncScope();
        var db = scope.ServiceProvider.GetRequiredService<DbConexy>();
        return await db.UserUsageCounters.AsNoTracking().SingleAsync(x => x.UserId == userId);
    }

    /// <summary>Параллельные допуски агентских запусков: каждый в своём scope (как реплики бэкенда).</summary>
    private static async Task<UsageDecision[]> RunParallelAdmissionsAsync(
        ServiceProvider provider,
        int count,
        Guid userId)
    {
        var decisions = new UsageDecision[count];
        var tasks = new Task[count];
        for (var i = 0; i < count; i++)
        {
            var index = i;
            tasks[index] = Task.Run(async () =>
            {
                await using var scope = provider.CreateAsyncScope();
                decisions[index] = await scope.ServiceProvider.GetRequiredService<ISubscriptionService>()
                    .AdmitAgentRunAsync(userId, ConexyModelType.ConexyCowork);
            });
        }

        await Task.WhenAll(tasks);
        return decisions;
    }
}
