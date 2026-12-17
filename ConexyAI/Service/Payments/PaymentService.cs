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
        var pending = await _payments.GetLatestPendingAsync(userId, planId, ct);
        if (pending == null && planId.Equals(nameof(SubscriptionTier.Max), StringComparison.OrdinalIgnoreCase))
            pending = await _payments.GetLatestPendingAsync(userId, SubscriptionTierNames.LegacyMax, ct);
        if (pending is not null && !string.IsNullOrEmpty(pending.ProviderPaymentId))
        {
            var current = await _client.GetPaymentAsync(pending.ProviderPaymentId, ct);
            if (current is { Status: "pending", ConfirmationUrl: { Length: > 0 } existingUrl })
            {
                return new CreatePaymentResponse(pending.Id, current.Status, existingUrl, pending.AmountRub, SubscriptionTierNames.Canonical(pending.PlanId));
            }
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

        return new PaymentStatusResponse(payment.Id, payment.Status, SubscriptionTierNames.Canonical(payment.PlanId), SubscriptionTierNames.Canonical(payment.Tier), payment.AmountRub, payment.Kind);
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

        payment.Status = providerStatus;

        if (providerStatus != "succeeded")
        {
            // canceled и прочие промежуточные статусы: просто фиксируем состояние.
            await _payments.UpdateAsync(payment, ct);
            return;
        }

        // Источник истины — не тело вебхука, а сам платёж в ЮKassa: даже прошедший IP-фильтр запрос
        // может быть подделан, а подтверждение через API закрывает этот риск.
        var verified = await _client.GetPaymentAsync(providerPaymentId, ct);
        if (verified is null || verified.Status != "succeeded")
        {
            _logger.LogWarning(
                "YooKassa webhook: payment {ProviderId} reported succeeded but API says '{Status}'.",
                providerPaymentId, verified?.Status ?? "not found");
            await _payments.UpdateAsync(payment, ct);
            return;
        }

        payment.PaidAt = DateTime.UtcNow;
        await _payments.UpdateAsync(payment, ct);
        await ActivateAsync(payment, ct);
    }

    /// <summary>Выдаёт (продлевает) оплаченный тариф пользователю. Идемпотентно по ActivatedAt.</summary>
    private async Task ActivateAsync(PaymentEntity payment, CancellationToken ct)
    {
        if (payment.ActivatedAt is not null) return;

        // TOKEN_TOPUP: пополнение пула токенов — не тариф: Tier у такого плана пустой, поэтому
        // разбираем вид покупки ДО Enum.TryParse, иначе платёж отвалился бы как «неизвестный тариф».
        if (string.Equals(payment.Kind, PaymentPlanKind.Token, StringComparison.OrdinalIgnoreCase))
        {
            await GrantTokensAsync(payment, ct);
            return;
        }

        if (!SubscriptionTierNames.TryParse(payment.Tier, out var tier))
        {
            _logger.LogError("Payment {PaymentId}: unknown tier '{Tier}', tariff not granted.", payment.Id, payment.Tier);
            return;
        }

        var now = DateTime.UtcNow;
        // SEC_PAYMENT_RACE: атомарно «забираем» платёж до выдачи — второй одновременный вебхук сюда не пройдёт.
        if (!await _payments.TryClaimActivationAsync(payment.Id, now, ct))
        {
            _logger.LogInformation("YooKassa: payment {ProviderId} is already being activated, skipping.", payment.ProviderPaymentId);
            return;
        }
        payment.ActivatedAt = now;

        // SEC_PAYMENT_ATOMIC: тариф и срок применяются ОДНИМ UPDATE к ТЕКУЩЕЙ строке пользователя, а не
        // к прочитанной ранее копии. Раньше два разных платежа одного пользователя читали одну и ту же
        // старую строку и второй UPDATE затирал первый — оплаченный срок терялся.
        // Автопродления нет: каждый платёж — разовый и ПРОДЛЕВАЕТ доступ от текущего срока, если он
        // ещё не истёк, иначе — от сегодняшнего дня. Активный более высокий тариф покупкой не
        // понижается: иначе пользователь потерял бы доступ, случайно докупив младший тариф.
        if (!await ApplyOrReleaseAsync(
                payment, token => _users.ApplyPaidAccessAsync(payment.UserId, tier, payment.Months, now, token), ct))
        {
            _logger.LogError("Payment {PaymentId}: user {UserId} not found, tariff not granted.", payment.Id, payment.UserId);
            return;
        }

        // Читаем уже применённое состояние для лога и уведомления: в строке БД теперь фактический тариф,
        // а не тот, что был в памяти до выдачи.
        var updated = await _users.GetByIdAsync(payment.UserId, ct);
        var granted = updated?.SubscriptionTier ?? tier;
        var expiresAt = updated?.SubscriptionExpiresAt;

        _logger.LogInformation(
            "YooKassa: payment {ProviderId} activated — user {UserId} is on {Tier} until {Expires:u}.",
            payment.ProviderPaymentId, payment.UserId, granted, expiresAt);

        // ADMIN_ALERTS: владелец узнаёт об оплате сразу, даже с закрытым приложением.
        if (_adminNotifier is not null)
            await _adminNotifier.PaymentAsync(payment.UserId, payment, granted.ToString(), CancellationToken.None);
    }

    // TOKEN_TOPUP: добавлено 2026-10-06
    /// <summary>
    /// Начисляет разовую докупку токенов: тариф и срок НЕ трогает (это не подписка, а пополнение),
    /// просто увеличивает пул пользователя. Повторная покупка добавляет ещё столько же.
    /// </summary>
    private async Task GrantTokensAsync(PaymentEntity payment, CancellationToken ct)
    {
        if (payment.TokenAmount <= 0)
        {
            _logger.LogError("Payment {PaymentId}: token plan with non-positive amount, nothing credited.", payment.Id);
            return;
        }

        // SEC_PAYMENT_RACE: см. ActivateAsync — без атомарного захвата токены начислялись бы дважды.
        var now = DateTime.UtcNow;
        if (!await _payments.TryClaimActivationAsync(payment.Id, now, ct))
        {
            _logger.LogInformation("YooKassa: payment {ProviderId} is already being credited, skipping.", payment.ProviderPaymentId);
            return;
        }
        payment.ActivatedAt = now;

        // SEC_PAYMENT_ATOMIC: прибавка к пулу — инкремент в самой БД, поэтому параллельные пополнения
        // складываются, а не затирают друг друга копией строки из памяти.
        var isCoworkPool = string.Equals(payment.Pool, "Cowork", StringComparison.OrdinalIgnoreCase);
        if (!await ApplyOrReleaseAsync(
                payment, token => _users.AddTokenTopUpAsync(payment.UserId, isCoworkPool, payment.TokenAmount, token), ct))
        {
            _logger.LogError("Payment {PaymentId}: user {UserId} not found, tokens not credited.", payment.Id, payment.UserId);
            return;
        }

        _logger.LogInformation(
            "YooKassa: payment {ProviderId} credited {Amount} tokens to {Pool} for user {UserId}.",
            payment.ProviderPaymentId, payment.TokenAmount, payment.Pool ?? "Coder", payment.UserId);

        // ADMIN_ALERTS: пополнение токенов — тоже оплата, владелец получает push.
        if (_adminNotifier is not null)
            await _adminNotifier.PaymentAsync(payment.UserId, payment, null, CancellationToken.None);
    }

    // SEC_PAYMENT_RACE: если атомарная запись пользователя упала, снимаем захват — повторная доставка
    // вебхука должна смочь выдать оплаченное. <c>false</c> значит, что строки пользователя уже нет:
    // захват тоже отпускаем, чтобы платёж не остался «выданным» без выдачи.
    private async Task<bool> ApplyOrReleaseAsync(
        PaymentEntity payment,
        Func<CancellationToken, Task<bool>> apply,
        CancellationToken ct)
    {
        bool applied;
        try
        {
            applied = await apply(ct);
        }
        catch
        {
            payment.ActivatedAt = null;
            await _payments.ReleaseActivationAsync(payment.Id, CancellationToken.None);
            throw;
        }

        if (applied) return true;

        payment.ActivatedAt = null;
        await _payments.ReleaseActivationAsync(payment.Id, CancellationToken.None);
        return false;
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
