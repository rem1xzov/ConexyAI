using System.Runtime.CompilerServices;
using System.Security.Claims;
using ConexyAI.Configuration;
using ConexyAI.Contract;
using ConexyAI.Controller;
using ConexyAI.DbContext;
using ConexyAI.Entity;
using ConexyAI.Service.Payments;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Mvc;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Infrastructure;
using Microsoft.EntityFrameworkCore.Migrations;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Options;

internal static partial class PaymentTests
{
    private const string FakeReceipt = "https://lknpd.nalog.ru/api/v1/receipt/000000000000/abc123def4/print";
    private const string OtherFakeReceipt = "https://lknpd.nalog.ru/api/v1/receipt/000000000000/test00abcd/print";

    [ModuleInitializer]
    internal static void RegisterNpdReceipts()
    {
        TestRegistry.Add("payments: official NPD receipt link shape and optional seller binding", ReceiptLinkAsync);
        TestRegistry.Add("payments: receipt contact and settled timestamp are frozen through provider verification",
            () => InCheckoutDbAsync(NpdCheckout), PostgresSkipReason);
        TestRegistry.Add("payments: receipt history isolates buyer and admin sees only eligible post-upgrade checkouts",
            () => InCheckoutDbAsync(NpdReceiptHistory), PostgresSkipReason);
        TestRegistry.Add("payments: one NPD receipt delivery across concurrent admin requests and orders",
            () => InCheckoutDbAsync(NpdSendParallel), PostgresSkipReason);
        TestRegistry.Add("payments: receipt retry preserves the link and blocks unknown outcome resend",
            () => InCheckoutDbAsync(NpdFailures), PostgresSkipReason);
        TestRegistry.Add("payments: unconfigured receipt SMTP fails before making a transport request", ReceiptSmtpUnconfiguredAsync);
        TestRegistry.Add("payments: v10 database migration preserves paid rows without backfilling receipt status",
            () => InCheckoutDbAsync(NpdReceiptMigration, initialize: false), PostgresSkipReason);
    }

    private static Task ReceiptLinkAsync()
    {
        Assert(NpdReceiptService.NormalizeOfficialLink(FakeReceipt + "/", "000000000000") == FakeReceipt,
            "normalize a syntactically valid public print link to one representation");
        foreach (var bad in new[] {
            FakeReceipt.Replace("https://", "http://"),
            FakeReceipt.Replace("lknpd.nalog.ru", "example.invalid"),
            FakeReceipt + "?source=x", FakeReceipt + "#one",
            FakeReceipt.Replace("/print", "/json"), FakeReceipt.Replace("/000000000000/", "/000/"),
            FakeReceipt.Replace("abc123def4", "short")
        })
            Assert(NpdReceiptService.NormalizeOfficialLink(bad) is null, "reject non-print URLs");
        Assert(NpdReceiptService.NormalizeOfficialLink(FakeReceipt, "000000000001") is null,
            "a receipt from a different seller must not be sent");
        return Task.CompletedTask;
    }

    private static async Task ReceiptSmtpUnconfiguredAsync()
    {
        var sender = new NpdReceiptMailer(Options.Create(new SmtpOptions()));
        var outcome = await sender.SendAsync(new(Guid.NewGuid(), "buyer@example.test", FakeReceipt, "Fixture", 1), default);
        Assert(outcome == ReceiptMailOutcome.RejectedBeforeAcceptance, "configuration failure must be safely retryable");
    }

