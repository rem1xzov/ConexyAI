using ConexyAI.Entity;
using ConexyAI.Service;
using Microsoft.AspNetCore.Mvc;
using Microsoft.EntityFrameworkCore;

namespace ConexyAI.Controller;

public partial class PodsController
{
    public record NewProject(string Goal, bool Research);
    public record ProjectCommand(int Version, string Action, string? Note, string[]? Tasks);
    private IQueryable<PodProject> Projects(Guid id) =>
        db.PodProjects.Where(x => x.PodId == id && Mine.Any(p => p.Id == x.PodId));

    [HttpGet("{id:guid}/projects")]
    public async Task<IActionResult> ListProjects(Guid id, CancellationToken ct)
    {
        if (await Gate(ct) is { } denied) return denied;
        return Ok(await Projects(id).OrderByDescending(x => x.Created)
            .Select(x => new { x.Id, x.Version, x.State, x.Created, x.Goal }).ToListAsync(ct));
    }

    [HttpGet("{id:guid}/projects/{key:guid}")]
    public async Task<IActionResult> Project(Guid id, Guid key, CancellationToken ct)
    {
        if (await Gate(ct) is { } denied) return denied;
        var p = await Projects(id).AsNoTracking().SingleOrDefaultAsync(x => x.Id == key, ct);
        if (p == null) return NotFound();
        return Ok(new { p.Version, p.Goal, p.State, plan = PodProjectPlan.Read(p) });
    }

    [HttpPost("{id:guid}/projects")]
    public async Task<IActionResult> StartProject(Guid id, NewProject input, CancellationToken ct)
    {
        if (await Gate(ct) is { } denied) return denied;
        if (string.IsNullOrWhiteSpace(input.Goal) || input.Goal.Length > 4000) return BadRequest();
        await using var tx = await db.Database.BeginTransactionAsync(ct);
        if (!await Mine.AnyAsync(x => x.Id == id, ct)) return NotFound();
        await db.Database.ExecuteSqlInterpolatedAsync($"SELECT 1 FROM \"Pods\" WHERE \"Id\"={id} FOR UPDATE", ct);
        if (await Projects(id).CountAsync(x => x.State != "done" && x.State != "stopped", ct) >= 8 ||
            await Projects(id).CountAsync(x => x.Created > DateTime.UtcNow.AddDays(-1), ct) >= 20)
            return StatusCode(429);
        var p = new PodProject { PodId = id, Goal = input.Goal.Trim() };
        new PodProjectPlan { Research = input.Research }.Save(p, "queued", "Цель сохранена");
        db.PodProjects.Add(p);
        await db.SaveChangesAsync(ct);
        await tx.CommitAsync(ct);
        return Ok(new { p.Id });
    }

    [HttpPost("{id:guid}/projects/{key:guid}")]
    public async Task<IActionResult> ChangeProject(Guid id, Guid key, ProjectCommand command,
        [FromServices] IConexyCancellationRegistry registry, CancellationToken ct)
    {
        if (await Gate(ct) is { } denied) return denied;
        var p = await Projects(id).SingleOrDefaultAsync(x => x.Id == key, ct);
        if (p == null) return NotFound();
        if (command.Version != p.Version) return Conflict();
        var plan = PodProjectPlan.Read(p);
        switch (command.Action)
        {
            case "approve" when p.State == "review":
                var open = plan.Steps.Where(x => x.Result == null && !x.Run.HasValue).ToArray();
                if (command.Tasks == null || command.Tasks.Length != open.Length) return BadRequest();
                for (int i = 0; i < open.Length; i++) open[i].Task = command.Tasks[i];
                if (!plan.Valid()) return BadRequest();
                var controls = PodControlsState.Read(await Mine.AsNoTracking().SingleAsync(pod => pod.Id == id, ct));
                if (open.Any(step => controls.Mode(step.Tool) == "deny")) return Forbid();
                plan.Automatic = false;
                if (open.Length > 0) plan.Draft = null;
                plan.Attempts = 0;
                plan.Save(p, "ready", "Владелец одобрил план и указанные запросы");
                break;
            case "pause" when p.State is "ready" or "running" or "queued":
                plan.Save(p, "paused", "Новые шаги приостановлены");
                break;
            case "resume" when p.State is "paused" or "error":
                plan.Attempts = 0;
                plan.Save(p, plan.Steps.All(s => s.Result != null) && plan.NeedsPlan ? "queued" : "review", "Возобновление");
                break;
            case "revise" when p.State is "paused" or "error" or "review" or "done":
                if (plan.Steps.Any(x => x.Run.HasValue && x.Result == null)) return Conflict();
                if (string.IsNullOrWhiteSpace(command.Note) || p.Goal.Length + command.Note.Length >= 4000) return BadRequest();
                p.Goal += "\n" + command.Note;
                plan.Steps.RemoveAll(x => x.Result == null);
                if (plan.Steps.Count >= 8) return BadRequest();
                plan.Draft = null;
                plan.Report = null;
                plan.Attempts = 0;
                plan.Save(p, "queued", "Уточнение: " + command.Note);
                break;
            case "stop" when p.State is not ("done" or "stopped"):
                plan.Save(p, "stopped", "Разрешение отозвано владельцем");
                break;
            case "delete" when p.State is "done" or "stopped":
                db.PodProjects.Remove(p);
                break;
            default: return Conflict();
        }
        try { await db.SaveChangesAsync(ct); }
        catch (DbUpdateConcurrencyException) { return Conflict(); }
        if (command.Action == "stop")
            foreach (var s in plan.Steps.Where(x => x.Run.HasValue && x.Result == null))
                registry.Stop(s.Run!.Value, true);
        return NoContent();
    }
}
