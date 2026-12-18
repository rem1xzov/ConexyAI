using System.Globalization;
using ConexyAI.DbContext;
using ConexyAI.Entity;
using ConexyAI.Model;
using ConexyAI.Service.Push;
using Microsoft.EntityFrameworkCore;

namespace ConexyAI.Service.Payments;

/// <summary>Dispatches payment reminders independently of the buyer's request, including after a server restart.</summary>
public sealed class AdminPaymentPushWorker(
    IServiceScopeFactory scopes, IPushService push, TimeProvider time, ILogger<AdminPaymentPushWorker> logger) : BackgroundService
{
    internal const string PaymentType = "admin_payment";
    private static readonly CultureInfo Russian = CultureInfo.GetCultureInfo("ru-RU");
    private static readonly TimeSpan PollInterval = TimeSpan.FromSeconds(10);
    private static readonly TimeSpan Lease = TimeSpan.FromMinutes(2);
    private static readonly TimeSpan SendTimeout = TimeSpan.FromSeconds(75);
    private static readonly TimeSpan Lifetime = TimeSpan.FromHours(24);
    private static readonly TimeSpan Retention = TimeSpan.FromDays(30);
    private static readonly TimeSpan[] RetryDelays =
    [
        TimeSpan.FromMinutes(1), TimeSpan.FromMinutes(5), TimeSpan.FromMinutes(15),
        TimeSpan.FromHours(1), TimeSpan.FromHours(3), TimeSpan.FromHours(8), TimeSpan.FromHours(10),
    ];

    protected override async Task ExecuteAsync(CancellationToken stoppingToken)
    {
        if (!push.IsConfigured)
            logger.LogWarning("Admin payment push is disabled: configure the FCM project and service account.");

        // Expiration and retry are per administrator. Completed entries are retained briefly for diagnostics.
        var nextCleanup = DateTime.MinValue;
        using var timer = new PeriodicTimer(push.IsConfigured ? PollInterval : TimeSpan.FromHours(1), time);
        do
        {
            try
            {
                await DispatchDueAsync(stoppingToken);
                var now = time.GetUtcNow().UtcDateTime;
                if (now >= nextCleanup)
                {
                    await using var scope = scopes.CreateAsyncScope();
                    var db = scope.ServiceProvider.GetRequiredService<DbConexy>();
                    await db.AdminPaymentPushes.Where(p => p.DueAt <= now && p.EnqueuedAt <= now - Lifetime)
                        .ExecuteUpdateAsync(set => set.SetProperty(p => p.ClaimId, (Guid?)null)
                            .SetProperty(p => p.DueAt, (DateTime?)null)
                            .SetProperty(p => p.Outcome, "expired")
                            .SetProperty(p => p.FinishedAt, now), stoppingToken);
                    await db.AdminPaymentPushes.Where(p => p.FinishedAt < now - Retention)
                        .ExecuteDeleteAsync(stoppingToken);
                    nextCleanup = now.AddHours(1);
                }
            }
            catch (Exception ex) when (!stoppingToken.IsCancellationRequested)
            {
                logger.LogWarning("Admin payment push worker iteration failed ({Error}).", ex.GetType().Name);
            }
        }
        while (await timer.WaitForNextTickAsync(stoppingToken));
    }

    internal async Task DispatchDueAsync(CancellationToken ct)
    {
        if (!push.IsConfigured) return;
        await using var scope = scopes.CreateAsyncScope();
        var db = scope.ServiceProvider.GetRequiredService<DbConexy>();
        var now = time.GetUtcNow().UtcDateTime;
        var due = await db.AdminPaymentPushes.AsNoTracking().Where(p => p.DueAt <= now)
            .OrderBy(p => p.DueAt).ThenBy(p => p.PaymentId).ThenBy(p => p.AdminId)
            .Select(p => new { p.PaymentId, p.AdminId }).Take(16).ToArrayAsync(ct);
        foreach (var key in due)
            await DispatchAsync(db, key.PaymentId, key.AdminId, ct);
    }

    private async Task DispatchAsync(DbConexy db, Guid paymentId, Guid adminId, CancellationToken ct)
    {
        var now = time.GetUtcNow().UtcDateTime;
        var claimId = Guid.NewGuid();
        var entry = db.AdminPaymentPushes.Where(p => p.PaymentId == paymentId && p.AdminId == adminId);
        // Parallel replicas can see the same candidates but only one acquires an outstanding lease.
        if (await entry.Where(p => p.DueAt <= now)
            .ExecuteUpdateAsync(set => set.SetProperty(p => p.ClaimId, claimId)
                .SetProperty(p => p.DueAt, now + Lease)
                .SetProperty(p => p.Attempts, p => p.Attempts + 1), ct) != 1) return;

        var claimed = entry.Where(p => p.ClaimId == claimId);
        var delivery = await claimed.AsNoTracking().SingleOrDefaultAsync(ct);
        if (delivery is null) return;

        string? outcome = null;
        var count = 0;
        if (delivery.EnqueuedAt + Lifetime <= now || delivery.Attempts > RetryDelays.Length + 1)
            outcome = "expired";
        else if (!await db.Users.AnyAsync(u => u.Id == adminId && u.IsAdmin, ct))
            outcome = "not_admin";
        else
        {
            var payment = await db.Payments.AsNoTracking().SingleOrDefaultAsync(p => p.Id == paymentId
                && p.Status == "succeeded" && p.PaidAt != null && p.ActivatedAt != null && p.AmountRub > 0, ct);
            if (payment is null) outcome = "not_settled";
            else
            {
                using var timeout = CancellationTokenSource.CreateLinkedTokenSource(ct);
                timeout.CancelAfter(SendTimeout);
                try { count = await push.SendAsync(adminId, BuildData(payment), timeout.Token); }
                catch (Exception ex) when (!ct.IsCancellationRequested)
                {
                    logger.LogWarning("Admin payment push {PaymentId} attempt {Attempt} failed ({Error}).",
                        paymentId, delivery.Attempts, ex.GetType().Name);
                }

                if (count > 0) outcome = "fcm_accepted";
            }
        }

        now = time.GetUtcNow().UtcDateTime;
        DateTime? next = null;
        if (outcome is null)
        {
            if (delivery.Attempts <= RetryDelays.Length)
            {
                var retryAt = now + RetryDelays[delivery.Attempts - 1];
                if (retryAt < delivery.EnqueuedAt + Lifetime) next = retryAt;
            }
            outcome = next.HasValue ? "retry_no_acceptance" : "not_accepted";
        }

        // Lease identity prevents a stale replica from overwriting the result of a reclaimed attempt.
        if (await claimed.ExecuteUpdateAsync(set => set.SetProperty(p => p.ClaimId, (Guid?)null)
                .SetProperty(p => p.DueAt, next)
                .SetProperty(p => p.Outcome, outcome)
                .SetProperty(p => p.FinishedAt, next.HasValue ? null : (DateTime?)now), ct) != 1) return;

        if (count > 0)
            logger.LogInformation("Admin payment push {PaymentId}: FCM accepted on {DeviceCount} device(s).", paymentId, count);
        else if (next.HasValue)
            logger.LogWarning("Admin payment push {PaymentId}: no FCM acceptance on attempt {Attempt}; retry at {RetryAt}.",
                paymentId, delivery.Attempts, next);
        else
            logger.LogWarning("Admin payment push {PaymentId}: finished without FCM acceptance ({Outcome}).", paymentId, outcome);
    }

    private static Dictionary<string, string> BuildData(PaymentEntity payment)
    {
        var isToken = string.Equals(payment.Kind, PaymentPlanKind.Token, StringComparison.OrdinalIgnoreCase);
        var title = isToken ? "Куплены токены: нужен чек" : "Новая оплата подписки: нужен чек";
        var purchase = isToken
            ? $"{payment.TokenAmount.ToString("N0", Russian)} токенов ({payment.Pool ?? "Coder"})"
            : $"тариф {SubscriptionTierNames.Canonical(payment.Tier)} ({payment.Months} мес.)";
        return new()
        {
            ["type"] = PaymentType,
            ["title"] = title,
            ["body"] = $"Оплачено: {purchase}, {payment.AmountRub.ToString("N0", Russian)} ₽. Оформите чек в «Моём налоге».",
            // The same id on retry lets Android update, rather than stack, the same notification.
            ["taskId"] = payment.Id.ToString(),
        };
    }
}
