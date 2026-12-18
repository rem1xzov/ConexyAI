using Microsoft.Extensions.Configuration;
using System.Net;
using System.Runtime.CompilerServices;
using ConexyAI.Configuration;
using ConexyAI.DbContext;
using ConexyAI.Entity;
using ConexyAI.Model;
using ConexyAI.Repository;
using ConexyAI.Service;
using ConexyAI.Service.Payments;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Diagnostics;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Options;
using Npgsql;

// YOOKASSA: добавлено 2026-09-27
/// <summary>
/// Приём платежей: проверка источника вебхука по IP, выдача тарифа только после подтверждения через
/// API и учёт срока оплаты. Логика проверяется на подставном клиенте ЮKassa и БД в памяти, без сети.
/// </summary>
internal static class PaymentTests
{
    [ModuleInitializer]
    internal static void Register()
    {
        TestRegistry.Add("payments: YooKassa notification IPs are matched by subnet", NotificationIpsAsync);
        TestRegistry.Add("payments: a confirmed payment grants the tier and extends the expiry", GrantsTierAsync);
        TestRegistry.Add("payments: legacy Max invoice grants Max without rewriting history", LegacyMaxInvoiceAsync);
        TestRegistry.Add("payments: old environment overrides survive Max rename", LegacyConfigurationAsync);
        TestRegistry.Add("payments: expired new checkout reuses pending legacy invoice", PendingLegacyCheckoutAsync);
        TestRegistry.Add("payments: an unconfirmed payment grants nothing", UnconfirmedGrantsNothingAsync);
        TestRegistry.Add("payments: an expired paid tier falls back to Free", ExpiredTierAsync);
        TestRegistry.Add("payments: the summary returns only successful payments inside the period", SummaryPeriodAsync);
        // YOOKASSA_MULTIDOMAIN: покупка с conexy.ru должна возвращать на conexy.ru.
        TestRegistry.Add("payments: the return url follows the domain the buyer used", ReturnUrlFollowsDomainAsync);
        // SEC_PAYMENT_ATOMIC: оплаченный доступ применяется к ТЕКУЩЕЙ строке пользователя одним UPDATE,
        // поэтому второй платёж продлевает срок, а не затирает первый (и не теряет оплату).
        TestRegistry.Add(
            "payments: a second payment extends the expiry instead of overwriting it", SecondPaymentExtendsAsync);
        TestRegistry.Add("payments: an active higher tier survives buying a lower one", HigherTierKeptAsync);
        TestRegistry.Add("payments: token top-ups accumulate in the right pool", TokenTopUpsAccumulateAsync);
        // Настоящая гонка двух разных платежей проверяется только на Postgres (InMemory не умеет UPDATE).
        TestRegistry.Add(
            "payments SEC_PAYMENT_ATOMIC: parallel payments on Postgres never lose a grant",
            PostgresParallelPaymentsAsync,
            PostgresSkipReason);
        TestRegistry.Add("payments: grant failure rolls back both entitlement and payment on Postgres",
            PostgresGrantRollbackAsync, PostgresSkipReason);
    }

    private static void Assert(bool condition, string message) => TestRegistry.Assert(condition, message);

    private static Task NotificationIpsAsync()
    {
        var settings = new YooKassaSettings { NotificationIpRanges = "185.32.187.0/24, 10.0.0.5" };

        Assert(settings.IsNotificationIpAllowed(IPAddress.Parse("185.32.187.10")), "an address inside the /24 must pass");
        Assert(!settings.IsNotificationIpAllowed(IPAddress.Parse("185.32.188.10")), "an address outside the /24 must fail");
        Assert(settings.IsNotificationIpAllowed(IPAddress.Parse("10.0.0.5")), "a single address without a prefix must match exactly");
        Assert(!settings.IsNotificationIpAllowed(IPAddress.Parse("10.0.0.6")), "a neighbouring single address must not match");
        // IPv4-mapped IPv6 is what a dual-stack listener reports; it must be unwrapped, not rejected.
        Assert(settings.IsNotificationIpAllowed(IPAddress.Parse("::ffff:185.32.187.10")), "an IPv4-mapped address must be unwrapped");

        var empty = new YooKassaSettings { NotificationIpRanges = "" };
        Assert(empty.IsNotificationIpAllowed(IPAddress.Parse("1.2.3.4")), "an empty allowlist disables the check");

        return Task.CompletedTask;
    }

