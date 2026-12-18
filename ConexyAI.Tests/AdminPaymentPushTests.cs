using System.Collections.Concurrent;
using System.Net;
using System.Runtime.CompilerServices;
using System.Text;
using System.Text.Json;
using ConexyAI.Configuration;
using ConexyAI.Controller;
using ConexyAI.DbContext;
using ConexyAI.Entity;
using ConexyAI.Repository;
using ConexyAI.Service.Payments;
using ConexyAI.Service.Push;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Mvc;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Diagnostics;
using Microsoft.EntityFrameworkCore.Infrastructure;
using Microsoft.EntityFrameworkCore.Migrations;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Options;

internal static partial class PaymentTests
{
    [ModuleInitializer]
    internal static void RegisterAdminPaymentPushes()
    {
        TestRegistry.Add("payments: verified webhook queues one push per administrator across replicas",
            () => InCheckoutDbAsync(AdminPushVerifiedWebhook), PostgresSkipReason);
        TestRegistry.Add("payments: notification lease survives restart and respects expiry and admin removal",
            () => InCheckoutDbAsync(AdminPushLeaseAndExpiry), PostgresSkipReason);
        TestRegistry.Add("payments: upgrading from v11 does not enqueue old payments",
            () => InCheckoutDbAsync(AdminPushUpgrade, initialize: false), PostgresSkipReason);
    }

    private static async Task AdminPushVerifiedWebhook(string dbName, Guid buyerId)
    {
        await using var db = NewNpgsqlContext(dbName);
        var admin = new User { Email = "admin@example.test", IsAdmin = true };
        var secondAdmin = new User { Email = "second@example.test", IsAdmin = true };
        db.Users.AddRange(admin, secondAdmin);
        var payment = new PaymentEntity
        {
            UserId = buyerId, PlanId = "Go", Tier = "Go", AmountRub = 590, ProviderPaymentId = "push-verify",
            ReceiptStatus = "awaiting", ReceiptEmail = "not-for-lock-screen@example.test",
        };
        db.Payments.Add(payment);
        await db.SaveChangesAsync();

        var merchant = new FakeYooKassa { Status = "succeeded", Transform = p => p with { Currency = "USD" } };
        var first = NewService(db, merchant);
        Assert(await PushWebhook(first, payment) is OkObjectResult, "the endpoint acknowledges an unmatched event");
        Assert(!await db.AdminPaymentPushes.AnyAsync(), "an unmatched event must never enqueue a push");
        Assert(await db.Payments.AsNoTracking().Where(p => p.Id == payment.Id).AllAsync(p => p.ActivatedAt == null),
            "an unmatched event must not activate access");

        merchant.Transform = null;
        await using (var replica = NewNpgsqlContext(dbName))
        {
            var responses = await Task.WhenAll(PushWebhook(first, payment), PushWebhook(NewService(replica, merchant), payment));
            Assert(responses.All(r => r is OkObjectResult), "verified webhook and duplicate succeed even when FCM is not consulted");
        }
        var deliveries = await db.AdminPaymentPushes.AsNoTracking().ToArrayAsync();
        Assert(deliveries.Length == 2 && deliveries.All(p => p.PaymentId == payment.Id) &&
            deliveries.Select(p => p.AdminId).ToHashSet().SetEquals([admin.Id, secondAdmin.Id]),
            "the first verified settlement produces one persistent reminder for each existing administrator only");

        var clock = new PushClock(DateTimeOffset.UtcNow);
        await using var provider = PushServiceProvider(dbName);
        var sender = new PushFixture();
        sender.Response = async (id, _, ct) =>
        {
            await using var isolated = NewNpgsqlContext(dbName);
            Assert(await isolated.Payments.AsNoTracking().AnyAsync(p => p.Id == payment.Id && p.ActivatedAt != null && p.PaidAt != null, ct),
                "a transport call can observe the committed payment on a different PostgreSQL connection");
            return id == admin.Id ? 1 : 0;
        };
        using (var worker = PushWorker(provider, sender, clock))
        using (var replica = PushWorker(provider, sender, clock))
            await Task.WhenAll(worker.DispatchDueAsync(default), replica.DispatchDueAsync(default));
        Assert(sender.Calls.Count == 2, "replica polling does not duplicate requests");
        var firstPush = sender.Calls.Single(c => c.UserId == admin.Id);
        Assert(firstPush.Data["type"] == "admin_payment" && firstPush.Data["taskId"] == payment.Id.ToString() &&
            firstPush.Data["title"].Contains("подписки") && firstPush.Data["body"].Contains("тариф Go") &&
            firstPush.Data["body"].Contains("590 ₽") && firstPush.Data["body"].Contains("«Моём налоге»") &&
            firstPush.Data.Values.All(v => !v.Contains("example.test") && !v.Contains(buyerId.ToString())),
            "existing Android route receives the purchase price and tax reminder without customer identifiers");

        using var restarted = PushWorker(provider, sender, clock);
        await restarted.DispatchDueAsync(default);
        Assert(sender.Calls.Count == 2, "nothing is replayed before its scheduled retry");
        sender.Response = (_, _, _) => Task.FromResult(1);
        clock.Advance(TimeSpan.FromMinutes(2));
        await restarted.DispatchDueAsync(default);
        Assert(sender.Calls.Count == 3 && sender.Calls.Count(c => c.UserId == admin.Id) == 1 &&
            sender.Calls.All(c => c.Data["taskId"] == payment.Id.ToString()),
            "restarting recovers only the administrator whose earlier send had zero FCM accepts, with the same event id");
        Assert(await db.AdminPaymentPushes.AsNoTracking().AllAsync(p =>
                p.Outcome == "fcm_accepted" && p.DueAt == null && p.ClaimId == null && p.FinishedAt != null),
            "accepted jobs stop retrying; transport acceptance is not mobile display");
    }

