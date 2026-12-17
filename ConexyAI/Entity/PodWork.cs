using Microsoft.EntityFrameworkCore;

namespace ConexyAI.Entity;

[Index(nameof(PodId), nameof(Request), IsUnique = true)]
[Index(nameof(State), nameof(Due))]
[Index(nameof(Delivery))]
public sealed class PodWork
{
    public Guid Id { get; set; } = Guid.NewGuid();
    public Guid PodId { get; set; }
    public ReleasePod Pod { get; set; } = null!;
    public Guid? CallId { get; set; }
    public Guid Request { get; set; }
    public string Kind { get; set; } = "chat";
    public string Prompt { get; set; } = "";
    public string? Answer { get; set; }
    public DateTime Created { get; set; } = DateTime.UtcNow;
    public DateTime Due { get; set; } = DateTime.UtcNow;
    public DateTime? Finished { get; set; }
    public Guid? Thread { get; set; }
    public Guid? ScheduleId { get; set; }
    public Guid? GrantId { get; set; }
    public string State { get; set; } = "queued";
    public Guid? Claim { get; set; }
    public DateTime? Lease { get; set; }
    public int Attempts { get; set; }
    public string? Delivery { get; set; }
    public string? FileName { get; set; }
    public string? Mime { get; set; }
    public string? Transcript { get; set; }
    public PodBlob? File { get; set; }
}

public sealed class PodBlob
{
    [System.ComponentModel.DataAnnotations.Key]
    public Guid PodWorkId { get; set; }
    public PodWork PodWork { get; set; } = null!;
    public required byte[] Data { get; set; }
}

[Index(nameof(Next))]
public sealed class PodSchedule
{
    public Guid Id { get; set; } = Guid.NewGuid();
    public Guid PodId { get; set; }
    public ReleasePod Pod { get; set; } = null!;
    public string Prompt { get; set; } = "";
    public string Zone { get; set; } = "UTC";
    public DateTime Next { get; set; }
    public int Minutes { get; set; }
    public bool Paused { get; set; }
    public Guid? GrantId { get; set; }
}

[Index(nameof(PodId), nameof(Source), IsUnique = true)]
public sealed class PodGrant
{
    public Guid Id { get; set; } = Guid.NewGuid();
    public Guid PodId { get; set; }
    public ReleasePod Pod { get; set; } = null!;
    public required string Source { get; set; }
    public required string Resource { get; set; }
    public required string Account { get; set; }
    public required string Secret { get; set; }
}