    private static async Task GrantsTierAsync()
    {
        var dbName = "payments_" + Guid.NewGuid().ToString("N");
        await using var context = NewContext(dbName);
        var userId = Guid.NewGuid();
        context.Users.Add(new User { Id = userId, SubscriptionTier = SubscriptionTier.Free });
        await context.SaveChangesAsync();

        var payments = new PaymentRepository(context);
        var payment = new PaymentEntity
        {
            UserId = userId,
            PlanId = "Pro",
            Tier = "Pro",
            Months = 1,
            AmountRub = 990,
            ProviderPaymentId = "pay_1",
            Status = "pending",
            IdempotenceKey = "key_1",
        };
        await payments.AddAsync(payment);

        var service = NewService(context, new FakeYooKassa { Status = "succeeded" });
        await service.HandleNotificationAsync("payment.succeeded", "pay_1", "succeeded");

        var user = await context.Users.FindAsync(userId);
        Assert(user!.SubscriptionTier == SubscriptionTier.Pro, $"the tier must be granted, got {user.SubscriptionTier}");
        Assert(user.SubscriptionExpiresAt is not null, "the expiry must be set");

        var firstExpiry = user.SubscriptionExpiresAt!.Value;
        Assert(firstExpiry > DateTime.UtcNow.AddDays(27), $"a one-month plan must last ~a month, got {firstExpiry:u}");

        var stored = await payments.GetByProviderIdAsync("pay_1");
        Assert(stored!.ActivatedAt is not null, "the payment must be marked activated");

        // Повторная доставка того же уведомления не должна продлевать срок второй раз.
        await service.HandleNotificationAsync("payment.succeeded", "pay_1", "succeeded");
        var afterRepeat = (await context.Users.FindAsync(userId))!.SubscriptionExpiresAt;
        Assert(afterRepeat == firstExpiry, "a repeated notification must not extend the subscription again");
    }

    private static async Task LegacyMaxInvoiceAsync()
    {
        const string oldName = "ProMax";
        Assert((int)SubscriptionTier.Max == 3, "the ordinal must remain unchanged");
        Assert(SubscriptionTierNames.FromStorage(oldName) == SubscriptionTier.Max, "historic rows must load");
        var catalog = new PaymentPlansOptions();
        catalog.Plans["Max"] = new PaymentPlan { Tier = "Max", AmountRub = 1590 };
        Assert(catalog.Find(oldName) == catalog.Find("Max"), "old clients must get the same price");
        await using var db = NewContext("legacy_max_" + Guid.NewGuid().ToString("N"));
        var id = Guid.NewGuid();
        db.Users.Add(new User { Id = id, SubscriptionTier = SubscriptionTier.Free });
        await db.SaveChangesAsync();
        var payments = new PaymentRepository(db);
        await payments.AddAsync(new PaymentEntity
        {
            UserId = id, PlanId = oldName, Tier = oldName, Months = 1, AmountRub = 1590,
            ProviderPaymentId = "legacy_pay", IdempotenceKey = "legacy_key", Status = "pending"
        });
        var service = NewService(db, new FakeYooKassa { Status = "succeeded" });
        await service.HandleNotificationAsync("payment.succeeded", "legacy_pay", "succeeded");
        Assert((await db.Users.FindAsync(id))!.SubscriptionTier == SubscriptionTier.Max, "old invoices must grant Max");
        var stored = await payments.GetByProviderIdAsync("legacy_pay");
        Assert(stored!.PlanId == oldName && stored.ActivatedAt != null, "preserve invoice identity and activation");
    }