    private static async Task AdminPushLeaseAndExpiry(string dbName, Guid buyerId)
    {
        await using var db = NewNpgsqlContext(dbName);
        var admin = new User { Email = "retry-admin@example.test", IsAdmin = true };
        db.Users.Add(admin);
        var token = new PaymentEntity
        {
            PlanId = "TokenCowork", Kind = PaymentPlanKind.Token, Pool = "Cowork", TokenAmount = 100_000,
            AmountRub = 199, UserId = buyerId, ProviderPaymentId = "push-topup",
        };
        db.Payments.Add(token);
        await db.SaveChangesAsync();
        var service = NewService(db, new FakeYooKassa { Status = "succeeded" });
        await PushWebhook(service, token);

        var clock = new PushClock(DateTimeOffset.UtcNow);
        await db.AdminPaymentPushes.ExecuteUpdateAsync(set => set.SetProperty(p => p.ClaimId, Guid.NewGuid())
            .SetProperty(p => p.Attempts, 1).SetProperty(p => p.DueAt, clock.GetUtcNow().UtcDateTime.AddMinutes(2)));
        await using var provider = PushServiceProvider(dbName);
        var sender = new PushFixture { Response = (_, _, _) => Task.FromResult(1) };
        using var worker = PushWorker(provider, sender, clock);
        await worker.DispatchDueAsync(default);
        Assert(sender.Calls.IsEmpty, "a live claim cannot be stolen");
        clock.Advance(TimeSpan.FromMinutes(3));
        await worker.DispatchDueAsync(default);
        Assert(sender.Calls.TryPeek(out var topup) && topup.Data["title"].Contains("токены") &&
            topup.Data["body"].Contains("Cowork") && topup.Data["body"].Contains("199 ₽"),
            "a stale claim recovers and token purchases have descriptive labels");

        // Add two orders as if they were settled through webhook hours ago; no history query or migration
        // ever manufactures these rows. Revocation and expiry both terminate before any transport call.
        var old = new PaymentEntity { UserId = buyerId, AmountRub = 590, Status = "succeeded",
            PaidAt = DateTime.UtcNow.AddDays(-2), ActivatedAt = DateTime.UtcNow.AddDays(-2) };
        var recent = new PaymentEntity { UserId = buyerId, AmountRub = 590, Status = "succeeded",
            PaidAt = DateTime.UtcNow, ActivatedAt = DateTime.UtcNow };
        db.Payments.AddRange(old, recent);
        db.AdminPaymentPushes.AddRange(
            new AdminPaymentPushEntity { PaymentId = old.Id, AdminId = admin.Id, EnqueuedAt = DateTime.UtcNow.AddDays(-2), DueAt = DateTime.UtcNow.AddDays(-2) },
            new AdminPaymentPushEntity { PaymentId = recent.Id, AdminId = admin.Id, EnqueuedAt = DateTime.UtcNow, DueAt = DateTime.UtcNow });
        admin.IsAdmin = false;
        await db.SaveChangesAsync();
        await worker.DispatchDueAsync(default);
        Assert(sender.Calls.Count == 1, "do not contact a revoked admin or send an expired payment push");
        var statuses = await db.AdminPaymentPushes.AsNoTracking().ToDictionaryAsync(p => p.PaymentId, p => p.Outcome);
        Assert(statuses[old.Id] == "expired" && statuses[recent.Id] == "not_admin", "both stop with distinct diagnostics");
    }

