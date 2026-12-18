namespace ConexyAI.Entity;

/// <summary>One notification per settled payment and administrator. No device token or receipt contact is stored here.</summary>
public sealed class AdminPaymentPushEntity
{
    public Guid PaymentId { get; set; }
    public Guid AdminId { get; set; }
    public DateTime EnqueuedAt { get; set; }
    // A non-null time means retry/lease expiry is scheduled. Null means terminal.
    public DateTime? DueAt { get; set; }
    public Guid? ClaimId { get; set; }
    public int Attempts { get; set; }
    public string? Outcome { get; set; }
    public DateTime? FinishedAt { get; set; }
}
