using ConexyAI.DbContext;
using ConexyAI.Entity;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Logging;

namespace ConexyAI.Repository;

// YOOKASSA: добавлено 2026-09-27
/// <summary>
/// Один успешный платёж для админской сводки (для ручного пробития чеков в «Мой налог»).
/// Email/имя берём из пользователя; оба могут быть <c>null</c> — например, у аккаунта только с GitHub.
/// </summary>
public record AdminPaymentRow(
    Guid PaymentId,
    DateTime PaidAt,
    int AmountRub,
    string PlanId,
    string Tier,
    Guid UserId,
    string? Email,
    string? GitHubUsername);

public interface IPaymentRepository
{
    Task AddAsync(PaymentEntity payment, CancellationToken ct = default);

    Task<PaymentEntity?> GetByIdAsync(Guid id, CancellationToken ct = default);

    /// <summary>Платёж по его идентификатору в ЮKassa — так вебхук находит нашу строку.</summary>
    Task<PaymentEntity?> GetByProviderIdAsync(string providerPaymentId, CancellationToken ct = default);

    /// <summary>In one short transaction, reuse an open order or commit its immutable create request.</summary>
    Task<PaymentEntity> ReserveCheckoutAsync(PaymentEntity proposal, string[] planKeys, CancellationToken ct);

    /// <summary>May fill in an absent provider ID, never change an existing binding or terminal state.</summary>
    Task<bool> TryBindProviderAsync(Guid id, string providerId, CancellationToken ct);

    /// <summary>Retire only an unbound order whose absence was confirmed after the safe retry window.</summary>
    Task<bool> ExpireUnboundAsync(Guid id, CancellationToken ct);

    /// <summary>
    /// Успешные платежи за период (для админской сводки). Диапазон — <paramref name="fromUtc"/> включительно,
    /// <paramref name="toUtcExclusive"/> исключительно.
    /// </summary>
    Task<IReadOnlyList<AdminPaymentRow>> GetSucceededForPeriodAsync(
        DateTime fromUtc, DateTime toUtcExclusive, CancellationToken ct = default);

    /// <summary>Atomically finalizes the payment and its grant in the same scoped database transaction.</summary>
    Task<bool> TryActivateAsync(Guid paymentId, DateTime now, Func<CancellationToken, Task<bool>> grant, CancellationToken ct = default, DateTime? paidAt = null);

    /// <summary>Records a provider-verified cancellation without overwriting a successful activation.</summary>
    Task SetCanceledAsync(Guid paymentId, CancellationToken ct = default);
}

public class PaymentRepository : IPaymentRepository
{
    private readonly DbConexy _context;
    private readonly ILogger<PaymentRepository>? _logger;

    public PaymentRepository(DbConexy context, ILogger<PaymentRepository>? logger = null)
    {
        _context = context;
        _logger = logger;
    }

    public async Task AddAsync(PaymentEntity payment, CancellationToken ct = default)
    {
        await _context.Payments.AddAsync(payment, ct);
        await _context.SaveChangesAsync(ct);
    }

    public Task<PaymentEntity?> GetByIdAsync(Guid id, CancellationToken ct = default) =>
        _context.Payments.AsNoTracking().FirstOrDefaultAsync(p => p.Id == id, ct);

    public Task<PaymentEntity?> GetByProviderIdAsync(string providerPaymentId, CancellationToken ct = default) =>
        _context.Payments.AsNoTracking().FirstOrDefaultAsync(p => p.ProviderPaymentId == providerPaymentId, ct);

    public async Task<PaymentEntity> ReserveCheckoutAsync(PaymentEntity proposal, string[] planKeys, CancellationToken ct)
    {
        async Task<PaymentEntity> SelectOrInsertAsync()
        {
            var active = await _context.Payments.AsNoTracking()
                .Where(p => p.UserId == proposal.UserId && planKeys.Contains(p.PlanId.ToUpper()) &&
                    p.ActivatedAt == null && (p.Status == "pending" || p.Status == "waiting_for_capture" || p.Status == "succeeded"))
                .OrderByDescending(p => p.CreatedAt).ThenBy(p => p.Id).FirstOrDefaultAsync(ct);
            if (active is not null) return active;
            await AddAsync(proposal, ct);
            return proposal;
        }

        // All production replicas use PostgreSQL. Serialize reservation, NOT network calls, on the
        // existing user row. READ COMMITTED's next statement observes the preceding reservation.
        if (!_context.Database.IsRelational()) return await SelectOrInsertAsync();
        await using var tx = await _context.Database.BeginTransactionAsync(System.Data.IsolationLevel.ReadCommitted, ct);
        await _context.Database.ExecuteSqlInterpolatedAsync(
            $"SELECT 1 FROM users WHERE \"Id\" = {proposal.UserId} FOR UPDATE", ct);
        // A concurrently deleted account has no user row to lock: do not reserve an orphan order.
        if (!await _context.Users.AnyAsync(u => u.Id == proposal.UserId, ct))
            throw new ArgumentException("Аккаунт не найден.");
        var chosen = await SelectOrInsertAsync();
        await tx.CommitAsync(ct);
        return chosen;
    }

    public async Task<bool> TryBindProviderAsync(Guid id, string providerId, CancellationToken ct)
    {
        if (string.IsNullOrEmpty(providerId) || providerId.Length > 64) return false;
        var query = _context.Payments.Where(p => p.Id == id &&
            (p.ProviderPaymentId == "" || p.ProviderPaymentId == providerId));
        if (_context.Database.IsRelational())
            return await query.ExecuteUpdateAsync(s => s.SetProperty(p => p.ProviderPaymentId, providerId)
                .SetProperty(p => p.CheckoutRequestJson, (string?)null), ct) == 1;

        var row = await query.SingleOrDefaultAsync(ct);
        if (row is null) return false;
        row.ProviderPaymentId = providerId;
        row.CheckoutRequestJson = null;
        await _context.SaveChangesAsync(ct);
        return true;
    }

