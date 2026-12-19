using ConexyAI.Service;
using Microsoft.AspNetCore.Mvc;
using Microsoft.EntityFrameworkCore;

namespace ConexyAI.Controller;

public partial class PodsController
{
    public record ControlChange(int Version, string Action, string? Tool = null, string? Mode = null,
        int Days = 0, bool Enabled = false, bool PreserveExpiry = false, Guid? Key = null, string? Text = null,
        string Category = "other", bool Pinned = false);

    [HttpGet("{id:guid}/controls")]
    public async Task<IActionResult> Controls(Guid id, CancellationToken ct)
    {
        if (await Gate(ct) is { } denied) return denied;
        var pod = await Mine.AsNoTracking().SingleOrDefaultAsync(x => x.Id == id, ct);
        if (pod == null) return NotFound();
        var state = PodControlsState.Read(pod);
        return Ok(new { version = pod.ControlVersion, state.Facts, state.Rules, state.Log,
            state.RetentionDays, state.AccountMemory, pod.MemoryOff });
    }

    [HttpPut("{id:guid}/controls")]
    public async Task<IActionResult> ChangeControls(Guid id, ControlChange input, CancellationToken ct)
    {
        if (await Gate(ct) is { } denied) return denied;
        var pod = await Mine.AsNoTracking().SingleOrDefaultAsync(x => x.Id == id, ct);
        if (pod == null) return NotFound();
        if (pod.ControlVersion != input.Version) return Conflict();
        var state = PodControlsState.Read(pod);
        if (input.Days is not (0 or 1 or 7 or 30 or 90 or 365)) return BadRequest();
        DateTime? until = input.Days == 0 ? null : DateTime.UtcNow.AddDays(input.Days);
        switch (input.Action)
        {
            case "rule":
                if (input.Tool == null || !PodControlsState.Tools.Contains(input.Tool) ||
                    input.Mode is not ("allow" or "deny" or "ask") ||
                    (input.Mode == "allow" && (input.Tool is not ("coder" or "cowork" or "web") || input.Days is not (1 or 7 or 30))))
                    return BadRequest();
                state.Rules.RemoveAll(x => x.Tool == input.Tool);
                if (input.Mode != "ask") state.Rules.Add(new(input.Tool, input.Mode, until));
                state.Record(input.Tool, input.Mode + (until == null ? "" : $" · {input.Days} дн."));
                break;
            case "reset":
                state.Rules.Clear();
                state.AccountMemory = false;
                state.Record("Pod", "Возврат к запросу подтверждения");
                break;
            case "sharing":
                state.AccountMemory = input.Enabled;
                state.RetentionDays = input.Days;
                state.Record("memory", input.Enabled ? "Общая память подключена" : "Только память Pod");
                break;
            case "save":
                if (string.IsNullOrWhiteSpace(input.Text) || input.Text.Length > 320 ||
                    !PodControlsState.Categories.Contains(input.Category)) return BadRequest();
                var old = state.Facts.Find(x => x.Id == input.Key);
                if (input.Key != null && old == null) return NotFound();
                if (old == null && state.Facts.Count >= 200) return StatusCode(429);
                if (old != null) state.Facts.Remove(old);
                state.Facts.Insert(0, new(old?.Id ?? Guid.NewGuid(), input.Text.Trim(), input.Category,
                    old?.Message, DateTime.UtcNow, input.PreserveExpiry ? old?.Expires : until, input.Pinned, old?.Topic));
                break;
            case "forget":
                if (state.Facts.RemoveAll(x => x.Id == input.Key) == 0) return NotFound();
                break;
            default: return BadRequest();
        }
        return await state.Save(db, pod, ct) == 1 ? NoContent() : Conflict();
    }

    [HttpDelete("{id:guid}/memory")]
    public async Task<IActionResult> ClearMemory(Guid id, CancellationToken ct)
    {
        if (await Gate(ct) is { } denied) return denied;
        var pod = await Mine.AsNoTracking().SingleOrDefaultAsync(x => x.Id == id, ct);
        if (pod == null) return NotFound();
        var state = PodControlsState.Read(pod);
        state.Facts.Clear();
        state.AccountMemory = false;
        await using var tx = await db.Database.BeginTransactionAsync(ct);
        if (await state.Save(db, pod, ct) != 1) return Conflict();
        await Mine.Where(p => p.Id == id).ExecuteUpdateAsync(s => s.SetProperty(p => p.Memory, ""), ct);
        await tx.CommitAsync(ct);
        return NoContent();
    }
}