    private static async Task NpdCheckout(string dbName, Guid owner)
    {
        var captured = DateTimeOffset.FromUnixTimeSeconds(DateTimeOffset.UtcNow.ToUnixTimeSeconds() - 3);
        var merchant = new FakeYooKassa { SeedExisting = false, Transform = p =>
            p with { Status = "succeeded", CapturedAt = captured } };
        await using var db = NewNpgsqlContext(dbName);
        var service = NewService(db, merchant);
        try { await service.ReserveAsync(owner, "Max", receiptEmail: "bad-address"); throw new Exception("expected invalid email"); }
        catch (ReceiptEmailInvalidException) { }
        await db.Users.Where(u => u.Id == owner).ExecuteUpdateAsync(set => set.SetProperty(u => u.EmailConfirmed, true));

        var order = await service.ReserveAsync(owner, "Max", receiptEmail: "confirmed-at-checkout@example.test");
        var again = await service.ReserveAsync(owner, "promax", receiptEmail: "later@example.test");
        Assert(order == again && order.ReceiptEmail == "confirmed-at-checkout@example.test" && merchant.Posts == 0,
            "the receipt recipient must stay immutable across reservations, without any merchant request");
        var before = await service.GetStatusAsync(owner, order.PaymentId);
        Assert(before?.Receipt is null, "a reserved order is not a paid receipt");
        await db.Users.Where(u => u.Id == owner).ExecuteUpdateAsync(set => set.SetProperty(u => u.Email, "changed@example.test"));
        var result = await service.CreateAsync(owner, "Max", reservedId: order.PaymentId,
            receiptEmail: "try-replacing@example.test");
        Assert(result.Status == "succeeded" && merchant.Posts == 1, "fixture merchant should settle exactly once");
        var history = await NewReceiptService(db, new NpdMockMailer()).HistoryAsync(owner, 1, 10, default);
        var item = history.Items.Single();
        Assert(item.PaidAt == captured.UtcDateTime && item.PlanId == "Max" && item.AmountRub == 1590 &&
            item.Receipt is { Email: "confirmed-at-checkout@example.test", Status: NpdReceiptStatus.Awaiting },
            "use verified paid time, catalog amount and original recipient in history");
    }

    private static async Task NpdReceiptMigration(string dbName, Guid owner)
    {
        await using var db = NewNpgsqlContext(dbName);
        var migrator = db.GetService<IMigrator>();
        await migrator.MigrateAsync("20261218090000_DurablePaymentCheckout");
        var id = Guid.NewGuid();
        var date = DateTime.UtcNow.AddDays(-1);
        await db.Database.ExecuteSqlInterpolatedAsync($"""
            INSERT INTO "payments" ("Id", "UserId", "PlanId", "Tier", "Months", "AmountRub", "ProviderPaymentId",
                "Status", "IdempotenceKey", "CreatedAt", "PaidAt", "ActivatedAt", "Kind", "TokenAmount")
            VALUES ({id}, {owner}, 'Max', 'Max', 1, 1590, 'old-provider-payment', 'succeeded',
                'old-checkout-key', {date}, {date}, {date}, 'subscription', 0)
            """);
        await db.Database.MigrateAsync();
        var row = await db.Payments.AsNoTracking().SingleAsync(p => p.Id == id);
        Assert(row is { AmountRub: 1590, Status: "succeeded", PaidAt: not null, ActivatedAt: not null,
            ReceiptStatus: null, ReceiptOfficialUrl: null, ReceiptEmail: null },
            "already paid orders survive without being offered to the receipt SMTP workflow");
        var queue = await NewReceiptService(db, new NpdMockMailer()).AdminQueueAsync(false, 1, 20, default);
        Assert(queue.Total == 0, "a migration never creates mail work for a pre-upgrade order");
    }

