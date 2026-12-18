using System.Text.Json;
using ConexyAI.Configuration;
using ConexyAI.Contract;
using ConexyAI.Entity;
using ConexyAI.Model;
using ConexyAI.Repository;
using ConexyAI.Service.Admin;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Options;

namespace ConexyAI.Service.Payments;

// YOOKASSA: добавлено 2026-09-27
/// <summary>
/// Платежи за тарифы: создание платежа в ЮKassa, чтение статуса и выдача тарифа по уведомлению.
/// Сумма берётся из серверного каталога (<see cref="PaymentPlansOptions"/>), а не из запроса клиента.
/// </summary>
public interface IPaymentService
{
    /// <summary>Создаёт платёж и возвращает ссылку для редиректа пользователя.</summary>
    /// <param name="returnUrlBase">
    /// YOOKASSA_MULTIDOMAIN: адрес сайта, на который ЮKassa вернёт человека после оплаты. Берётся из
    /// хоста запроса (см. PaymentsController), поэтому покупка, начатая на conexy.ru, возвращает туда же.
    /// Пусто — адрес из настройки YooKassa:ReturnUrlBase.
    /// </param>
    Task<CreatePaymentResponse> CreateAsync(Guid userId, string planId, CancellationToken ct = default, string? returnUrlBase = null, Guid? reservedId = null, string? receiptEmail = null);

    /// <summary>Get a local order ID without contacting the payment provider.</summary>
    Task<PaymentReservation> ReserveAsync(Guid userId, string planId, CancellationToken ct = default, string? returnUrlBase = null, string? receiptEmail = null);

    /// <summary>Статус своего платежа (для страницы возврата). <c>null</c> — платежа нет/чужой.</summary>
    Task<PaymentStatusResponse?> GetStatusAsync(Guid userId, Guid paymentId, CancellationToken ct = default);

    /// <summary>
    /// Обрабатывает уведомление ЮKassa. Статус из тела — только подсказка: перед выдачей тарифа
    /// платёж перепроверяется через API (источник истины).
    /// </summary>
    Task HandleNotificationAsync(string eventName, string providerPaymentId, string providerStatus, CancellationToken ct = default, Guid? localOrderHint = null);
}

public class PaymentService : IPaymentService
{
    private readonly IYooKassaClient _client;
    private readonly IPaymentRepository _payments;
    private readonly IUserRepository _users;
    private readonly PaymentPlansOptions _plans;
    private readonly YooKassaSettings _settings;
    private readonly ILogger<PaymentService> _logger;
    // ADMIN_ALERTS: необязателен — тесты платят без push, прод получает уведомление владельцу.
    private readonly IAdminNotifier? _adminNotifier;

    public PaymentService(
        IYooKassaClient client,
        IPaymentRepository payments,
        IUserRepository users,
        IOptions<PaymentPlansOptions> plans,
        IOptions<YooKassaSettings> settings,
        ILogger<PaymentService> logger,
        IAdminNotifier? adminNotifier = null)
    {
        _client = client;
        _payments = payments;
        _users = users;
        _plans = plans.Value;
        _settings = settings.Value;
        _logger = logger;
        _adminNotifier = adminNotifier;
    }

