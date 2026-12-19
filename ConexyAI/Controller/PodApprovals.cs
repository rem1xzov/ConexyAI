using ConexyAI.Entity;
using ConexyAI.Extensions;
using ConexyAI.Service;
using Microsoft.AspNetCore.Mvc;
using Microsoft.EntityFrameworkCore;

namespace ConexyAI.Controller;

public partial class PodsController
{
    private IQueryable<PendingActionEntity> Pending(Guid owner, Guid[] runs) =>
        db.PendingActions.AsNoTracking().Where(a => a.UserId == owner && runs.Contains(a.TaskId) &&
            a.Status == PendingActionStatus.Pending);

    [HttpGet("{id:guid}/projects/{key:guid}/approvals")]
    public async Task<IActionResult> Approvals(Guid id, Guid key, CancellationToken ct)
    {
        if (await Gate(ct) is { } denied) return denied;
        var project = await Projects(id).AsNoTracking().SingleOrDefaultAsync(x => x.Id == key, ct);
        if (project == null) return NotFound();
        var runs = PodProjectPlan.Read(project).Steps.Where(x => x.Run.HasValue && x.Result == null)
            .Select(x => x.Run!.Value).ToArray();
        return Ok(await Pending(User.GetUserId(), runs).OrderBy(x => x.CreatedAt)
            .Select(x => new { x.Id, x.TaskId, x.Command, x.CreatedAt }).ToListAsync(ct));
    }

    public record DecideCommand(bool? Approved);

    [HttpPost("{id:guid}/projects/{key:guid}/approvals/{decisionId:guid}")]
    public async Task<IActionResult> Decide(Guid id, Guid key, Guid decisionId, DecideCommand decision,
        [FromServices] IPendingActionService actions, CancellationToken ct)
    {
        if (await Gate(ct) is { } denied) return denied;
        if (decision.Approved == null) return BadRequest();
        var project = await Projects(id).AsNoTracking().Include(x => x.Pod).SingleOrDefaultAsync(x => x.Id == key, ct);
        if (project == null) return NotFound();
        var allowed = decision.Approved.Value;
        if (allowed && (project.Pod.BackgroundPaused || project.State is not ("running" or "ready" or "dispatch")))
            return Conflict();
        var steps = PodProjectPlan.Read(project).Steps.Where(x => x.Run.HasValue && x.Result == null).ToArray();
        var pending = await Pending(User.GetUserId(), steps.Select(x => x.Run!.Value).ToArray())
            .SingleOrDefaultAsync(x => x.Id == decisionId, ct);
        if (pending == null) return NotFound();
        var tool = steps.First(x => x.Run == pending.TaskId).Tool;
        if (allowed && PodControlsState.Read(project.Pod).Mode(tool) == "deny") return Forbid();
        // This releases only one immutable command. Never promote it to a task-wide grant.
        return await actions.ConfirmActionAsync(decisionId, User.GetUserId(), allowed, false, ct) ? NoContent() : Conflict();
    }
}