    private static async Task NpdReceiptHistory(string dbName, Guid owner)
    {
        var buyer = NpdFixture(owner);
        var other = NpdFixture(Guid.NewGuid());
        var legacy = NpdFixture(owner);
        legacy.ReceiptStatus = null;
        legacy.ReceiptEmail = null;
        var unpaid = NpdFixture(owner);
        unpaid.ActivatedAt = null;
        var contactMissing = NpdFixture(owner);
        contactMissing.ReceiptEmail = null;
        contactMissing.ReceiptStatus = NpdReceiptStatus.ContactMissing;
        await using var verify = NewNpgsqlContext(dbName);
        await verify.Payments.AddRangeAsync(buyer, other, legacy, unpaid, contactMissing);
        await verify.SaveChangesAsync();
        var mail = new NpdMockMailer();
        var receiptService = NewReceiptService(verify, mail);
        PaymentReceiptsController Endpoint(Guid who, bool isAdmin = false) => new(receiptService) {
            ControllerContext = new ControllerContext {
                HttpContext = new DefaultHttpContext {
                    User = new ClaimsPrincipal(new ClaimsIdentity(new[] {
                        new Claim(ClaimTypes.NameIdentifier, who.ToString()), new Claim("isAdmin", isAdmin.ToString())
                    }, "fixture"))
                }
            }
        };
        var user = Endpoint(owner);
        var admin = Endpoint(Guid.NewGuid(), isAdmin: true);
        var ownerResponse = await user.History(ct: default);
        var ownerPage = (ReceiptPage<PaymentHistoryItem>)((OkObjectResult)ownerResponse.Result!).Value!;
        Assert(ownerPage.Total == 3 && ownerPage.Items.All(i => i.PaymentId != other.Id && i.PaymentId != unpaid.Id) &&
            ownerPage.Items.Single(i => i.PaymentId == legacy.Id).Receipt is null,
            "owner sees own paid history and no fabricated legacy receipt");

        Assert((await user.AdminQueue(ct: default)).Result is ForbidResult &&
            (await user.Send(buyer.Id, new(FakeReceipt), default)).Result is ForbidResult &&
            (await user.ConfirmSent(buyer.Id, default)).Result is ForbidResult, "admin authority is checked for all admin actions");
        var queueResponse = await admin.AdminQueue(ct: default);
        var queue = (ReceiptPage<AdminPaymentReceiptItem>)((OkObjectResult)queueResponse.Result!).Value!;
        Assert(queue.Total == 3 && queue.Items.All(i => i.PaymentId != legacy.Id && i.PaymentId != unpaid.Id),
            "legacy/unpaid orders must stay out of the admin send queue");
        Assert((await admin.Send(legacy.Id, new(FakeReceipt), default)).Result is NotFoundObjectResult &&
            (await admin.Send(unpaid.Id, new(FakeReceipt), default)).Result is NotFoundObjectResult &&
            (await admin.Send(contactMissing.Id, new(FakeReceipt), default)).Result is ConflictObjectResult && mail.Calls == 0,
            "must never email an old, unpaid, or missing-contact order");
    }

    private static async Task NpdSendParallel(string dbName, Guid owner)
    {
        await using var db = NewNpgsqlContext(dbName);
        var order = NpdFixture(owner);
        var duplicate = NpdFixture(owner);
        await db.Payments.AddRangeAsync(order, duplicate);
        await db.SaveChangesAsync();
        await using var second = NewNpgsqlContext(dbName);
        var entered = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var release = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var mock = new NpdMockMailer(async ct =>
        {
            entered.TrySetResult();
            await release.Task.WaitAsync(ct);
            return ReceiptMailOutcome.AcceptedBySmtp;
        });
        var firstService = NewReceiptService(db, mock);
        var secondService = NewReceiptService(second, mock);
        var first = firstService.SendAsync(order.Id, owner, FakeReceipt, default);
        try
        {
            await entered.Task.WaitAsync(TimeSpan.FromSeconds(8));
            var raced = await secondService.SendAsync(order.Id, owner, FakeReceipt, default);
            Assert(raced.Status == NpdReceiptStatus.Sending && mock.Calls == 1, "one SMTP request while the row is claimed");
            try
            {
                await secondService.SendAsync(duplicate.Id, owner, FakeReceipt + "/", default);
                throw new Exception("expected duplicate link conflict");
            }
            catch (ReceiptOrderException ex) when (ex.Code == NpdReceiptService.ConflictingLink) { }
        }
        finally { release.TrySetResult(); }
        var result = await first;
        var after = await secondService.SendAsync(order.Id, owner, FakeReceipt, default);
        var sent = await secondService.AdminQueueAsync(true, 1, 20, default);
        Assert(result.Status == NpdReceiptStatus.Sent && result.EmailAcceptedAt is not null &&
            after == result && sent.Total == 1 && mock.Calls == 1,
            "the claim persists successful SMTP acceptance; no resend after success");
    }