    private static async Task AdminPushUpgrade(string dbName, Guid buyerId)
    {
        await using var db = NewNpgsqlContext(dbName);
        await db.GetService<IMigrator>().MigrateAsync("20261218122000_ManualNpdReceipts");
        var id = Guid.NewGuid();
        var date = DateTime.UtcNow.AddMinutes(-60);
        await db.Database.ExecuteSqlInterpolatedAsync($"""
            INSERT INTO "payments" ("Id", "UserId", "PlanId", "Tier", "Months", "AmountRub", "ProviderPaymentId",
                "Status", "IdempotenceKey", "CreatedAt", "PaidAt", "ActivatedAt", "Kind", "TokenAmount")
            VALUES ({id}, {buyerId}, 'Go', 'Go', 1, 590, 'historic-pay', 'succeeded',
                'historic-key', {date}, {date}, {date}, 'subscription', 0)
            """);
        await db.Database.MigrateAsync();
        Assert(!db.Database.HasPendingModelChanges(), "generated schema is synchronized with the runtime model");
        Assert(await db.Payments.AsNoTracking().AnyAsync(p => p.Id == id && p.AmountRub == 590 && p.ActivatedAt != null),
            "the paid order from v11 is preserved");
        Assert(!await db.AdminPaymentPushes.AnyAsync(), "migration must not create pushes for already settled orders");
    }

    private static async Task<IActionResult> PushWebhook(IPaymentService service, PaymentEntity payment)
    {
        var controller = new PaymentsController(service, Options.Create(new YooKassaSettings { NotificationIpRanges = "127.0.0.1" }),
            NullLogger<PaymentsController>.Instance)
        {
            ControllerContext = new ControllerContext { HttpContext = new DefaultHttpContext() }
        };
        controller.HttpContext.Connection.RemoteIpAddress = IPAddress.Loopback;
        using var body = new MemoryStream(Encoding.UTF8.GetBytes(JsonSerializer.Serialize(new
        {
            @event = "payment.succeeded", @object = new { id = payment.ProviderPaymentId, status = "succeeded" }
        })));
        controller.Request.Body = body;
        return await controller.Webhook(default);
    }

    private static ServiceProvider PushServiceProvider(string dbName) => new ServiceCollection()
        .AddDbContext<DbConexy>(o => o.UseNpgsql(TestConnectionString(dbName))
            .ConfigureWarnings(w => w.Ignore(CoreEventId.ManyServiceProvidersCreatedWarning)))
        .BuildServiceProvider();

    private static AdminPaymentPushWorker PushWorker(ServiceProvider provider, PushFixture sender, PushClock clock) =>
        new(provider.GetRequiredService<IServiceScopeFactory>(), sender, clock, NullLogger<AdminPaymentPushWorker>.Instance);

    private sealed class PushFixture : IPushService
    {
        public bool IsConfigured => true;
        public ConcurrentQueue<(Guid UserId, IReadOnlyDictionary<string, string> Data)> Calls { get; } = new();
        public Func<Guid, IReadOnlyDictionary<string, string>, CancellationToken, Task<int>> Response { get; set; }
            = (_, _, _) => Task.FromResult(0);

        public Task<int> SendAsync(Guid userId, IReadOnlyDictionary<string, string> data, CancellationToken ct = default)
        {
            Calls.Enqueue((userId, new Dictionary<string, string>(data)));
            return Response(userId, data, ct);
        }
    }

    private sealed class PushClock(DateTimeOffset start) : TimeProvider
    {
        private DateTimeOffset _now = start;
        public override DateTimeOffset GetUtcNow() => _now;
        public void Advance(TimeSpan by) => _now += by;
    }
}
