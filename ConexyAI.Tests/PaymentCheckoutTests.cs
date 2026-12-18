using System.Net;
using System.Runtime.CompilerServices;
using System.Text;
using System.Text.Json;
using ConexyAI.Configuration;
using ConexyAI.DbContext;
using ConexyAI.Entity;
using ConexyAI.Model;
using ConexyAI.Service.Payments;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Options;
using Npgsql;

internal static partial class PaymentTests
{
    [ModuleInitializer]
    internal static void RegisterCheckouts()
    {
        TestRegistry.Add("payments: merchant wire format and paginated order lookup", WireLookupAsync);
        TestRegistry.Add("payments: two replicas share a checkout and provider key on Postgres",
            () => InCheckoutDbAsync(ConcurrentCheckout), PostgresSkipReason);
        TestRegistry.Add("payments: retry of a reserved order stays settled after a fast webhook on Postgres",
            () => InCheckoutDbAsync(ReservedTerminalRetry), PostgresSkipReason);
        TestRegistry.Add("payments: ambiguous create replays frozen receipt and return URL on Postgres",
            () => InCheckoutDbAsync(FrozenRetry), PostgresSkipReason);
        TestRegistry.Add("payments: orphan is matched to the exact merchant receipt and granted once on Postgres",
            () => InCheckoutDbAsync(MerchantWebhook), PostgresSkipReason);
        TestRegistry.Add("payments: expired key and stale links are read-only until reconciled on Postgres",
            () => InCheckoutDbAsync(ReconcileOldCheckout), PostgresSkipReason);
        TestRegistry.Add("payments: v9 unresolved orders and distinct pending customers survive migration semantics on Postgres",
            () => InCheckoutDbAsync(LegacyUnbound), PostgresSkipReason);
    }

    private static async Task InCheckoutDbAsync(Func<string, Guid, Task> test, bool initialize = true)
    {
        var name = "payments_checkout_" + Guid.NewGuid().ToString("N");
        await using var admin = new NpgsqlConnection(AdminConnectionString());
        await admin.OpenAsync();
        await using var create = new NpgsqlCommand($"CREATE DATABASE {name}", admin);
        await create.ExecuteNonQueryAsync();
        try
        {
            var owner = Guid.NewGuid();
            if (initialize)
            {
                await using var setup = NewNpgsqlContext(name);
                await setup.Database.EnsureCreatedAsync();
                setup.Users.Add(new User { Id = owner, Email = "buyer@example.test" });
                await setup.SaveChangesAsync();
            }
            await test(name, owner);
        }
        finally
        {
            await using var drop = new NpgsqlCommand($"DROP DATABASE IF EXISTS {name} WITH (FORCE)", admin);
            await drop.ExecuteNonQueryAsync();
        }
    }

    private static async Task ConcurrentCheckout(string name, Guid owner)
    {
        var merchant = new FakeYooKassa { SeedExisting = false, WaitForBothPosts = new(TaskCreationOptions.RunContinuationsAsynchronously) };
        await using var first = NewNpgsqlContext(name);
        await using var second = NewNpgsqlContext(name);
        var results = await Task.WhenAll(NewService(first, merchant).CreateAsync(owner, "Max"),
            NewService(second, merchant).CreateAsync(owner, "promax"));
        Assert(results[0] == results[1] && results[0].PlanId == "Max" && results[0].AmountRub == 1590,
            "both stores must return the same live checkout and canonical price");
        Assert(merchant.Posts == 2 && merchant.UniqueInvoices == 1, "concurrent wire retries must share one key");
        await using var audit = NewNpgsqlContext(name);
        var row = await audit.Payments.AsNoTracking().SingleAsync();
        Assert(row.ProviderPaymentId == merchant.LastIssued.Id && row.CheckoutRequestJson == null,
            "one invoice only; clear the frozen receipt once linked");
    }

