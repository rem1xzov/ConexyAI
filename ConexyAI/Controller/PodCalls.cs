using ConexyAI.Entity;
using Microsoft.AspNetCore.Mvc;
using Microsoft.EntityFrameworkCore;

namespace ConexyAI.Controller;

public partial class PodsController
{
    // One session marker in the same private timeline as its utterances.
    [HttpPut("{id:guid}/calls/{call:guid}")]
    public async Task<IActionResult> JoinCall(Guid id, Guid call, CancellationToken ct)
    {
        if (call == Guid.Empty) return BadRequest();
        if (!await Mine.AnyAsync(p => p.Id == id, ct)) return NotFound();
        var rows = db.PodWork.Where(m => m.PodId == id);
        var existing = rows.Where(m => m.Request == call);
        var until = DateTime.UtcNow.AddSeconds(90);
        if (await existing.Where(m => m.Kind == "call" && m.State == "live" && m.Lease > DateTime.UtcNow)
            .ExecuteUpdateAsync(s => s.SetProperty(m => m.Lease, until), ct) == 1) return NoContent();
        if (await existing.AnyAsync(ct)) return Conflict();
        if (await rows.CountAsync(m => m.Kind == "call" && m.Created > DateTime.UtcNow.AddMinutes(-1), ct) >= 6)
            return StatusCode(429);
        db.PodWork.Add(new PodWork { PodId = id, Request = call, Kind = "call", State = "live", Lease = until });
        try { await db.SaveChangesAsync(ct); }
        catch (DbUpdateException e) when (e.InnerException is Npgsql.PostgresException { SqlState: "23505" })
        {
            if (!await existing.AnyAsync(m => m.Kind == "call" && m.State == "live", ct)) return Conflict();
        }
        return NoContent();
    }

    [HttpPost("{id:guid}/calls/{call:guid}/end")]
    public async Task<IActionResult> EndCall(Guid id, Guid call, CancellationToken ct)
    {
        var marker = db.PodWork.Where(m => m.PodId == id && m.Request == call && m.Kind == "call" &&
            Mine.Any(p => p.Id == id));
        if (!await marker.AnyAsync(ct)) return NotFound();
        await marker.Where(m => m.State == "live").ExecuteUpdateAsync(s => s
            .SetProperty(m => m.State, "done").SetProperty(m => m.Finished, DateTime.UtcNow), ct);
        return NoContent();
    }

    [HttpDelete("{id:guid}/calls/{call:guid}")]
    public async Task<IActionResult> DeleteCall(Guid id, Guid call, CancellationToken ct)
    {
        if (!await db.PodWork.AnyAsync(m => m.PodId == id && m.Request == call && m.Kind == "call" &&
            m.State == "done" && Mine.Any(p => p.Id == id), ct)) return NotFound();
        // Explicitly assigned tasks have their own lifetime.
        await db.PodWork.Where(m => m.PodId == id && (m.Request == call || (m.CallId == call && m.Kind == "chat")))
            .ExecuteDeleteAsync(ct);
        return NoContent();
    }
}
