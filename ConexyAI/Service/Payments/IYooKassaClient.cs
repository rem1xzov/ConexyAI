namespace ConexyAI.Service.Payments;

// YOOKASSA: добавлено 2026-09-27
/// <summary>Платёж, как его отдаёт API ЮKassa (только нужные нам поля).</summary>
public record YooKassaPayment(string Id, string Status, string? ConfirmationUrl, decimal? Amount = null,
    string? Currency = null, IReadOnlyDictionary<string, string>? Metadata = null, DateTimeOffset? ExpiresAt = null, DateTimeOffset? CapturedAt = null);

/// <summary>Do not issue another payment while the earlier attempt requires reconciliation.</summary>
public sealed class CheckoutReviewException(Guid paymentId) : Exception("Требуется проверка предыдущего платежа.")
{
    public Guid PaymentId { get; } = paymentId;
}

/// <summary>No such checkout for this buyer and requested plan.</summary>
public sealed class CheckoutNotFoundException() : Exception("Платёж не найден.");

/// <summary>Данные для создания платежа.</summary>
public record YooKassaPaymentRequest(
    int AmountRub,
    string Description,
    string ReturnUrl,
    IReadOnlyDictionary<string, string> Metadata,
    string? CustomerEmail);

/// <summary>ЮKassa ответила ошибкой — наверх уходит статус и урезанное тело ответа.</summary>
public class YooKassaException : Exception
{
    public YooKassaException(string message, Exception? inner = null) : base(message, inner) { }
}

/// <summary>
/// Тонкая обёртка над API ЮKassa (v3/payments). Знает про Basic Auth, Idempotence-Key и разбор
/// ответа; ничего не знает про тарифы и пользователей — это дело <see cref="IPaymentService"/>.
/// </summary>
public interface IYooKassaClient
{
    /// <summary>Настроены ли shopId и секретный ключ.</summary>
    bool IsConfigured { get; }

    /// <summary>Создаёт платёж и возвращает его id и ссылку на оплату.</summary>
    Task<YooKassaPayment> CreatePaymentAsync(
        YooKassaPaymentRequest request,
        string idempotenceKey,
        CancellationToken ct = default);

    /// <summary>Read-only recovery of an unbound order. Null means the complete time range was searched;
    /// incomplete/failed searches must throw, never authorize starting another invoice.</summary>
    Task<YooKassaPayment?> FindByLocalOrderAsync(Guid orderId, DateTime fromUtc, DateTime untilUtc, CancellationToken ct);

    /// <summary>Читает текущее состояние платежа по его id в ЮKassa. <c>null</c> — не найден.</summary>
    Task<YooKassaPayment?> GetPaymentAsync(string paymentId, CancellationToken ct = default);
}