    private static async Task ReservedTerminalRetry(string name, Guid owner)
    {
        var merchant = new FakeYooKassa { SeedExisting = false };
        await using var a = NewNpgsqlContext(name);
        await using var b = NewNpgsqlContext(name);
        var aa = NewService(a, merchant);
        var bb = NewService(b, merchant);
        var reservations = await Task.WhenAll(aa.ReserveAsync(owner, "Max"), bb.ReserveAsync(owner, "ProMax"));
        var id = reservations[0].PaymentId;
        Assert(reservations[1].PaymentId == id && merchant.Posts == 0, "client can persist the same local order before any merchant call");
        try { await bb.CreateAsync(Guid.NewGuid(), "Max", reservedId: id); throw new Exception("expected missing checkout"); }
        catch (CheckoutNotFoundException) { }
        try { await bb.CreateAsync(owner, "Pro", reservedId: id); throw new Exception("expected wrong plan to be unavailable"); }
        catch (CheckoutNotFoundException) { }
        var checkout = await aa.CreateAsync(owner, "Max", reservedId: id);
        Assert(checkout.PaymentId == id && checkout.Status == "pending" && merchant.Posts == 1, "start only the owned reserved invoice");
        merchant.Transform = p => p with { Status = "succeeded", ConfirmationUrl = null };
        await bb.HandleNotificationAsync("payment.succeeded", merchant.LastIssued.Id, "succeeded", default, id);
        await using var c = NewNpgsqlContext(name);
        var restarted = NewService(c, merchant);
        var replay = await restarted.CreateAsync(owner, "Max", default, "https://conexy.ru/", id);
        Assert(replay.Status == "succeeded" && replay.PaymentId == id && replay.ConfirmationUrl.StartsWith("https://conexy.ru/") &&
            merchant.Posts == 1 && await c.Payments.CountAsync() == 1, "reopening the saved ID after a fast grant never charges again");
        var deliberate = await restarted.ReserveAsync(owner, "Max");
        Assert(deliberate.PaymentId != id && merchant.Posts == 1, "an explicit new purchase is still possible after settlement");
    }

    private static async Task<YooKassaPayment> LostCheckout(string name, Guid owner, FakeYooKassa merchant)
    {
        await using var db = NewNpgsqlContext(name);
        merchant.LoseNextResponse = true;
        try { await NewService(db, merchant).CreateAsync(owner, "Pro", default, "https://conexy.ru/"); }
        catch (HttpRequestException)
        {
            var local = await db.Payments.AsNoTracking().SingleAsync(p => p.UserId == owner);
            Assert(local.ProviderPaymentId == "" && local.CheckoutRequestJson != null, "unacknowledged checkout must be durable");
            return merchant.LastIssued;
        }
        throw new Exception("expected a simulated lost response");
    }

    private static async Task FrozenRetry(string name, Guid owner)
    {
        var merchant = new FakeYooKassa { SeedExisting = false };
        var first = await LostCheckout(name, owner, merchant);
        await using var second = NewNpgsqlContext(name);
        await second.Users.Where(u => u.Id == owner).ExecuteUpdateAsync(s => s.SetProperty(u => u.Email, "changed@example.test"));
        // The merchant accepted the first request but can keep returning an ambiguous response.
        // On this retry a read-only lookup still finds and binds the one accepted invoice.
        merchant.LoseNextResponse = true;
        var result = await NewService(second, merchant).CreateAsync(owner, "pro", default, "https://conexyai.ru/");
        Assert(result.ConfirmationUrl == first.ConfirmationUrl && merchant.UniqueInvoices == 1 && merchant.Posts == 2,
            "retry must return the original checkout across a fresh process");
        Assert(merchant.Searches == 1, "an ambiguous replay can recover immediately through a verified lookup");
        Assert(merchant.LastReturnUrl!.StartsWith("https://conexy.ru/"), "use the frozen original return domain");
        Assert(await second.Payments.CountAsync() == 1, "one local order");
    }