    private static Task LegacyConfigurationAsync()
    {
        var config = new Microsoft.Extensions.Configuration.ConfigurationBuilder()
            .AddInMemoryCollection(new Dictionary<string, string?>
            {
                ["PaymentPlans:Plans:Max:AmountRub"] = "1590", ["PaymentPlans:Plans:Max:Tier"] = "Max",
                ["PaymentPlans:Plans:Max:Months"] = "1", ["SubscriptionLimits:Max:AgentTokenBudget"] = "400",
            })
            .AddInMemoryCollection(new Dictionary<string, string?>
            {
                ["PaymentPlans:Plans:ProMax:AmountRub"] = "1500",
                ["SubscriptionLimits:ProMax:AgentTokenBudget"] = "500",
                ["SubscriptionLimits:Max:AgentTokenBudget"] = "600",
                ["SubscriptionLimits:ProMax:FlashRequestsPerWindow"] = "33",
            }).Build();
        var plans = new PaymentPlansOptions();
        config.GetSection("PaymentPlans").Bind(plans);
        MaxPlanConfiguration.Apply(config, plans);
        Assert(plans.Find("ProMax") is { AmountRub: 1500, Months: 1, Tier: "Max" }, "respect legacy price override");
        var limits = new SubscriptionLimitsOptions();
        config.GetSection("SubscriptionLimits").Bind(limits);
        MaxPlanConfiguration.Apply(config, limits);
        Assert(limits.Max.AgentTokenBudget == 600 && limits.Max.FlashRequestsPerWindow == 33, "merge quotas by provider priority");
        return Task.CompletedTask;
    }

    private static async Task PendingLegacyCheckoutAsync()
    {
        await using var db = NewContext("legacy_max_pending_" + Guid.NewGuid().ToString("N"));
        var id = Guid.NewGuid();
        db.Users.Add(new User { Id = id, SubscriptionTier = SubscriptionTier.Free });
        await db.SaveChangesAsync();
        var payments = new PaymentRepository(db);
        foreach (var name in new[] { "Max", "ProMax" })
            await payments.AddAsync(new PaymentEntity
            {
                UserId = id, PlanId = name, Tier = name, AmountRub = 1590, Months = 1,
                ProviderPaymentId = name, IdempotenceKey = name, Status = "pending",
            });
        var provider = new FakeYooKassa { OverridePayment = key => key == "Max"
            ? new(key, "canceled", null) : new(key, "pending", "https://example.test/legacy") };
        var service = NewService(db, provider);
        var checkout = await service.CreateAsync(id, "ProMax");
        Assert(checkout.PlanId == "Max" && checkout.ConfirmationUrl == "https://example.test/legacy", "reuse live legacy URL and display Max");
        Assert(await db.Payments.CountAsync() == 2, "do not create a third checkout");
    }

    private static async Task UnconfirmedGrantsNothingAsync()
    {
        var dbName = "payments_" + Guid.NewGuid().ToString("N");
        await using var context = NewContext(dbName);
        var userId = Guid.NewGuid();
        context.Users.Add(new User { Id = userId, SubscriptionTier = SubscriptionTier.Free });
        await context.SaveChangesAsync();

        var payments = new PaymentRepository(context);
        var payment = new PaymentEntity
        {
            UserId = userId,
            PlanId = "Max",
            Tier = "Max",
            Months = 1,
            AmountRub = 1590,
            ProviderPaymentId = "pay_2",
            Status = "pending",
            IdempotenceKey = "key_2",
        };
        await payments.AddAsync(payment);

        // Вебхук утверждает "succeeded", но API отвечает иначе — верить вебхуку нельзя.
        var service = NewService(context, new FakeYooKassa { Status = "pending" });
        await service.HandleNotificationAsync("payment.succeeded", "pay_2", "succeeded");
        Assert((await service.GetStatusAsync(userId, payment.Id))?.Status == "pending",
            "the payment status endpoint must not report an unconfirmed notification as successful");

        var user = await context.Users.FindAsync(userId);
        Assert(user!.SubscriptionTier == SubscriptionTier.Free, "an unconfirmed payment must not grant a tier");
        Assert(user.SubscriptionExpiresAt is null, "an unconfirmed payment must not set an expiry");
    }

