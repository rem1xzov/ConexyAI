using Microsoft.EntityFrameworkCore;

namespace ConexyAI.Entity;

[PrimaryKey(nameof(PodId), nameof(Id))]
[Index(nameof(Status), nameof(Due))]
[Index(nameof(Delivery))]
public sealed class PodGitHubCheck
{
    public Guid PodId { get; set; }
    public ReleasePod Pod { get; set; } = null!;
    // Client-generated idempotency key scoped to this Pod.
    public Guid Id { get; set; }
    public required string Repo { get; set; }
    public required string Workflow { get; set; }
    public DateTime Created { get; set; }
    public DateTime Due { get; set; }
    public DateTime? CheckedAt { get; set; }
    public string Status { get; set; } = "queued";
    public string? RunUrl { get; set; }
    public string? Conclusion { get; set; }
    public string? FailureDetail { get; set; }
    public string? ChatPrompt { get; set; }
    public string? Delivery { get; set; }
}