    private static async Task MerchantWebhook(string name, Guid owner)
    {
        var merchant = new FakeYooKassa { SeedExisting = false };
        var original = await LostCheckout(name, owner, merchant);
        var order = Guid.Parse(original.Metadata!["paymentId"]);
        await using (var db = NewNpgsqlContext(name))
        {
            var service = NewService(db, merchant);
            static YooKassaPayment WithMeta(YooKassaPayment p, string key, string value) =>
                p with { Metadata = new Dictionary<string, string>(p.Metadata!) { [key] = value } };
            foreach (var transform in new Func<YooKassaPayment, YooKassaPayment>[] {
                p => p with { Status = "pending" }, p => p with { Id = "other" },
                p => p with { Amount = 989.99m }, p => p with { Currency = "USD" }, p => p with { Metadata = null },
                p => WithMeta(p, "userId", Guid.NewGuid().ToString()), p => WithMeta(p, "paymentId", Guid.NewGuid().ToString()),
                p => WithMeta(p, "planId", "Go")
            })
            {
                merchant.Transform = p => transform(p with { Status = "succeeded" });
                await service.HandleNotificationAsync("payment.succeeded", original.Id, "succeeded", default, order);
            }
            var unbound = await db.Payments.AsNoTracking().SingleAsync();
            Assert(unbound.ProviderPaymentId == "" && unbound.ActivatedAt == null && unbound.PaidAt == null,
                "a notification hint and nonmatching merchant snapshots cannot link or grant");
        }

        merchant.Transform = p => p with { Status = "succeeded" };
        await using var a = NewNpgsqlContext(name);
        await using var b = NewNpgsqlContext(name);
        await Task.WhenAll(
            NewService(a, merchant).HandleNotificationAsync("payment.succeeded", original.Id, "succeeded", default, order),
            NewService(b, merchant).HandleNotificationAsync("payment.succeeded", original.Id, "succeeded", default, order));
        await using var audit = NewNpgsqlContext(name);
        var invoice = await audit.Payments.AsNoTracking().SingleAsync();
        var buyer = await audit.Users.AsNoTracking().SingleAsync();
        Assert(invoice.ProviderPaymentId == original.Id && invoice.ActivatedAt != null && invoice.PaidAt != null && invoice.CheckoutRequestJson == null,
            "authentic merchant notification must recover and settle the original order");
        Assert(buyer.SubscriptionTier == SubscriptionTier.Pro && buyer.SubscriptionExpiresAt > DateTime.UtcNow.AddMonths(1).AddMinutes(-1)
            && buyer.SubscriptionExpiresAt < DateTime.UtcNow.AddMonths(1).AddMinutes(1), "grant one month, not two");
    }

    private static async Task ExpectReview(Func<Task> action, Guid order)
    {
        try { await action(); }
        catch (CheckoutReviewException ex) when (ex.PaymentId == order) { return; }
        throw new Exception("missing actionable review status");
    }

    private static async Task ReconcileOldCheckout(string name, Guid owner)
    {
        var merchant = new FakeYooKassa { SeedExisting = false };
        var accepted = await LostCheckout(name, owner, merchant);
        var order = Guid.Parse(accepted.Metadata!["paymentId"]);
        await using var db = NewNpgsqlContext(name);
        await db.Payments.Where(p => p.Id == order).ExecuteUpdateAsync(s => s.SetProperty(p => p.CreatedAt, DateTime.UtcNow.AddHours(-26)));
        var service = NewService(db, merchant);
        merchant.SearchIncomplete = true;
        await ExpectReview(() => service.CreateAsync(owner, "Pro"), order);
        merchant.SearchIncomplete = false;
        var found = await service.CreateAsync(owner, "Pro");
        Assert(found.PaymentId == order && found.ConfirmationUrl == accepted.ConfirmationUrl && merchant.Posts == 1 && merchant.Searches == 2,
            "after key retention, only authenticated read-only recovery can link the existing invoice");
        merchant.Transform = p => p with { ExpiresAt = DateTimeOffset.UtcNow.AddMinutes(-1) };
        await ExpectReview(() => service.CreateAsync(owner, "Pro"), order);
        Assert(merchant.Posts == 1, "stale pending URL must not be used, nor replaced while payable status is unknown");
        merchant.Transform = p => p with { ConfirmationUrl = null };
        var processing = await service.CreateAsync(owner, "Pro", default, "https://conexy.ru/");
        Assert(processing.PaymentId == order && processing.ConfirmationUrl.StartsWith("https://conexy.ru/?payment=return&pid="),
            "a live pending order without redirect opens its first-party status page, not another checkout");
        merchant.Transform = p => p.Id == accepted.Id ? p with { Status = "canceled" } : p;
        var fresh = await service.CreateAsync(owner, "Pro");
        Assert(fresh.PaymentId != order && merchant.UniqueInvoices == 2 && merchant.Posts == 2,
            "only a verified cancellation permits a fresh live order");
        Assert((await service.GetStatusAsync(owner, order))?.Status == "canceled", "persist provider cancellation");
    }