    private static async Task ExpiredTierAsync()
    {
        var dbName = "payments_" + Guid.NewGuid().ToString("N");
        await using var context = NewContext(dbName);
        var userId = Guid.NewGuid();
        context.Users.Add(new User
        {
            Id = userId,
            SubscriptionTier = SubscriptionTier.Pro,
            SubscriptionExpiresAt = DateTime.UtcNow.AddDays(-1),
        });
        await context.SaveChangesAsync();

        var users = new UserRepository(context);
        var limits = new SubscriptionLimitsOptions
        {
            Free = new TierLimits { FlashRequestsPerWindow = 100, ProRequestsPerWindow = 20, AgentTokenBudget = 200_000 },
            Pro = new TierLimits { FlashRequestsPerWindow = 250, ProRequestsPerWindow = 150, AgentTokenBudget = 1_000_000, CoworkEnabled = true },
        };
        var service = new SubscriptionService(
            new UsageRepository(context),
            users,
            Options.Create(limits));

        var usage = await service.GetUsageAsync(userId);
        Assert(usage.Tier == "Free", $"an expired paid tier must read as Free, got {usage.Tier}");
        Assert(usage.AgentLimit == 200_000, $"the free agent budget must apply after expiry, got {usage.AgentLimit}");
    }

    private static async Task SummaryPeriodAsync()
    {
        var dbName = "payments_" + Guid.NewGuid().ToString("N");
        await using var context = NewContext(dbName);
        var userId = Guid.NewGuid();
        context.Users.Add(new User { Id = userId, Email = "buyer@example.com" });
        await context.SaveChangesAsync();

        var payments = new PaymentRepository(context);
        var from = new DateTime(2026, 9, 27, 0, 0, 0, DateTimeKind.Utc);
        var toExclusive = from.AddDays(1);

        async Task Add(string providerId, DateTime? paidAt, int amount)
        {
            await payments.AddAsync(new PaymentEntity
            {
                UserId = userId,
                PlanId = "Pro",
                Tier = "Pro",
                Months = 1,
                AmountRub = amount,
                ProviderPaymentId = providerId,
                Status = paidAt is null ? "pending" : "succeeded",
                IdempotenceKey = "key_" + providerId,
                PaidAt = paidAt,
            });
        }

        await Add("pay_lower", from, 990);                        // ровно начало периода — входит
        await Add("pay_middle", from.AddHours(12), 1590);         // внутри периода — входит
        await Add("pay_upper", toExclusive, 590);                // ровно конец (исключающий) — не входит
        await Add("pay_unpaid", null, 590);                      // не оплачен — не входит

        var rows = await payments.GetSucceededForPeriodAsync(from, toExclusive);
        Assert(rows.Count == 2, $"only the two successful payments inside the period must return, got {rows.Count}");
        Assert(rows.Sum(r => r.AmountRub) == 2580, $"the total must add up, got {rows.Sum(r => r.AmountRub)}");
        Assert(rows[0].PaidAt <= rows[1].PaidAt, "rows must be ordered by payment time");
        Assert(rows.All(r => r.Email == "buyer@example.com"), "the buyer email must be resolved for every row");
    }

    private static async Task ReturnUrlFollowsDomainAsync()
    {
        var dbName = "payments_" + Guid.NewGuid().ToString("N");
        await using var context = NewContext(dbName);
        var firstUser = Guid.NewGuid();
        var secondUser = Guid.NewGuid();
        context.Users.Add(new User { Id = firstUser, Email = "buyer@example.com", SubscriptionTier = SubscriptionTier.Free });
        context.Users.Add(new User { Id = secondUser, Email = "buyer2@example.com", SubscriptionTier = SubscriptionTier.Free });
        await context.SaveChangesAsync();

        var client = new FakeYooKassa();
        var service = NewService(context, client);

        // Покупка на новом домене — возврат туда же, где человек платит (его cookie и сессия).
        await service.CreateAsync(firstUser, "Pro", default, "https://conexy.ru/");
        Assert(client.LastReturnUrl?.StartsWith("https://conexy.ru/?payment=return&pid=", StringComparison.Ordinal) == true,
            $"the return url must stay on the buying domain, got {client.LastReturnUrl}");

        // Без подсказки о домене остаётся настроенный канонический адрес.
        await service.CreateAsync(secondUser, "Max", default);
        Assert(client.LastReturnUrl?.StartsWith("https://conexyai.ru/?payment=return&pid=", StringComparison.Ordinal) == true,
            $"without a hint the configured base must be used, got {client.LastReturnUrl}");
    }

