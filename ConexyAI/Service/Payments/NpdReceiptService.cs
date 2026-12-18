using System.Text.RegularExpressions;
using ConexyAI.Configuration;
using ConexyAI.Contract;
using ConexyAI.DbContext;
using ConexyAI.Entity;
using ConexyAI.Model;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Options;
using Npgsql;

namespace ConexyAI.Service.Payments;

public static class NpdReceiptStatus
{
    public const string Awaiting = "awaiting";
    public const string ContactMissing = "contact_missing";
    public const string Sending = "sending";
    public const string Sent = "sent";
    public const string SentManually = "sent_manually";
    public const string Failed = "failed";
    public const string Uncertain = "uncertain";
}

public sealed class ReceiptOrderException(string code) : Exception(code)
{
    public string Code { get; } = code;
}

/// <summary>Delivery of a human-issued NPD receipt only. Never registers income or calls the FNS.</summary>
public sealed class NpdReceiptService(
    DbConexy db, INpdReceiptMailer mail, IOptions<OperatorSettings> seller, ILogger<NpdReceiptService> logger)
{
    private static readonly TimeSpan InFlightWindow = TimeSpan.FromMinutes(2);
    private static readonly TimeSpan SendTimeout = TimeSpan.FromSeconds(25);
    private static readonly Regex OfficialPattern = new(
        @"\A(?i:https://lknpd\.nalog\.ru)/api/v1/receipt/(?<inn>[0-9]{12})/(?<id>[A-Za-z0-9][A-Za-z0-9_-]{5,127})/print/?\z",
        RegexOptions.CultureInvariant | RegexOptions.NonBacktracking);
    public const string NotFound = "RECEIPT_ORDER_NOT_FOUND";
    public const string MissingContact = "RECEIPT_CONTACT_MISSING";
    public const string InvalidLink = "RECEIPT_LINK_INVALID";
    public const string ConflictingLink = "RECEIPT_LINK_CONFLICT";
    public const string CannotConfirm = "RECEIPT_CANNOT_CONFIRM";

    public static string? NormalizeOfficialLink(string? supplied, string? sellerInn = null)
    {
        if (string.IsNullOrWhiteSpace(supplied) || supplied.Length > 256) return null;
        var hit = OfficialPattern.Match(supplied.Trim());
        if (!hit.Success) return null;
        var inn = hit.Groups["inn"].Value;
        if (!string.IsNullOrWhiteSpace(sellerInn) && !string.Equals(inn, sellerInn.Trim(), StringComparison.Ordinal))
            return null;
        // Never use a URL supplied by the caller directly. Canonicalizing also gives the unique DB index
        // a single representation. Only the syntax/optional seller INN is checked, not existence or amount.
        return $"https://lknpd.nalog.ru/api/v1/receipt/{inn}/{hit.Groups["id"].Value}/print";
    }

    private IQueryable<PaymentEntity> VerifiedPayments() => db.Payments.Where(p =>
        p.PaidAt != null && p.ActivatedAt != null && p.Status == "succeeded" &&
        p.ProviderPaymentId != "" && p.AmountRub > 0);

    private IQueryable<PaymentEntity> Tracked(Guid id) =>
        VerifiedPayments().Where(p => p.Id == id && p.ReceiptStatus != null);

    private static string? VisibleStatus(PaymentEntity p, DateTime now) =>
        p.ReceiptStatus == NpdReceiptStatus.Sending && (p.ReceiptAttemptedAt is null || p.ReceiptAttemptedAt <= now - InFlightWindow)
            ? NpdReceiptStatus.Uncertain
            : p.ReceiptStatus;

    public static PaymentReceiptDetails? OwnerDetails(PaymentEntity p) =>
        p.Status == "succeeded" && p.PaidAt.HasValue && p.ActivatedAt.HasValue &&
        p.ProviderPaymentId.Length != 0 && p.AmountRub > 0 && VisibleStatus(p, DateTime.UtcNow) is { } status
            ? new(status, p.ReceiptOfficialUrl, p.ReceiptEmailAcceptedAt, p.ReceiptEmail)
            : null;

    private static AdminPaymentReceiptItem AdminDetails(PaymentEntity p) => new(
        p.Id, p.PaidAt!.Value, p.AmountRub, SubscriptionTierNames.Canonical(p.PlanId),
        SubscriptionTierNames.Canonical(p.Tier), p.Kind, ServiceName(p), p.ReceiptEmail,
        VisibleStatus(p, DateTime.UtcNow)!, p.ReceiptOfficialUrl, p.ReceiptEmailAcceptedAt);

    private static string ServiceName(PaymentEntity p) => p.ReceiptServiceName
        ?? $"Доступ к сервису ConexyAI, {SubscriptionTierNames.Canonical(p.PlanId)}";

    private static (int Page, int Size) FixPage(int page, int pageSize) =>
        (Math.Clamp(page, 1, 100_000), Math.Clamp(pageSize, 1, 100));

    public async Task<ReceiptPage<PaymentHistoryItem>> HistoryAsync(Guid owner, int page, int pageSize, CancellationToken ct)
    {
        (page, pageSize) = FixPage(page, pageSize);
        var query = VerifiedPayments().AsNoTracking().Where(p => p.UserId == owner);
        var count = await query.CountAsync(ct);
        var rows = await query.OrderByDescending(p => p.PaidAt).ThenByDescending(p => p.Id)
            .Skip((page - 1) * pageSize).Take(pageSize).ToListAsync(ct);
        return new(rows.Select(p => new PaymentHistoryItem(p.Id, p.PaidAt!.Value, p.AmountRub,
            SubscriptionTierNames.Canonical(p.PlanId), SubscriptionTierNames.Canonical(p.Tier), p.Kind, OwnerDetails(p)))
            .ToArray(), count, page, pageSize);
    }

    public async Task<ReceiptPage<AdminPaymentReceiptItem>> AdminQueueAsync(bool sent, int page, int pageSize, CancellationToken ct)
    {
        (page, pageSize) = FixPage(page, pageSize);
        var query = VerifiedPayments().AsNoTracking().Where(p => p.ReceiptStatus != null);
        query = sent
            ? query.Where(p => p.ReceiptStatus == NpdReceiptStatus.Sent || p.ReceiptStatus == NpdReceiptStatus.SentManually)
            : query.Where(p => p.ReceiptStatus != NpdReceiptStatus.Sent && p.ReceiptStatus != NpdReceiptStatus.SentManually);
        var count = await query.CountAsync(ct);
        var ordered = sent ? query.OrderByDescending(p => p.PaidAt) : query.OrderBy(p => p.PaidAt);
        var rows = await ordered.ThenBy(p => p.Id).Skip((page - 1) * pageSize).Take(pageSize).ToListAsync(ct);
        return new(rows.Select(AdminDetails).ToArray(), count, page, pageSize);
    }

    private async Task<PaymentEntity> LoadAsync(Guid id, CancellationToken ct) =>
        await Tracked(id).AsNoTracking().SingleOrDefaultAsync(ct) ?? throw new ReceiptOrderException(NotFound);

    public async Task<AdminPaymentReceiptItem> SendAsync(Guid id, Guid admin, string? suppliedLink, CancellationToken ct)
    {
        var order = await LoadAsync(id, ct);
        if (order.ReceiptEmail is not { } recipient || NpdReceiptContact.Normalize(recipient) is null)
            throw new ReceiptOrderException(MissingContact);

        var url = suppliedLink is null ? null : NormalizeOfficialLink(suppliedLink, seller.Value.Inn)
            ?? throw new ReceiptOrderException(InvalidLink);
        if (url is not null && order.ReceiptOfficialUrl is { } locked && locked != url)
            throw new ReceiptOrderException(ConflictingLink);

        var previous = order.ReceiptStatus;
        if (previous == NpdReceiptStatus.Awaiting)
        {
            if (url is null) throw new ReceiptOrderException(InvalidLink);
        }
        else if (previous == NpdReceiptStatus.Failed && suppliedLink is null)
        {
            // Validate again if the operator changed the seller INN since a definite rejection.
            url = NormalizeOfficialLink(order.ReceiptOfficialUrl, seller.Value.Inn)
                ?? throw new ReceiptOrderException(InvalidLink);
        }
        else
        {
            // Replaying the original HTTP request is not an explicit retry. Sent, in-flight,
            // ambiguous, and missing-contact rows never lead to another mail delivery.
            return AdminDetails(order);
        }

        ct.ThrowIfCancellationRequested();
        using var claimTimeout = new CancellationTokenSource(TimeSpan.FromSeconds(10));
        var attempt = Guid.NewGuid();
        var now = DateTime.UtcNow;
        int claimed;
        try
        {
            claimed = await Tracked(id)
                .Where(p => p.ReceiptStatus == previous && p.ReceiptOfficialUrl == order.ReceiptOfficialUrl &&
                    p.ReceiptEmail == recipient)
                .ExecuteUpdateAsync(set => set
                    .SetProperty(p => p.ReceiptStatus, NpdReceiptStatus.Sending)
                    .SetProperty(p => p.ReceiptOfficialUrl, url)
                    .SetProperty(p => p.ReceiptAttempt, attempt)
                    .SetProperty(p => p.ReceiptLastAdminId, admin)
                    .SetProperty(p => p.ReceiptAttemptedAt, now), claimTimeout.Token);
        }
        catch (PostgresException ex) when (IsDuplicateLink(ex))
        {
            throw new ReceiptOrderException(ConflictingLink);
        }
        catch (DbUpdateException ex) when (ex.InnerException is PostgresException pg && IsDuplicateLink(pg))
        {
            throw new ReceiptOrderException(ConflictingLink);
        }

        if (claimed == 0)
        {
            var current = await LoadAsync(id, ct);
            if (suppliedLink is not null && current.ReceiptOfficialUrl is { } winner && winner != url)
                throw new ReceiptOrderException(ConflictingLink);
            return AdminDetails(current);
        }

        // The atomic database claim comes before contacting SMTP. A disconnecting admin browser
        // cannot abort the state machine midway. A process crash leaves 'sending' as 'uncertain'
        // after the grace window; no other process may take over and accidentally send a second mail.
        ReceiptMailOutcome outcome;
        using (var sendTimeout = new CancellationTokenSource(SendTimeout))
        {
            try { outcome = await mail.SendAsync(new(id, recipient, url!, ServiceName(order), order.AmountRub), sendTimeout.Token); }
            catch (Exception ex)
            {
                // Transport exception strings may contain the recipient and/or URL; never log them.
                logger.LogWarning("NPD receipt mail ended without a definitive result ({Type}), order {PaymentId}.",
                    ex.GetType().Name, id);
                outcome = ReceiptMailOutcome.Unknown;
            }
        }

        var endStatus = outcome switch
        {
            ReceiptMailOutcome.AcceptedBySmtp => NpdReceiptStatus.Sent,
            ReceiptMailOutcome.RejectedBeforeAcceptance => NpdReceiptStatus.Failed,
            _ => NpdReceiptStatus.Uncertain,
        };
        DateTime? acceptedAt = outcome == ReceiptMailOutcome.AcceptedBySmtp ? DateTime.UtcNow : null;
        using var finalizeTimeout = new CancellationTokenSource(TimeSpan.FromSeconds(10));
        await Tracked(id)
            .Where(p => p.ReceiptStatus == NpdReceiptStatus.Sending && p.ReceiptAttempt == attempt)
            .ExecuteUpdateAsync(set => set.SetProperty(p => p.ReceiptStatus, endStatus)
                .SetProperty(p => p.ReceiptEmailAcceptedAt, acceptedAt), finalizeTimeout.Token);
        logger.LogInformation("Admin {AdminId} handled NPD receipt for {PaymentId}: {Status}.", admin, id, endStatus);
        return AdminDetails(await LoadAsync(id, finalizeTimeout.Token));
    }

    public async Task<AdminPaymentReceiptItem> ConfirmSentAsync(Guid id, Guid admin, CancellationToken ct)
    {
        var row = await LoadAsync(id, ct);
        var now = DateTime.UtcNow;
        if (row.ReceiptStatus is NpdReceiptStatus.Sent or NpdReceiptStatus.SentManually) return AdminDetails(row);
        if (row.ReceiptOfficialUrl is null || VisibleStatus(row, now) is not (NpdReceiptStatus.Uncertain or NpdReceiptStatus.Failed))
            throw new ReceiptOrderException(CannotConfirm);

        var cutoff = now - InFlightWindow;
        var updated = await Tracked(id).Where(p =>
                p.ReceiptOfficialUrl == row.ReceiptOfficialUrl &&
                (p.ReceiptStatus == NpdReceiptStatus.Uncertain || p.ReceiptStatus == NpdReceiptStatus.Failed ||
                 (p.ReceiptStatus == NpdReceiptStatus.Sending && (p.ReceiptAttemptedAt == null || p.ReceiptAttemptedAt <= cutoff))))
            .ExecuteUpdateAsync(set => set.SetProperty(p => p.ReceiptStatus, NpdReceiptStatus.SentManually)
                .SetProperty(p => p.ReceiptLastAdminId, admin).SetProperty(p => p.ReceiptManuallyConfirmedAt, now), ct);
        var current = await LoadAsync(id, ct);
        if (current.ReceiptStatus is not (NpdReceiptStatus.Sent or NpdReceiptStatus.SentManually))
            throw new ReceiptOrderException(CannotConfirm);
        if (updated != 0)
            logger.LogInformation("Admin {AdminId} manually confirmed dispatch of NPD receipt for {PaymentId}.", admin, id);
        return AdminDetails(current);
    }

    private static bool IsDuplicateLink(PostgresException ex) =>
        ex.SqlState == PostgresErrorCodes.UniqueViolation && ex.ConstraintName == "IX_payments_ReceiptOfficialUrl";
}