    private static async Task LegacyUnbound(string name, Guid owner)
    {
        var merchant = new FakeYooKassa { SeedExisting = false };
        await using var db = NewNpgsqlContext(name);
        var old = new PaymentEntity { UserId = owner, PlanId = "Pro", Tier = "Pro", AmountRub = 990,
            CreatedAt = DateTime.UtcNow.AddHours(-24), IdempotenceKey = "v9" };
        var other = Guid.NewGuid();
        db.Users.Add(new User { Id = other });
        db.Payments.AddRange(old, new PaymentEntity { UserId = other, PlanId = "Pro", Tier = "Pro", AmountRub = 990 });
        await db.SaveChangesAsync();
        var service = NewService(db, merchant);
        await ExpectReview(() => service.CreateAsync(owner, "Pro"), old.Id);
        Assert(merchant.Posts == 0, "an ambiguous legacy order without a payload must never be replayed");
        await db.Payments.Where(p => p.Id == old.Id).ExecuteUpdateAsync(s => s.SetProperty(p => p.CreatedAt, DateTime.UtcNow.AddHours(-30)));
        var fresh = await service.CreateAsync(owner, "Pro");
        Assert(fresh.PaymentId != old.Id && (await service.GetStatusAsync(owner, old.Id))?.Status == "canceled" &&
            merchant.Posts == 1 && merchant.UniqueInvoices == 1, "complete read-only no-match after grace safely permits a replacement");
        Assert(await db.Payments.CountAsync(p => p.UserId == other && p.ProviderPaymentId == "") == 1,
            "another customer's legitimate unbound order must not block or be modified");
    }

    private sealed class WireHandler(Func<HttpRequestMessage, object> handler) : HttpMessageHandler
    {
        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage req, CancellationToken _) =>
            Task.FromResult(new HttpResponseMessage(HttpStatusCode.OK) {
                Content = new StringContent(JsonSerializer.Serialize(handler(req)), Encoding.UTF8, "application/json")
            });
    }

    private static async Task WireLookupAsync()
    {
        var id = Guid.NewGuid();
        var owner = Guid.NewGuid();
        var hit = new { id = "merchant-record", status = "pending", amount = new { value = "990.00", currency = "RUB" },
            metadata = new { paymentId = id.ToString(), userId = owner.ToString(), planId = "Pro" },
            expires_at = "2026-04-04T12:15:00Z", captured_at = "2026-04-04T11:15:00Z", confirmation = new { confirmation_url = "https://pay.example/1" } };
        var calls = 0;
        using var http = new HttpClient(new WireHandler(req =>
        {
            calls++;
            Assert(req.Method == HttpMethod.Get && req.RequestUri!.Host == "merchant.example.invalid", "read-only merchant lookup");
            var query = req.RequestUri?.Query ?? "";
            Assert(query.Contains("created_at.gte") && query.Contains("created_at.lte"), "bounded query window");
            return query.Contains("cursor=") ? new { items = new[] { hit } }
                : new { items = Array.Empty<object>(), next_cursor = "test-cursor" };
        }));
        var client = new YooKassaClient(http,
            Options.Create(new YooKassaSettings { ShopId = "fixture", SecretKey = "fixture", ApiBaseUrl = "https://merchant.example.invalid/v3" }),
            NullLogger<YooKassaClient>.Instance);
        var result = await client.FindByLocalOrderAsync(id, DateTime.UtcNow.AddDays(-2), DateTime.UtcNow, default);
        Assert(calls == 2 && result is { Amount: 990m, Currency: "RUB", ExpiresAt: not null, CapturedAt: not null } &&
            result.Metadata?["userId"] == owner.ToString(), "parse and preserve attestation and expiry from the merchant response");
    }
}