    // SEC_PAYMENT_ATOMIC: второй оплаченный месяц обязан ПРИБАВИТЬСЯ к уже оплаченному сроку. Старая
    // выдача считала новый срок по копии пользователя, прочитанной до записи, поэтому при двух
    // параллельных платежах один из них терялся (last write wins). Теперь продление — один UPDATE по
    // текущей строке, поэтому даже последовательные платежи складываются, а не перезаписываются.
    private static async Task SecondPaymentExtendsAsync()
    {
        var dbName = "payments_" + Guid.NewGuid().ToString("N");
        await using var context = NewContext(dbName);
        var userId = Guid.NewGuid();
        context.Users.Add(new User { Id = userId, SubscriptionTier = SubscriptionTier.Free });
        await context.SaveChangesAsync();

        var payments = new PaymentRepository(context);
        await AddSubscriptionPaymentAsync(payments, userId, "pay_ext_1", "Pro", 1);
        await AddSubscriptionPaymentAsync(payments, userId, "pay_ext_2", "Pro", 1);

        // Один сервис — как две последовательные доставки вебхука; гонка проверяется отдельным
        // Postgres-тестом ниже.
        var service = NewService(context, new FakeYooKassa { Status = "succeeded" });
        var before = DateTime.UtcNow;
        await service.HandleNotificationAsync("payment.succeeded", "pay_ext_1", "succeeded");

        var firstExpiry = (await context.Users.FindAsync(userId))!.SubscriptionExpiresAt!.Value;
        Assert(firstExpiry > before.AddMonths(1).AddMinutes(-1) && firstExpiry < before.AddMonths(1).AddMinutes(1),
            $"a one-month payment must add about a month, got {firstExpiry:u}");

        // Другой платёж: срок продлевается от уже оплаченного, а не считается заново от «сейчас».
        await service.HandleNotificationAsync("payment.succeeded", "pay_ext_2", "succeeded");

        var user = (await context.Users.FindAsync(userId))!;
        var secondExpiry = user.SubscriptionExpiresAt!.Value;
        var expected = firstExpiry.AddMonths(1);
        Assert(Math.Abs((secondExpiry - expected).TotalMinutes) < 1,
            $"the second payment must extend from the paid expiry, expected ~{expected:u}, got {secondExpiry:u}");
        Assert(user.SubscriptionTier == SubscriptionTier.Pro, $"the tier must stay Pro, got {user.SubscriptionTier}");
        Assert(user.LimitResetAvailable, "a Pro payment must grant the one-shot limit reset");

        var storedFirst = await payments.GetByProviderIdAsync("pay_ext_1");
        var storedSecond = await payments.GetByProviderIdAsync("pay_ext_2");
        Assert(storedFirst!.ActivatedAt is not null && storedSecond!.ActivatedAt is not null,
            "both payments must be marked activated");
    }

    // SEC_PAYMENT_ATOMIC: активный более высокий тариф разовой покупкой младшего не понижается, но срок
    // при этом всё равно продлевается.
    private static async Task HigherTierKeptAsync()
    {
        var dbName = "payments_" + Guid.NewGuid().ToString("N");
        await using var context = NewContext(dbName);
        var userId = Guid.NewGuid();
        var paidUntil = DateTime.UtcNow.AddDays(20);
        context.Users.Add(new User
        {
            Id = userId,
            SubscriptionTier = SubscriptionTier.Pro,
            SubscriptionExpiresAt = paidUntil,
        });
        await context.SaveChangesAsync();

        var payments = new PaymentRepository(context);
        await AddSubscriptionPaymentAsync(payments, userId, "pay_go", "Go", 1);
        await NewService(context, new FakeYooKassa { Status = "succeeded" })
            .HandleNotificationAsync("payment.succeeded", "pay_go", "succeeded");

        var user = (await context.Users.FindAsync(userId))!;
        var expected = paidUntil.AddMonths(1);
        Assert(user.SubscriptionTier == SubscriptionTier.Pro,
            $"an active higher tier must not be downgraded by a lower purchase, got {user.SubscriptionTier}");
        Assert(user.SubscriptionExpiresAt is { } expires && Math.Abs((expires - expected).TotalMinutes) < 1,
            $"the lower-tier purchase must still extend the paid access, got {user.SubscriptionExpiresAt:u}");
        Assert(user.LimitResetAvailable, "the resulting Pro tier must keep the limit reset grant");
    }