    public async Task<bool> ExpireUnboundAsync(Guid id, CancellationToken ct)
    {
        var query = _context.Payments.Where(p => p.Id == id && p.ProviderPaymentId == "" &&
            p.Status == "pending" && p.PaidAt == null && p.ActivatedAt == null);
        if (_context.Database.IsRelational())
            return await query.ExecuteUpdateAsync(s => s.SetProperty(p => p.Status, "expired")
                .SetProperty(p => p.CheckoutRequestJson, (string?)null), ct) == 1;
        var row = await query.SingleOrDefaultAsync(ct);
        if (row is null) return false;
        row.Status = "expired";
        row.CheckoutRequestJson = null;
        await _context.SaveChangesAsync(ct);
        return true;
    }

    public async Task<IReadOnlyList<AdminPaymentRow>> GetSucceededForPeriodAsync(
        DateTime fromUtc, DateTime toUtcExclusive, CancellationToken ct = default)
    {
        // «Успешный» = PaidAt проставлен, и только после подтверждения через API (см. PaymentService).
        var payments = await _context.Payments
            .AsNoTracking()
            .Where(p => p.PaidAt != null && p.PaidAt >= fromUtc && p.PaidAt < toUtcExclusive)
            .OrderBy(p => p.PaidAt)
            .ToListAsync(ct);

        if (payments.Count == 0) return Array.Empty<AdminPaymentRow>();

        // Один запрос на всех пользователей вместо обращения к БД на каждую строку.
        var userIds = payments.Select(p => p.UserId).Distinct().ToList();
        var users = await _context.Users
            .AsNoTracking()
            .Where(u => userIds.Contains(u.Id))
            .Select(u => new { u.Id, u.Email, u.GitHubUsername })
            .ToListAsync(ct);
        var byId = users.ToDictionary(u => u.Id);

        return payments
            .Select(p =>
            {
                byId.TryGetValue(p.UserId, out var user);
                return new AdminPaymentRow(
                    p.Id, p.PaidAt!.Value, p.AmountRub, Model.SubscriptionTierNames.Canonical(p.PlanId), Model.SubscriptionTierNames.Canonical(p.Tier), p.UserId, user?.Email, user?.GitHubUsername);
            })
            .ToList();
    }

    public async Task<bool> TryActivateAsync(
        Guid paymentId, DateTime now, Func<CancellationToken, Task<bool>> grant, CancellationToken ct = default, DateTime? paidAt = null)
    {
        if (_context.Database.IsRelational())
        {
            // The grant callback uses IUserRepository resolved in the same scope, sharing DbConexy.
            // If either statement fails or the process stops, neither the marker nor access commits.
            await using var tx = await _context.Database.BeginTransactionAsync(ct);
            var rows = await _context.Payments
                .Where(p => p.Id == paymentId && p.ActivatedAt == null)
                .ExecuteUpdateAsync(s => s
                    .SetProperty(p => p.Status, "succeeded")
                    .SetProperty(p => p.PaidAt, p => p.PaidAt ?? paidAt ?? now)
                    .SetProperty(p => p.ActivatedAt, now), ct);
            if (rows == 0 || !await grant(ct)) return false;
            await EnqueueAdminPaymentPushesAsync(paymentId, now, ct);
            await tx.CommitAsync(ct);

            // ExecuteUpdate bypasses tracking; reload only after the commit is durable.
            if (_context.Payments.Local.FirstOrDefault(p => p.Id == paymentId) is { } tracked)
                await _context.Entry(tracked).ReloadAsync(CancellationToken.None);
            return true;
        }

        // The non-relational provider is used by unit tests. PostgreSQL supplies atomicity in production.
        var payment = await _context.Payments.FirstOrDefaultAsync(p => p.Id == paymentId, ct);
        if (payment is null) return false;
        await _context.Entry(payment).ReloadAsync(ct);
        if (payment.ActivatedAt is not null || !await grant(ct)) return false;
        payment.Status = "succeeded";
        payment.PaidAt ??= paidAt ?? now;
        payment.ActivatedAt = now;
        await EnqueueAdminPaymentPushesAsync(paymentId, now, ct);
        return true;
    }

    private async Task EnqueueAdminPaymentPushesAsync(Guid paymentId, DateTime now, CancellationToken ct)
    {
        // Outbox rows become visible only if the confirmed settlement and the access grant commit.
        // Capture existing administrators now; a later promotion must not subscribe to old payments.
        var admins = await _context.Users.AsNoTracking().Where(u => u.IsAdmin).Select(u => u.Id).ToListAsync(ct);
        if (admins.Count == 0)
            _logger?.LogWarning("No administrator recipients for payment push {PaymentId}.", paymentId);
        _context.AdminPaymentPushes.AddRange(admins.Select(adminId => new AdminPaymentPushEntity
        {
            PaymentId = paymentId, AdminId = adminId, EnqueuedAt = now, DueAt = now,
        }));
        await _context.SaveChangesAsync(ct);
    }

    public async Task SetCanceledAsync(Guid paymentId, CancellationToken ct = default)
    {
        var query = _context.Payments.Where(p => p.Id == paymentId && p.ActivatedAt == null && p.PaidAt == null);
        if (_context.Database.IsRelational())
        {
            await query.ExecuteUpdateAsync(s => s.SetProperty(p => p.Status, "canceled"), ct);
            return;
        }

        var payment = await query.SingleOrDefaultAsync(ct);
        if (payment is null) return;
        payment.Status = "canceled";
        await _context.SaveChangesAsync(ct);
    }
}