    private static async Task NpdFailures(string dbName, Guid owner)
    {
        await using var db = NewNpgsqlContext(dbName);
        var order = NpdFixture(owner);
        var stuck = NpdFixture(owner);
        await db.Payments.AddRangeAsync(order, stuck);
        await db.SaveChangesAsync();
        var mock = new NpdMockMailer { Outcome = ReceiptMailOutcome.RejectedBeforeAcceptance };
        var service = NewReceiptService(db, mock);
        var first = await service.SendAsync(order.Id, owner, FakeReceipt, default);
        var replay = await service.SendAsync(order.Id, owner, FakeReceipt, default);
        Assert(first.Status == NpdReceiptStatus.Failed && replay == first && mock.Calls == 1,
            "first send rejected; re-post of same body after bad response is not a deliberate retry");
        try
        {
            await service.SendAsync(order.Id, owner, OtherFakeReceipt, default);
            throw new Exception("expected link replacement conflict");
        }
        catch (ReceiptOrderException ex) when (ex.Code == NpdReceiptService.ConflictingLink) { }
        mock.Outcome = ReceiptMailOutcome.Unknown;
        var retry = await service.SendAsync(order.Id, owner, null, default);
        var unknown = await service.SendAsync(order.Id, owner, null, default);
        Assert(retry.Status == NpdReceiptStatus.Uncertain && unknown == retry && mock.Calls == 2 &&
            mock.Deliveries[0] == mock.Deliveries[1], "try the same link/recipient only after a definitive rejection");
        var marked = await service.ConfirmSentAsync(order.Id, owner, default);
        Assert(marked.Status == NpdReceiptStatus.SentManually && marked.EmailAcceptedAt is null &&
            mock.Calls == 2, "operator-confirmed send is not SMTP acceptance and sends nothing");

        // A restart after claiming an order must not turn a possibly sent message into a retry.
        await db.Payments.Where(p => p.Id == stuck.Id).ExecuteUpdateAsync(set =>
            set.SetProperty(p => p.ReceiptStatus, NpdReceiptStatus.Sending)
               .SetProperty(p => p.ReceiptOfficialUrl, OtherFakeReceipt)
               .SetProperty(p => p.ReceiptAttemptedAt, DateTime.UtcNow.AddMinutes(-3)));
        var stale = await service.SendAsync(stuck.Id, owner, null, default);
        Assert(stale.Status == NpdReceiptStatus.Uncertain && mock.Calls == 2, "crash leaves an unknown attempt");
    }

    private static PaymentEntity NpdFixture(Guid owner) => new()
    {
        UserId = owner, PlanId = "Max", Tier = "Max", AmountRub = 1590, Status = "succeeded",
        ProviderPaymentId = Guid.NewGuid().ToString("N"), IdempotenceKey = Guid.NewGuid().ToString("N"),
        PaidAt = DateTime.UtcNow, ActivatedAt = DateTime.UtcNow, ReceiptStatus = NpdReceiptStatus.Awaiting,
        ReceiptEmail = "buyer@example.test", ReceiptServiceName = "Доступ ConexyAI Max",
    };

    private static NpdReceiptService NewReceiptService(DbConexy db, NpdMockMailer mail) =>
        new(db, mail, Options.Create(new OperatorSettings { Inn = "000000000000" }), NullLogger<NpdReceiptService>.Instance);

    private sealed class NpdMockMailer(Func<CancellationToken, Task<ReceiptMailOutcome>>? send = null) : INpdReceiptMailer
    {
        public List<NpdReceiptMail> Deliveries { get; } = new();
        public int Calls => Deliveries.Count;
        public ReceiptMailOutcome Outcome { get; set; } = ReceiptMailOutcome.AcceptedBySmtp;
        public Task<ReceiptMailOutcome> SendAsync(NpdReceiptMail receipt, CancellationToken ct)
        {
            Deliveries.Add(receipt);
            return send?.Invoke(ct) ?? Task.FromResult(Outcome);
        }
    }
}
