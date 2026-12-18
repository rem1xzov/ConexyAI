namespace ConexyAI.Contract;

public record PaymentReceiptDetails(string Status, string? OfficialUrl, DateTime? EmailAcceptedAt, string? Email);

public record PaymentHistoryItem(Guid PaymentId, DateTime PaidAt, int AmountRub, string PlanId, string Tier,
    string Kind, PaymentReceiptDetails? Receipt);

public record ReceiptPage<T>(IReadOnlyList<T> Items, int Total, int Page, int PageSize);

public record AdminPaymentReceiptItem(Guid PaymentId, DateTime PaidAt, int AmountRub, string PlanId, string Tier,
    string Kind, string ServiceName, string? Email, string Status, string? OfficialUrl, DateTime? EmailAcceptedAt);

public record SendPaymentReceiptRequest(string? OfficialUrl = null);