    // SEC_PAYMENT_ATOMIC / TOKEN_TOPUP: докупки — инкременты в самой БД, поэтому складываются в своём пуле
    // и не превращают пользователя в подписчика (тариф и срок не трогаются).
    private static async Task TokenTopUpsAccumulateAsync()
    {
        var dbName = "payments_" + Guid.NewGuid().ToString("N");
        await using var context = NewContext(dbName);
        var userId = Guid.NewGuid();
        context.Users.Add(new User { Id = userId, SubscriptionTier = SubscriptionTier.Free });
        await context.SaveChangesAsync();

        var payments = new PaymentRepository(context);
        await AddTokenPaymentAsync(payments, userId, "pay_tok_1", "Coder", 1_000_000);
        await AddTokenPaymentAsync(payments, userId, "pay_tok_2", "Coder", 2_000_000);
        await AddTokenPaymentAsync(payments, userId, "pay_tok_3", "Cowork", 500_000);

        var service = NewService(context, new FakeYooKassa { Status = "succeeded" });
        foreach (var providerId in new[] { "pay_tok_1", "pay_tok_2", "pay_tok_3" })
            await service.HandleNotificationAsync("payment.succeeded", providerId, "succeeded");

        var user = (await context.Users.FindAsync(userId))!;
        Assert(user.CoderTokenTopUp == 3_000_000,
            $"Coder top-ups must accumulate by increment, got {user.CoderTokenTopUp}");
        Assert(user.CoworkTokenTopUp == 500_000,
            $"Cowork top-ups must land in their own pool, got {user.CoworkTokenTopUp}");
        Assert(user.SubscriptionTier == SubscriptionTier.Free && user.SubscriptionExpiresAt is null,
            "a token top-up must not grant a subscription");
    }