    private async Task<(PaymentEntity Proposal, string[] Keys)> PrepareAsync(Guid userId, string planId, string? returnUrlBase, string? receiptEmail, CancellationToken ct)
    {
        planId = SubscriptionTierNames.Canonical(planId);
        var plan = _plans.Find(planId)
            ?? throw new ArgumentException($"Неизвестный тариф '{planId}'.");

        if (!_client.IsConfigured)
            throw new InvalidOperationException("Приём платежей не настроен: задайте YooKassa__ShopId и YooKassa__SecretKey.");

        // Find() accepts case-insensitive input (and legacy ProMax), while the stored/wire identity has
        // one stable spelling for new orders. Old orders keep their exact, original metadata.
        planId = _plans.Plans.Keys.Select(SubscriptionTierNames.Canonical)
            .First(k => string.Equals(k, planId, StringComparison.OrdinalIgnoreCase));
        var keys = planId == nameof(SubscriptionTier.Max)
            ? new[] { planId.ToUpperInvariant(), SubscriptionTierNames.LegacyMax.ToUpperInvariant() }
            : new[] { planId.ToUpperInvariant() };
        var user = await _users.GetByIdAsync(userId, ct)
            ?? throw new ArgumentException("Аккаунт не найден.");
        var normalized = NpdReceiptContact.Normalize(receiptEmail);
        if (receiptEmail is not null && normalized is null) throw new ReceiptEmailInvalidException();
        // Old clients do not offer a contact input. Reuse an actually verified address only;
        // never guess from a later account profile (GitHub may refresh it independently).
        normalized ??= user.EmailConfirmed ? NpdReceiptContact.Normalize(user.Email) : null;
        var title = string.IsNullOrWhiteSpace(plan.Title) ? $"Тариф {plan.Tier}" : plan.Title.Trim();
        var proposal = new PaymentEntity
        {
            UserId = userId, PlanId = planId, Tier = SubscriptionTierNames.Canonical(plan.Tier),
            Months = plan.Months, AmountRub = plan.AmountRub, Kind = plan.Kind,
            TokenAmount = plan.TokenAmount, Pool = plan.Pool,
            IdempotenceKey = Guid.NewGuid().ToString("N"),
            ReceiptStatus = normalized is null ? NpdReceiptStatus.ContactMissing : NpdReceiptStatus.Awaiting,
            ReceiptEmail = normalized,
            ReceiptServiceName = title.Length <= 192 ? title : title[..192],
        };
        proposal.CheckoutRequestJson = JsonSerializer.Serialize(new YooKassaPaymentRequest(
            plan.AmountRub, string.IsNullOrWhiteSpace(plan.Title) ? $"Тариф {plan.Tier}" : plan.Title,
            BuildReturnUrl(proposal.Id, returnUrlBase), new Dictionary<string, string>
            {
                ["paymentId"] = proposal.Id.ToString(), ["userId"] = userId.ToString(), ["planId"] = planId,
            }, user.Email));

        return (proposal, keys);
    }

    public async Task<PaymentReservation> ReserveAsync(Guid userId, string planId, CancellationToken ct = default, string? returnUrlBase = null, string? receiptEmail = null)
    {
        var (proposal, keys) = await PrepareAsync(userId, planId, returnUrlBase, receiptEmail, ct);
        var order = await _payments.ReserveCheckoutAsync(proposal, keys, ct);
        return new(order.Id, SubscriptionTierNames.Canonical(order.PlanId), order.ReceiptEmail);
    }

