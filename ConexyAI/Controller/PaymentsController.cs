using System.Text.Json;
using ConexyAI.Configuration;
using ConexyAI.Contract;
using ConexyAI.Extensions;
using ConexyAI.Service;
using ConexyAI.Service.Payments;
using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Mvc;
using Microsoft.Extensions.Options;

namespace ConexyAI.Controller;

// YOOKASSA: добавлено 2026-09-27
/// <summary>
/// Приём платежей: создание платежа, чтение статуса и вебхук от ЮKassa.
/// </summary>
[ApiController]
[Route("api/[controller]")]
[Authorize]
public class PaymentsController : ControllerBase
{
    private readonly IPaymentService _payments;
    private readonly YooKassaSettings _settings;
    private readonly ILogger<PaymentsController> _logger;

    // Тело вебхука читается целиком, поэтому ограничиваем его размер.
    private const int MaxWebhookBodyBytes = 64 * 1024;

    public PaymentsController(
        IPaymentService payments,
        IOptions<YooKassaSettings> settings,
        ILogger<PaymentsController> logger)
    {
        _payments = payments;
        _settings = settings.Value;
        _logger = logger;
    }

    /// <summary>Создаёт платёж и отдаёт ссылку, на которую нужно редиректить пользователя.</summary>
    [HttpPost]
    public async Task<ActionResult<CreatePaymentResponse>> Create(
        [FromBody] CreatePaymentRequest? request,
        CancellationToken ct)
    {
        if (!User.TryGetUserId(out var userId))
            return Unauthorized(new { error = "Valid user id claim not found in token." });

        if (request is null || string.IsNullOrWhiteSpace(request.Plan))
            return BadRequest(new { error = "PLAN_REQUIRED" });

        try
        {
            return Ok(await _payments.CreateAsync(userId, request.Plan, ct, PaymentReturnBaseUrl(), request.PaymentId, request.ReceiptEmail));
        }
        catch (ReceiptEmailInvalidException)
        {
            return BadRequest(new { error = "RECEIPT_EMAIL_INVALID" });
        }
        catch (CheckoutNotFoundException)
        {
            return NotFound(new { error = "NOT_FOUND" });
        }
        catch (ArgumentException ex)
        {
            return BadRequest(new { error = "UNKNOWN_PLAN", message = UserFacingError.Scrub(ex.Message, 160) });
        }
        catch (InvalidOperationException)
        {
            // Платёжный провайдер не настроен (нет shopId/секрета) — ошибка конфигурации сервера.
            return StatusCode(StatusCodes.Status503ServiceUnavailable, new { error = "PAYMENTS_DISABLED", message = "Оплата временно недоступна." });
        }
        catch (CheckoutReviewException ex)
        {
            return Conflict(new { error = "PAYMENT_REVIEW", paymentId = ex.PaymentId });
        }
        catch (YooKassaException)
        {
            return StatusCode(StatusCodes.Status502BadGateway, new { error = "PAYMENT_PROVIDER_ERROR", message = "Платёжный сервис временно недоступен. Попробуйте позже." });
        }
    }

    /// <summary>Reserve only locally. No payment or provider request is made by this endpoint.</summary>
    [HttpPost("reserve")]
    [ResponseCache(NoStore = true, Location = ResponseCacheLocation.None)]
    public async Task<ActionResult<PaymentReservation>> Reserve([FromBody] CreatePaymentRequest? request, CancellationToken ct)
    {
        if (!User.TryGetUserId(out var userId)) return Unauthorized();
        if (string.IsNullOrWhiteSpace(request?.Plan)) return BadRequest(new { error = "PLAN_REQUIRED" });
        try { return Ok(await _payments.ReserveAsync(userId, request.Plan, ct, PaymentReturnBaseUrl(), request.ReceiptEmail)); }
        catch (ReceiptEmailInvalidException) { return BadRequest(new { error = "RECEIPT_EMAIL_INVALID" }); }
        catch (ArgumentException) { return BadRequest(new { error = "UNKNOWN_PLAN" }); }
        catch (InvalidOperationException) { return StatusCode(503, new { error = "PAYMENTS_DISABLED" }); }
    }

    /// <summary>
    /// YOOKASSA_MULTIDOMAIN: адрес возврата после оплаты — тот домен, на котором человек платит.
    /// Раньше он всегда был conexyai.ru, и покупка с conexy.ru заканчивалась на чужом домене, где
    /// сессии нет (cookie __Host- живёт только на одном хосте). Незнакомый хост не принимаем:
    /// return_url уходит в ЮKassa, подставлять туда что угодно из запроса нельзя.
    /// </summary>
    private string? PaymentReturnBaseUrl()
    {
        var host = Request.Host.Host;
        return host is "conexyai.ru" or "www.conexyai.ru" or "conexy.ru" or "www.conexy.ru"
            ? $"https://{host}/"
            : null;
    }

