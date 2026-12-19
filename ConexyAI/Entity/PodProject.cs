using System.ComponentModel.DataAnnotations;
using Microsoft.EntityFrameworkCore;

namespace ConexyAI.Entity;

[Index(nameof(State), nameof(Due))]
[Index(nameof(PodId), nameof(Created))]
public class PodProject
{
    public Guid Id { get; set; } = Guid.NewGuid();
    public Guid PodId { get; set; }
    public ReleasePod Pod { get; set; } = null!;
    public DateTime Created { get; set; } = DateTime.UtcNow;
    public DateTime Due { get; set; } = DateTime.UtcNow;
    public string State { get; set; } = "queued";
    public string Goal { get; set; } = "";
    public string Journal { get; set; } = "{}";
    [ConcurrencyCheck] public int Version { get; set; }
}