    public async Task<CreatePaymentResponse> CreateAsync(Guid userId, string planId, CancellationToken ct = default, string? returnUrlBase = null, Guid? reservedId = null, string? receiptEmail = null)
    {
        // Modern clients persist the reservation before any provider call. A retry of that logical
        // purchase always returns its own status, even after a fast webhook has already granted it.
        (PaymentEntity Proposal, string[] Keys)? fresh = reservedId is null
            ? await PrepareAsync(userId, planId, returnUrlBase, receiptEmail, ct) : null;

        // Multiple historical orders can exist for the same plan. Bound the number inspected per click.
        PaymentEntity? payment = null;
        for (var n = 0; n < 8; n++)
        {
            if (reservedId is { } id)
            {
                payment = await _payments.GetByIdAsync(id, ct);
                if (payment is null || payment.UserId != userId || !string.Equals(
                        SubscriptionTierNames.Canonical(payment.PlanId), SubscriptionTierNames.Canonical(planId), StringComparison.OrdinalIgnoreCase))
                    throw new CheckoutNotFoundException();
                planId = SubscriptionTierNames.Canonical(payment.PlanId);
                if (payment.ActivatedAt != null && payment.PaidAt != null)
                    return new(payment.Id, "succeeded", BuildReturnUrl(payment.Id, returnUrlBase), payment.AmountRub, planId);
                if (payment.Status is "canceled" or "expired")
                    return new(payment.Id, "canceled", BuildReturnUrl(payment.Id, returnUrlBase), payment.AmountRub, planId);
                if (!_client.IsConfigured) throw new InvalidOperationException("Приём платежей не настроен.");
            }
            else
            {
                payment = await _payments.ReserveCheckoutAsync(fresh!.Value.Proposal, fresh.Value.Keys, ct);
                planId = SubscriptionTierNames.Canonical(payment.PlanId);
            }
            var isNew = fresh.HasValue && payment.Id == fresh.Value.Proposal.Id;
            var now = DateTime.UtcNow;
            var age = now - payment.CreatedAt;
            var providerId = payment.ProviderPaymentId;
            if (string.IsNullOrEmpty(providerId))
            {
                YooKassaPayment? found;
                // YooKassa retains a create key for 24h only. Never replay it at/after the safety cutoff
                // or for a v9 row without the exact original request (including checkout domain / receipt).
                if (age >= TimeSpan.Zero && age < ReplayWindow && payment.CheckoutRequestJson is { } frozen)
                {
                    var request = JsonSerializer.Deserialize<YooKassaPaymentRequest>(frozen)
                        ?? throw new CheckoutReviewException(payment.Id);
                    try
                    {
                        found = await _client.CreatePaymentAsync(request, payment.IdempotenceKey, ct);
                    }
                    catch (Exception ex) when (!isNew && !ct.IsCancellationRequested &&
                        ex is HttpRequestException or OperationCanceledException or YooKassaException)
                    {
                        // A repeated failure (including an ambiguous HTTP 500) isn't a rejection.
                        // A positive merchant lookup can recover now; absence never creates a new key.
                        found = await _client.FindByLocalOrderAsync(payment.Id, payment.CreatedAt.AddMinutes(-5),
                            DateTime.UtcNow, ct);
                        if (found is null) throw;
                    }
                }
                else
                {
                    // Provider history is time-limited. Never treat a partial/out-of-range scan as absence.
                    if (age < TimeSpan.Zero || age > TimeSpan.FromDays(365 * 2)) throw new CheckoutReviewException(payment.Id);
                    found = await _client.FindByLocalOrderAsync(payment.Id, payment.CreatedAt.AddMinutes(-5),
                        now < payment.CreatedAt + ReconcileWindow ? now : payment.CreatedAt + ReconcileWindow, ct);
                    if (found is null)
                    {
                        if (age < ReconcileWindow) throw new CheckoutReviewException(payment.Id);
                        // No provider order exists anywhere in the complete possible create window.
                        // A simultaneous webhook/link wins the compare-and-set; always re-read.
                        await _payments.ExpireUnboundAsync(payment.Id, ct);
                        continue;
                    }
                }
                if (!Matches(payment, found) || !await _payments.TryBindProviderAsync(payment.Id, found.Id, ct))
                    throw new CheckoutReviewException(payment.Id);
                providerId = found.Id;
                payment.ProviderPaymentId = providerId;
            }

            // Even a replayed POST may return its original, now stale, pending response. Only the current
            // GET status can supply a live redirect, confirm cancellation, or authorize a grant.
            var verified = await _client.GetPaymentAsync(providerId, ct);
            if (verified is null || verified.Id != providerId || !Matches(payment, verified))
                throw new CheckoutReviewException(payment.Id);
            var returnUrl = BuildReturnUrl(payment.Id, returnUrlBase);
            if (verified.Status == "canceled")
            {
                await _payments.SetCanceledAsync(payment.Id, ct);
                if (isNew || reservedId.HasValue)
                    return new(payment.Id, "canceled", returnUrl, payment.AmountRub, planId);
                continue; // Reserve a new order (or another remaining historical order), under the lock.
            }
            if (verified.Status == "succeeded")
            {
                await ActivateAsync(payment, verified.CapturedAt, ct);
                var actual = await GetStatusAsync(userId, payment.Id, ct);
                if (actual?.Status != "succeeded") throw new CheckoutReviewException(payment.Id);
                return new(payment.Id, "succeeded", returnUrl, payment.AmountRub, planId);
            }
            if (age >= PendingReviewAge || verified.ExpiresAt <= DateTimeOffset.UtcNow)
                throw new CheckoutReviewException(payment.Id);
            if (verified.Status == "waiting_for_capture")
                return new(payment.Id, "pending", returnUrl, payment.AmountRub, planId);
            if (verified.Status != "pending") throw new CheckoutReviewException(payment.Id);
            if (string.IsNullOrEmpty(verified.ConfirmationUrl))
                return new(payment.Id, "pending", returnUrl, payment.AmountRub, planId);
            if (!Uri.TryCreate(verified.ConfirmationUrl, UriKind.Absolute, out var url) || url.Scheme != Uri.UriSchemeHttps)
                throw new CheckoutReviewException(payment.Id);
            return new(payment.Id, "pending", url.AbsoluteUri, payment.AmountRub, planId);
        }
        throw new CheckoutReviewException(payment!.Id);
    }

