using Microsoft.EntityFrameworkCore;

namespace ConexyAI.Entity;

[Index(nameof(Owner))]
[Index(nameof(Next))]
public class ReleasePod
{
    public Guid Id { get; set; } = Guid.NewGuid();
    public Guid Owner { get; set; }
    public string Instructions { get; set; } = "";
    public string Memory { get; set; } = "";
    public string Controls { get; set; } = "{}";
    public int ControlVersion { get; set; }
    public bool AutoMemory { get; set; }
    public bool MemoryOff { get; set; }
    public bool BackgroundPaused { get; set; }
    public int Avatar { get; set; }
    public required string Name { get; set; }
    public required string Repo { get; set; }
    public required string Workflow { get; set; }
    // Null inherits the release Pod's original binding; explicit empty revokes it.
    public string? GitHubCheckRepo { get; set; }
    public string? GitHubCheckWorkflow { get; set; }
    public int Minutes { get; set; }
    public DateTime? Next { get; set; }
    public string[]? Seen { get; set; }
    public List<PodRun> Runs { get; set; } = [];
}

[Index(nameof(PodId), nameof(Key), IsUnique = true)]
[Index(nameof(State), nameof(Due))]
public class PodRun
{
    public Guid Id { get; set; } = Guid.NewGuid();
    public Guid PodId { get; set; }
    public ReleasePod Pod { get; set; } = null!;
    public required string Key { get; set; }
    public DateTime Created { get; set; } = DateTime.UtcNow;
    public DateTime Due { get; set; } = DateTime.UtcNow;
    public int Attempts { get; set; }
    public string State { get; set; } = "queued";
    public string[] Events { get; set; } = [];
    // One durable, grouped notification per run.
    public string? Delivery { get; set; }
}
