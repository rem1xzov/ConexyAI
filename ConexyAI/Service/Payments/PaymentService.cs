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
    Task<CreatePaymentResponse> CreateAsync(Guid userId, string planId, CancellationToken ct = default, string? returnUrlBase = null);

    /// <summary>Статус своего платежа (для страницы возврата). <c>null</c> — платежа нет/чужой.</summary>
    Task<PaymentStatusResponse?> GetStatusAsync(Guid userId, Guid paymentId, CancellationToken ct = default);

    /// <summary>
    /// Обрабатывает уведомление ЮKassa. Статус из тела — только подсказка: перед выдачей тарифа
    /// платёж перепроверяется через API (источник истины).
    /// </summary>
    Task HandleNotificationAsync(string eventName, string providerPaymentId, string providerStatus, CancellationToken ct = default);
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

    public async Task<CreatePaymentResponse> CreateAsync(Guid userId, string planId, CancellationToken ct = default, string? returnUrlBase = null)
    {
        planId = SubscriptionTierNames.Canonical(planId);
        var plan = _plans.Find(planId)
            ?? throw new ArgumentException($"Неизвестный тариф '{planId}'.");

        if (!_client.IsConfigured)
            throw new InvalidOperationException("Приём платежей не настроен: задайте YooKassa__ShopId и YooKassa__SecretKey.");

        // Двойной клик по «Купить» не должен плодить платежи: если незавершённый платёж на этот же
        // тариф ещё жив в ЮKassa, возвращаем его же ссылку, а новый не создаём.
        var candidateIds = planId == nameof(SubscriptionTier.Max)
            ? new[] { planId, SubscriptionTierNames.LegacyMax } : new[] { planId };
        foreach (var candidateId in candidateIds)
        {
            var pending = await _payments.GetLatestPendingAsync(userId, candidateId, ct);
            if (string.IsNullOrEmpty(pending?.ProviderPaymentId)) continue;
            var current = await _client.GetPaymentAsync(pending.ProviderPaymentId, ct);
            if (current is { Status: "pending", ConfirmationUrl: { Length: > 0 } existingUrl })
                return new CreatePaymentResponse(pending.Id, current.Status, existingUrl, pending.AmountRub, planId);
        }

        var user = await _users.GetByIdAsync(userId, ct);
        var payment = new PaymentEntity
        {
            UserId = userId,
            PlanId = planId,
            Tier = SubscriptionTierNames.Canonical(plan.Tier),
            Months = plan.Months,
            AmountRub = plan.AmountRub,
            Kind = plan.Kind,
            TokenAmount = plan.TokenAmount,
            Pool = plan.Pool,
            Status = "pending",
            // Ключ идемпотентности — id самого платежа: он уникален на каждый создаваемый платёж.
            IdempotenceKey = Guid.NewGuid().ToString("N"),
        };
        await _payments.AddAsync(payment, ct);

        var request = new YooKassaPaymentRequest(
            AmountRub: plan.AmountRub,
            Description: string.IsNullOrWhiteSpace(plan.Title) ? $"Тариф {plan.Tier}" : plan.Title,
            ReturnUrl: BuildReturnUrl(payment.Id, returnUrlBase),
            Metadata: new Dictionary<string, string>
            {
                ["paymentId"] = payment.Id.ToString(),
                ["userId"] = userId.ToString(),
                ["planId"] = planId,
            },
            CustomerEmail: user?.Email);

        var created = await _client.CreatePaymentAsync(request, payment.IdempotenceKey, ct);

        payment.ProviderPaymentId = created.Id;
        payment.Status = created.Status;
        await _payments.UpdateAsync(payment, ct);

        if (string.IsNullOrEmpty(created.ConfirmationUrl))
            throw new YooKassaException("ЮKassa не вернула ссылку на оплату.");

        _logger.LogInformation(
            "YooKassa: payment {ProviderId} created for user {UserId} ({PlanId}, {Amount} RUB).",
            created.Id, userId, planId, plan.AmountRub);

        return new CreatePaymentResponse(payment.Id, created.Status, created.ConfirmationUrl, payment.AmountRub, planId);
    }

    public async Task<PaymentStatusResponse?> GetStatusAsync(Guid userId, Guid paymentId, CancellationToken ct = default)
    {
        var payment = await _payments.GetByIdAsync(paymentId, ct);
        if (payment is null || payment.UserId != userId) return null;

        // Only a committed grant is a success. Old rows may have a provider status written
        // before granting, or after a webhook whose body was not confirmed by the provider.
        var status = payment.ActivatedAt is not null && payment.PaidAt is not null
            ? "succeeded" : payment.Status == "canceled" ? "canceled" : "pending";
        return new PaymentStatusResponse(payment.Id, status, SubscriptionTierNames.Canonical(payment.PlanId), SubscriptionTierNames.Canonical(payment.Tier), payment.AmountRub, payment.Kind);
    }

    public async Task HandleNotificationAsync(
        string eventName,
        string providerPaymentId,
        string providerStatus,
        CancellationToken ct = default)
    {
        var payment = await _payments.GetByProviderIdAsync(providerPaymentId, ct);
        if (payment is null)
        {
            // Уведомление по платежу, которого у нас нет: логируем и подтверждаем приём, иначе
            // ЮKassa будет повторять доставку.
            _logger.LogWarning(
                "YooKassa webhook: unknown payment {ProviderId} (event {Event}).", providerPaymentId, eventName);
            return;
        }

        if (payment.ActivatedAt is not null)
        {
            // Тариф уже выдан: повторную доставку просто подтверждаем.
            _logger.LogInformation(
                "YooKassa webhook: payment {ProviderId} already activated, ignoring {Event}.",
                providerPaymentId, eventName);
            return;
        }

        // Treat webhook values as a hint only. The provider API is the source of truth
        // for either terminal state; an unknown or not-yet-terminal result changes nothing.
        if (providerStatus is not ("succeeded" or "canceled")) return;

        var verified = await _client.GetPaymentAsync(providerPaymentId, ct);
        if (verified is null || !string.Equals(verified.Id, providerPaymentId, StringComparison.Ordinal))
            return;

        if (verified.Status == "canceled")
        {
            await _payments.SetCanceledAsync(payment.Id, ct);
            return;
        }
        if (verified.Status != "succeeded")
        {
            _logger.LogWarning("YooKassa: payment {ProviderId} is not confirmed.", providerPaymentId);
            return;
        }

        await ActivateAsync(payment, ct);
    }

    private async Task ActivateAsync(PaymentEntity payment, CancellationToken ct)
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

        if (!await _payments.TryActivateAsync(payment.Id, now, grant, ct))
            return;

        // All notifications are emitted only after the transaction commits.
        string? granted = null;
        if (tier is { } expectedTier)
        {
            var updated = await _users.GetByIdAsync(payment.UserId, ct);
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
