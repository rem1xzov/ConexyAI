using System.Net;
using System.Globalization;
using System.Net.Http.Headers;
using System.Text;
using System.Text.Json;
using System.Text.Json.Serialization;
using ConexyAI.Configuration;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Options;

namespace ConexyAI.Service.Payments;

// YOOKASSA: добавлено 2026-09-27
/// <summary>
/// Клиент API ЮKassa (v3). Авторизация — Basic с shopId и секретным ключом (ключ НЕ логируется),
/// на создание платежа обязателен заголовок <c>Idempotence-Key</c>: повтор запроса с тем же ключом
/// не создаёт второй платёж, а возвращает первый — это и защищает от двойного списания при ретрае.
/// </summary>
public class YooKassaClient : IYooKassaClient
{
    private readonly HttpClient _httpClient;
    private readonly YooKassaSettings _settings;
    private readonly ILogger<YooKassaClient> _logger;

    private static readonly JsonSerializerOptions JsonOptions = new()
    {
        DefaultIgnoreCondition = JsonIgnoreCondition.WhenWritingNull,
    };

    public YooKassaClient(
        HttpClient httpClient,
        IOptions<YooKassaSettings> settings,
        ILogger<YooKassaClient> logger)
    {
        _httpClient = httpClient;
        _settings = settings.Value;
        _logger = logger;
    }

    public bool IsConfigured => _settings.IsConfigured;

    public async Task<YooKassaPayment> CreatePaymentAsync(
        YooKassaPaymentRequest request,
        string idempotenceKey,
        CancellationToken ct = default)
    {
        EnsureConfigured();

        // ЮKassa принимает сумму строкой с двумя знаками после точки: "990.00".
        var value = request.AmountRub.ToString("0.00", System.Globalization.CultureInfo.InvariantCulture);

        var body = new Dictionary<string, object?>
        {
            ["amount"] = new { value, currency = "RUB" },
            ["capture"] = true,
            ["description"] = Truncate(request.Description, 128),
            ["confirmation"] = new { type = "redirect", return_url = request.ReturnUrl },
            ["metadata"] = request.Metadata,
        };

        // Чек для 54-ФЗ: ЮKassa требует его для большинства магазинов. Если email у пользователя нет,
        // чек не отправляем — платёж без чека магазин может отклонить, и это будет видно в логах.
        if (!string.IsNullOrWhiteSpace(request.CustomerEmail))
        {
            body["receipt"] = new
            {
                customer = new { email = request.CustomerEmail },
                items = new object[]
                {
                    new
                    {
                        description = Truncate(request.Description, 128),
                        quantity = "1.00",
                        amount = new { value, currency = "RUB" },
                        // vat_code 1 — «без НДС» (исполнитель на НПД/УСН без НДС).
                        vat_code = 1,
                        payment_subject = "service",
                        payment_mode = "full_payment",
                    },
                },
            };
        }

        using var message = new HttpRequestMessage(HttpMethod.Post, $"{BaseUrl()}/payments")
        {
            Content = new StringContent(JsonSerializer.Serialize(body, JsonOptions), Encoding.UTF8, "application/json"),
        };
        message.Headers.Authorization = BasicAuthHeader();
        message.Headers.TryAddWithoutValidation("Idempotence-Key", idempotenceKey);

        _logger.LogInformation("YooKassa: creating payment for {Amount} RUB (idempotence {Key})", value, idempotenceKey);

        using var response = await _httpClient.SendAsync(message, ct);
        var payload = await response.Content.ReadAsStringAsync(ct);

        if (!response.IsSuccessStatusCode)
        {
            // Provider error bodies can include customer/receipt details; never log or echo them.
            _logger.LogError("YooKassa create payment failed [{Status}].", (int)response.StatusCode);
            throw new YooKassaException($"Не удалось подтвердить создание платежа в ЮKassa ({(int)response.StatusCode}).");
        }

        return ParsePayment(payload);
    }

    public async Task<YooKassaPayment?> GetPaymentAsync(string paymentId, CancellationToken ct = default)
    {
        EnsureConfigured();

        // The webhook supplies this path segment before authentication by the merchant API.
        if (paymentId.Length is 0 or > 64 || !paymentId.All(c => char.IsAsciiLetterOrDigit(c) || c is '-' or '_'))
            return null;
        using var message = new HttpRequestMessage(HttpMethod.Get, $"{BaseUrl()}/payments/{Uri.EscapeDataString(paymentId)}");
        message.Headers.Authorization = BasicAuthHeader();

        using var response = await _httpClient.SendAsync(message, ct);
        if (response.StatusCode == HttpStatusCode.NotFound) return null;

        var payload = await response.Content.ReadAsStringAsync(ct);
        if (!response.IsSuccessStatusCode)
        {
            _logger.LogError("YooKassa get payment failed [{Status}].", (int)response.StatusCode);
            throw new YooKassaException($"Не удалось прочитать платёж в ЮKassa ({(int)response.StatusCode}).");
        }

        return ParsePayment(payload);
    }