    /// <summary>Статус своего платежа — для страницы возврата после оплаты.</summary>
    [HttpGet("{id:guid}")]
    [ResponseCache(NoStore = true, Location = ResponseCacheLocation.None)]
    public async Task<ActionResult<PaymentStatusResponse>> Status(Guid id, CancellationToken ct)
    {
        if (!User.TryGetUserId(out var userId))
            return Unauthorized(new { error = "Valid user id claim not found in token." });

        var status = await _payments.GetStatusAsync(userId, id, ct);
        return status is null ? NotFound(new { error = "NOT_FOUND" }) : Ok(status);
    }

    /// <summary>
    /// Вебхук ЮKassa. Отвечает 200 на всё, что успешно разобрано (иначе ЮKassa будет повторять
    /// доставку), и 403 — если запрос пришёл не с адресов ЮKassa.
    /// </summary>
    [HttpPost("webhook")]
    [AllowAnonymous]
    public async Task<IActionResult> Webhook(CancellationToken ct)
    {
        var remoteIp = HttpContext.Connection.RemoteIpAddress;
        var ipAllowed = _settings.IsNotificationIpAllowed(remoteIp);

        if (!ipAllowed)
        {
            _logger.LogWarning("YooKassa webhook rejected: source {Ip} is not in the allowed ranges.", remoteIp);
            return StatusCode(StatusCodes.Status403Forbidden, new { error = "IP_NOT_ALLOWED" });
        }

        // Do not read an untrusted request body before the IP filter, nor log payment metadata.
        var raw = await ReadBodyAsync(ct);
        if (string.IsNullOrWhiteSpace(raw))
            return BadRequest(new { error = "EMPTY_BODY" });

        string eventName;
        string providerPaymentId;
        string providerStatus;
        Guid? localOrderHint = null;
        try
        {
            using var doc = JsonDocument.Parse(raw);
            var root = doc.RootElement;

            if (root.ValueKind != JsonValueKind.Object ||
                !root.TryGetProperty("object", out var obj) || obj.ValueKind != JsonValueKind.Object)
                return BadRequest(new { error = "OBJECT_MISSING" });

            eventName = ReadString(root, "event");
            providerPaymentId = ReadString(obj, "id");
            providerStatus = ReadString(obj, "status");
            if (obj.TryGetProperty("metadata", out var meta) && meta.ValueKind == JsonValueKind.Object &&
                Guid.TryParse(ReadString(meta, "paymentId"), out var localId))
                localOrderHint = localId; // locator only; the merchant API must independently verify every field

        }
        catch (JsonException)
        {
            _logger.LogWarning("YooKassa webhook: malformed JSON body.");
            return BadRequest(new { error = "MALFORMED_JSON" });
        }

        if (string.IsNullOrEmpty(providerPaymentId))
            return BadRequest(new { error = "PAYMENT_ID_MISSING" });

        try
        {
            await _payments.HandleNotificationAsync(eventName, providerPaymentId, providerStatus, ct, localOrderHint);
        }
        catch (YooKassaException ex)
        {
            // Не смогли подтвердить платёж через API — пусть ЮKassa повторит доставку позже.
            _logger.LogError(ex, "YooKassa webhook: could not verify payment {ProviderId}.", providerPaymentId);
            return StatusCode(StatusCodes.Status502BadGateway, new { error = "VERIFICATION_FAILED" });
        }

        return Ok(new { received = true });
    }

    private static string ReadString(JsonElement obj, string key) =>
        obj.TryGetProperty(key, out var item) && item.ValueKind == JsonValueKind.String
            ? item.GetString() ?? string.Empty : string.Empty;

    private async Task<string> ReadBodyAsync(CancellationToken ct)
    {
        // RequestSizeLimit здесь не поставить (нет атрибута на action), поэтому читаем с ограничением.
        var buffer = new byte[MaxWebhookBodyBytes];
        var total = 0;
        int read;
        while (total < buffer.Length &&
               (read = await Request.Body.ReadAsync(buffer.AsMemory(total, buffer.Length - total), ct)) > 0)
        {
            total += read;
        }
        return System.Text.Encoding.UTF8.GetString(buffer, 0, total);
    }
}