    // SEC_PAYMENT_ATOMIC: настоящая параллельность. Два разных платежа одному пользователю выдаются
    // одновременно разными репликами (разные контексты). Каждый обязан продлить доступ своей покупкой:
    // со старым read-modify-write один платёж затирал другой и оплаченный срок терялся. InMemory не умеет
    // атомарный UPDATE, поэтому тест идёт на Postgres и пропускается, когда его нет.
    private static async Task PostgresParallelPaymentsAsync()
    {
        var databaseName = "payments_atomic_" + Guid.NewGuid().ToString("N");
        try
        {
            await using (var admin = new NpgsqlConnection(AdminConnectionString()))
            {
                await admin.OpenAsync();
                await using var create = admin.CreateCommand();
                create.CommandText = $"CREATE DATABASE {databaseName}";
                await create.ExecuteNonQueryAsync();
            }

            var userId = Guid.NewGuid();
            await using (var schema = NewNpgsqlContext(databaseName))
            {
                await schema.Database.EnsureCreatedAsync();
                schema.Users.Add(new User { Id = userId, SubscriptionTier = SubscriptionTier.Free });
                await schema.SaveChangesAsync();
                var payments = new PaymentRepository(schema);
                await AddSubscriptionPaymentAsync(payments, userId, "pay_par_1", "Pro", 1);
                await AddSubscriptionPaymentAsync(payments, userId, "pay_par_2", "Max", 1);
            }

            // Два «бэкенда»: свои контексты, каждый выдаёт свой платёж одновременно.
            await using var first = NewNpgsqlContext(databaseName);
            await using var second = NewNpgsqlContext(databaseName);
            var firstService = NewService(first, new FakeYooKassa { Status = "succeeded" });
            var secondService = NewService(second, new FakeYooKassa { Status = "succeeded" });
            await Task.WhenAll(
                firstService.HandleNotificationAsync("payment.succeeded", "pay_par_1", "succeeded"),
                secondService.HandleNotificationAsync("payment.succeeded", "pay_par_2", "succeeded"));

            await using var verify = NewNpgsqlContext(databaseName);
            var user = await verify.Users.AsNoTracking().SingleAsync(u => u.Id == userId);
            Assert(user.SubscriptionTier == SubscriptionTier.Max,
                $"the higher purchased tier must win regardless of order, got {user.SubscriptionTier}");
            Assert(user.SubscriptionExpiresAt is { } expires && expires > DateTime.UtcNow.AddMonths(2).AddMinutes(-1),
                $"both parallel payments must extend the paid access, got {user.SubscriptionExpiresAt:u}");
            Assert(user.LimitResetAvailable, "a Pro+ payment must grant the limit reset");
            var activated = await verify.Payments.AsNoTracking().CountAsync(p => p.ActivatedAt != null);
            Assert(activated == 2, $"both parallel payments must be activated, got {activated}");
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

    private static async Task PostgresGrantRollbackAsync()
    {
        var databaseName = "payments_rollback_" + Guid.NewGuid().ToString("N");
        try
        {
            await using (var admin = new NpgsqlConnection(AdminConnectionString()))
            {
                await admin.OpenAsync();
                await using var create = admin.CreateCommand();
                create.CommandText = $"CREATE DATABASE {databaseName}";
                await create.ExecuteNonQueryAsync();
            }

            var userId = Guid.NewGuid();
            Guid paymentId;
            await using (var db = NewNpgsqlContext(databaseName))
            {
                await db.Database.EnsureCreatedAsync();
                db.Users.Add(new User { Id = userId });
                await db.SaveChangesAsync();
                var payments = new PaymentRepository(db);
                await AddTokenPaymentAsync(payments, userId, "rollback", "Coder", 100_000);
                paymentId = (await payments.GetByProviderIdAsync("rollback"))!.Id;
                try
                {
                    await payments.TryActivateAsync(paymentId, DateTime.UtcNow, async ct =>
                    {
                        Assert(await new UserRepository(db).AddTokenTopUpAsync(userId, false, 100_000, ct),
                            "the intermediate update must run before simulated failure");
                        throw new InvalidOperationException("simulated failure before commit");
                    });
                    Assert(false, "grant failure must propagate");
                }
                catch (InvalidOperationException ex) when (ex.Message == "simulated failure before commit") { }
            }

            await using var verify = NewNpgsqlContext(databaseName);
            var ungranted = await verify.Payments.AsNoTracking().SingleAsync(p => p.Id == paymentId);
            Assert(ungranted.ActivatedAt is null && ungranted.PaidAt is null && ungranted.Status == "pending",
                "a failed grant must leave no visible activation or payment success");
            Assert(await verify.Users.Where(u => u.Id == userId).Select(u => u.CoderTokenTopUp).SingleAsync() == 0,
                "the intermediate token grant must be rolled back");

            var service = NewService(verify, new FakeYooKassa { Status = "succeeded" });
            await service.HandleNotificationAsync("payment.succeeded", "rollback", "succeeded");
            await service.HandleNotificationAsync("payment.succeeded", "rollback", "succeeded");
            Assert((await service.GetStatusAsync(userId, paymentId))?.Status == "succeeded",
                "the committed activation must now report success");
            Assert(await verify.Users.Where(u => u.Id == userId).Select(u => u.CoderTokenTopUp).SingleAsync() == 100_000,
                "retry credits the top-up once");
        }
        finally
        {
            await using var admin = new NpgsqlConnection(AdminConnectionString());
            await admin.OpenAsync();
            await using var drop = admin.CreateCommand();
            drop.CommandText = $"DROP DATABASE IF EXISTS {databaseName} WITH (FORCE)";
            await drop.ExecuteNonQueryAsync();
        }
    }

    private static Task AddSubscriptionPaymentAsync(
        PaymentRepository payments, Guid userId, string providerId, string tier, int months) =>
        payments.AddAsync(new PaymentEntity
        {
            UserId = userId,
            PlanId = tier,
            Tier = tier,
            Months = months,
            AmountRub = 990,
            ProviderPaymentId = providerId,
            Status = "pending",
            IdempotenceKey = "key_" + providerId,
        });

    private static Task AddTokenPaymentAsync(
        PaymentRepository payments, Guid userId, string providerId, string pool, long amount) =>
        payments.AddAsync(new PaymentEntity
        {
            UserId = userId,
            PlanId = "Token" + pool,
            Tier = string.Empty,
            Months = 1,
            AmountRub = 199,
            Kind = PaymentPlanKind.Token,
            Pool = pool,
            TokenAmount = amount,
            ProviderPaymentId = providerId,
            Status = "pending",
            IdempotenceKey = "key_" + providerId,
        });

    private static string AdminConnectionString() =>
        Environment.GetEnvironmentVariable("PAYMENTS_TEST_PG")
        ?? Environment.GetEnvironmentVariable("PODS_TEST_PG")
        ?? "Host=localhost;Port=5433;Database=postgres;Username=postgres;Password=postgres";

    private static string TestConnectionString(string databaseName) =>
        new NpgsqlConnectionStringBuilder(AdminConnectionString()) { Database = databaseName }.ConnectionString;

    private static DbConexy NewNpgsqlContext(string databaseName) =>
        new(new DbContextOptionsBuilder<DbConexy>().UseNpgsql(TestConnectionString(databaseName))
            .ConfigureWarnings(w => w.Ignore(CoreEventId.ManyServiceProvidersCreatedWarning)).Options);

    // Skip-причина для тестов, которым нужен реальный Postgres из docker-compose.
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

    private static DbConexy NewContext(string dbName) =>
        new(new DbContextOptionsBuilder<DbConexy>().UseTestDatabase(dbName).Options);

    private static PaymentService NewService(DbConexy context, IYooKassaClient client) =>
        new(
            client,
            new PaymentRepository(context),
            new UserRepository(context),
            Options.Create(new PaymentPlansOptions
            {
                Plans = new Dictionary<string, PaymentPlan>(StringComparer.OrdinalIgnoreCase)
                {
                    ["Pro"] = new() { Tier = "Pro", AmountRub = 990, Months = 1, Title = "Тариф Pro на 1 месяц" },
                    ["Max"] = new() { Tier = "Max", AmountRub = 1590, Months = 1, Title = "Тариф Max на 1 месяц" },
                },
            }),
            Options.Create(new YooKassaSettings { ShopId = "shop", SecretKey = "secret" }),
            NullLogger<PaymentService>.Instance);

    /// <summary>Подставной клиент ЮKassa: создаёт платёж и отдаёт заранее заданный статус.</summary>
    private sealed class FakeYooKassa : IYooKassaClient
    {
        public Func<string, YooKassaPayment>? OverridePayment { get; set; }
        public string Status { get; set; } = "succeeded";

        /// <summary>Адрес возврата последнего созданного платежа — проверяется в тесте доменов.</summary>
        public string? LastReturnUrl { get; private set; }

        public bool IsConfigured => true;

        public Task<YooKassaPayment> CreatePaymentAsync(
            YooKassaPaymentRequest request, string idempotenceKey, CancellationToken ct = default)
        {
            LastReturnUrl = request.ReturnUrl;
            return Task.FromResult(new YooKassaPayment("pay_created_" + Guid.NewGuid().ToString("N"), "pending", "https://pay.example/1"));
        }

        public Task<YooKassaPayment?> GetPaymentAsync(string paymentId, CancellationToken ct = default) =>
            Task.FromResult<YooKassaPayment?>(OverridePayment?.Invoke(paymentId) ?? new YooKassaPayment(paymentId, Status, null));
    }
}