    private static readonly TimeSpan ReplayWindow = TimeSpan.FromHours(23);
    private static readonly TimeSpan ReconcileWindow = TimeSpan.FromHours(25);
    private static readonly TimeSpan PendingReviewAge = TimeSpan.FromHours(48);

    // Every money/ownership field is from the authenticated merchant API, including when a webhook
    // provides the *hint* to locate an orphan. In particular do not normalize the historical plan ID.
    private static bool Matches(PaymentEntity local, YooKassaPayment remote) =>
        !string.IsNullOrEmpty(remote.Id) && remote.Id.Length <= 64 &&
        remote.Amount == local.AmountRub && remote.Amount > 0 && remote.Currency == "RUB" &&
        remote.Metadata is { } meta && meta.TryGetValue("paymentId", out var order) &&
        Guid.TryParse(order, out var orderId) && orderId == local.Id &&
        meta.TryGetValue("userId", out var owner) && Guid.TryParse(owner, out var userId) && userId == local.UserId &&
        meta.TryGetValue("planId", out var id) && string.Equals(id, local.PlanId, StringComparison.Ordinal);

    public async Task<PaymentStatusResponse?> GetStatusAsync(Guid userId, Guid paymentId, CancellationToken ct = default)
    {
        var payment = await _payments.GetByIdAsync(paymentId, ct);
        if (payment is null || payment.UserId != userId) return null;

        // Only a committed grant is a success. Old rows may have a provider status written
        // before granting, or after a webhook whose body was not confirmed by the provider.
        var status = payment.ActivatedAt is not null && payment.PaidAt is not null
            ? "succeeded" : payment.Status is "canceled" or "expired" ? "canceled"
            : DateTime.UtcNow - payment.CreatedAt >= PendingReviewAge ? "review" : "pending";
        return new PaymentStatusResponse(payment.Id, status, SubscriptionTierNames.Canonical(payment.PlanId), SubscriptionTierNames.Canonical(payment.Tier), payment.AmountRub, payment.Kind, NpdReceiptService.OwnerDetails(payment));
    }