    public async Task<YooKassaPayment?> FindByLocalOrderAsync(Guid orderId, DateTime fromUtc, DateTime untilUtc, CancellationToken ct)
    {
        EnsureConfigured();
        static string Stamp(DateTime instant) => Uri.EscapeDataString(instant.ToUniversalTime().ToString("O", CultureInfo.InvariantCulture));
        var range = $"{BaseUrl()}/payments?limit=100&created_at.gte={Stamp(fromUtc)}&created_at.lte={Stamp(untilUtc)}";
        string? cursor = null;
        // A capped scan is not evidence that an invoice does not exist. Escalate that case without POSTing.
        for (var page = 0; page < 10; page++)
        {
            using var request = new HttpRequestMessage(HttpMethod.Get,
                cursor is null ? range : range + "&cursor=" + Uri.EscapeDataString(cursor));
            request.Headers.Authorization = BasicAuthHeader();
            using var response = await _httpClient.SendAsync(request, ct);
            if (!response.IsSuccessStatusCode)
                throw new YooKassaException($"Не удалось сверить платёж с ЮKassa ({(int)response.StatusCode}).");
            using var doc = JsonDocument.Parse(await response.Content.ReadAsStringAsync(ct));
            if (!doc.RootElement.TryGetProperty("items", out var items) || items.ValueKind != JsonValueKind.Array)
                throw new YooKassaException("ЮKassa не вернула список платежей.");
            foreach (var item in items.EnumerateArray())
            {
                if (item.TryGetProperty("metadata", out var meta) && meta.ValueKind == JsonValueKind.Object &&
                    Guid.TryParse(ReadString(meta, "paymentId"), out var local) && local == orderId)
                    return ParsePayment(item);
            }
            if (!doc.RootElement.TryGetProperty("next_cursor", out var next) || next.ValueKind == JsonValueKind.Null)
                return null;
            if (next.ValueKind != JsonValueKind.String || string.IsNullOrEmpty(cursor = next.GetString()))
                throw new YooKassaException("ЮKassa вернула некорректный указатель страницы.");
        }
        throw new CheckoutReviewException(orderId);
    }

    private void EnsureConfigured()
    {
        if (!_settings.IsConfigured)
            throw new YooKassaException("ЮKassa не настроена: задайте YooKassa__ShopId и YooKassa__SecretKey.");
    }

    private string BaseUrl() => _settings.ApiBaseUrl.TrimEnd('/');

    private AuthenticationHeaderValue BasicAuthHeader()
    {
        var raw = Convert.ToBase64String(Encoding.UTF8.GetBytes($"{_settings.ShopId}:{_settings.SecretKey}"));
        return new AuthenticationHeaderValue("Basic", raw);
    }

    private static YooKassaPayment ParsePayment(string payload)
    {
        using var doc = JsonDocument.Parse(payload);
        return ParsePayment(doc.RootElement);
    }

    private static string? ReadString(JsonElement obj, string name) =>
        obj.TryGetProperty(name, out var value) && value.ValueKind == JsonValueKind.String ? value.GetString() : null;

    private static YooKassaPayment ParsePayment(JsonElement root)
    {
        if (root.ValueKind != JsonValueKind.Object)
            throw new YooKassaException("ЮKassa не вернула объект платежа.");
        var id = ReadString(root, "id");
        var status = ReadString(root, "status");

        string? confirmationUrl = null;
        if (root.TryGetProperty("confirmation", out var confirmation) &&
            confirmation.ValueKind == JsonValueKind.Object &&
            confirmation.TryGetProperty("confirmation_url", out var urlEl))
        {
            confirmationUrl = urlEl.ValueKind == JsonValueKind.String ? urlEl.GetString() : null;
        }

        if (string.IsNullOrEmpty(id) || string.IsNullOrEmpty(status))
            throw new YooKassaException("ЮKassa вернула ответ без id/статуса платежа.");

        decimal? amount = null;
        string? currency = null;
        if (root.TryGetProperty("amount", out var money) && money.ValueKind == JsonValueKind.Object)
        {
            if (decimal.TryParse(ReadString(money, "value"), NumberStyles.AllowDecimalPoint,
                                  CultureInfo.InvariantCulture, out var value)) amount = value;
            currency = ReadString(money, "currency");
        }
        var metadata = new Dictionary<string, string>(StringComparer.Ordinal);
        if (root.TryGetProperty("metadata", out var meta) && meta.ValueKind == JsonValueKind.Object)
            foreach (var name in new[] { "paymentId", "userId", "planId" })
                if (ReadString(meta, name) is { } value) metadata[name] = value;

        DateTimeOffset? expiry = null;
        if (root.TryGetProperty("expires_at", out var rawExpiry) && rawExpiry.ValueKind != JsonValueKind.Null)
        {
            if (rawExpiry.ValueKind != JsonValueKind.String || !rawExpiry.TryGetDateTimeOffset(out var stamp))
                throw new YooKassaException("ЮKassa вернула некорректный срок платежа.");
            expiry = stamp;
        }
        DateTimeOffset? capturedAt = null;
        if (root.TryGetProperty("captured_at", out var rawCaptured) && rawCaptured.ValueKind == JsonValueKind.String &&
            rawCaptured.TryGetDateTimeOffset(out var captured))
            capturedAt = captured;
        return new YooKassaPayment(id, status, confirmationUrl, amount, currency, metadata, expiry, capturedAt);
    }

    private static string Truncate(string value, int max) =>
        string.IsNullOrEmpty(value) || value.Length <= max ? value : value[..max];
}