    public async Task HandleNotificationAsync(
        string eventName,
        string providerPaymentId,
        string providerStatus,
        CancellationToken ct = default,
        Guid? localOrderHint = null)
    {
        if (providerStatus is not ("succeeded" or "canceled") ||
            string.IsNullOrEmpty(providerPaymentId) || providerPaymentId.Length > 64) return;
        var payment = await _payments.GetByProviderIdAsync(providerPaymentId, ct);
        if (payment is null && localOrderHint is { } orderId)
        {
            // The body supplies a lookup hint only. Reject irrelevant notifications locally to
            // avoid initiating authenticated upstream requests for arbitrary, unknown IDs.
            payment = await _payments.GetByIdAsync(orderId, ct);
            if (payment is not null && payment.ProviderPaymentId != "" && payment.ProviderPaymentId != providerPaymentId)
                return;
        }
        if (payment is null || payment.ActivatedAt is not null) return;

        var verified = await _client.GetPaymentAsync(providerPaymentId, ct);
        if (verified is null || verified.Id != providerPaymentId || !Matches(payment, verified))
        {
            _logger.LogWarning("Payment {PaymentId}: notification did not match a verified checkout.", payment.Id);
            return;
        }
        if (verified.Status is not ("succeeded" or "canceled")) return;
        if (payment.ProviderPaymentId == "")
        {
            if (!await _payments.TryBindProviderAsync(payment.Id, providerPaymentId, ct)) return;
            payment.ProviderPaymentId = providerPaymentId;
        }
        if (verified.Status == "canceled") await _payments.SetCanceledAsync(payment.Id, ct);
        else await ActivateAsync(payment, verified.CapturedAt, ct);
    }

    private async Task ActivateAsync(PaymentEntity payment, DateTimeOffset? capturedAt, CancellationToken ct)
    {
        var now = DateTime.UtcNow;
        var isToken = string.Equals(payment.Kind, PaymentPlanKind.Token, StringComparison.OrdinalIgnoreCase);
        SubscriptionTier? tier = null;
        Func<CancellationToken, Task<bool>> grant;
        if (isToken)
        {
            if (payment.TokenAmount <= 0)
            {
                _logger.LogError("Payment {PaymentId}: token plan with non-positive amount, nothing credited.", payment.Id);
                return;
            }
            var isCoworkPool = string.Equals(payment.Pool, "Cowork", StringComparison.OrdinalIgnoreCase);
            grant = token => _users.AddTokenTopUpAsync(payment.UserId, isCoworkPool, payment.TokenAmount, token);
        }
        else
        {
            if (!SubscriptionTierNames.TryParse(payment.Tier, out var paidTier))
            {
                _logger.LogError("Payment {PaymentId}: unknown tier '{Tier}', tariff not granted.", payment.Id, payment.Tier);
                return;
            }
            tier = paidTier;
            grant = token => _users.ApplyPaidAccessAsync(payment.UserId, paidTier, payment.Months, now, token);
        }

        if (!await _payments.TryActivateAsync(payment.Id, now, grant, ct, capturedAt?.UtcDateTime))
            return;

        // All notifications are emitted only after the transaction commits.
        string? granted = null;
        if (tier is { } expectedTier)
        {
            // The grant is already committed: a buyer closing the browser must not suppress the
            // existing post-settlement push (the durable queue is independent of push delivery).
            var updated = await _users.GetByIdAsync(payment.UserId, CancellationToken.None);
            granted = SubscriptionTierNames.Canonical((updated?.SubscriptionTier ?? expectedTier).ToString());
            _logger.LogInformation("YooKassa: payment {ProviderId} activated for user {UserId} ({Tier}).",
                payment.ProviderPaymentId, payment.UserId, granted);
        }
        else
        {
            _logger.LogInformation("YooKassa: payment {ProviderId} credited {Amount} tokens to {Pool} for user {UserId}.",
                payment.ProviderPaymentId, payment.TokenAmount, payment.Pool ?? "Coder", payment.UserId);
        }

        if (_adminNotifier is not null)
            await _adminNotifier.PaymentAsync(payment.UserId, payment, granted, CancellationToken.None);
    }

    private string BuildReturnUrl(Guid paymentId, string? returnUrlBase)
    {
        var baseUrl = !string.IsNullOrWhiteSpace(returnUrlBase)
            ? returnUrlBase
            : string.IsNullOrWhiteSpace(_settings.ReturnUrlBase)
                ? "https://conexyai.ru/"
                : _settings.ReturnUrlBase;
        // SPA читает эти параметры при загрузке и открывает окно статуса платежа.
        var separator = baseUrl.Contains('?') ? '&' : '?';
        return $"{baseUrl}{separator}payment=return&pid={paymentId}";
    }
}
