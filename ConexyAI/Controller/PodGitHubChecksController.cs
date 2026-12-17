using ConexyAI.Entity;
using ConexyAI.Extensions;
using ConexyAI.Service;
using Microsoft.AspNetCore.Mvc;
using Microsoft.EntityFrameworkCore;

namespace ConexyAI.Controller;

public partial class PodsController
{
    public record GitHubCheckRequest(string Repo, string Workflow, int DelayMinutes);

    [HttpGet("{id:guid}/github-checks")]
    public async Task<IActionResult> GitHubChecks(Guid id,
        [FromServices] IUserIntegrationsService credentials, CancellationToken ct)
    {
        if (await Gate(ct) is { } denied) return denied;
        var binding = await Mine.Where(p => p.Id == id && p.Repo != "")
            .Select(p => new { p.Owner, p.Workflow }).SingleOrDefaultAsync(ct);
        if (binding == null) return NotFound();
        var connected = binding.Workflow.Length > 0 && await credentials.HasGitHubTokenAsync(binding.Owner, ct);
        var checks = await db.PodGitHubChecks.AsNoTracking().Where(c => c.PodId == id)
            .OrderByDescending(c => c.Created).ThenBy(c => c.Id).Take(20)
            .Select(c => new { c.Id, c.Repo, c.Workflow, c.Due, c.CheckedAt, c.Status, c.RunUrl, c.Conclusion, c.FailureDetail, c.Delivery })
            .ToListAsync(ct);
        return Ok(new { connected, checks });
    }

    [HttpPut("{id:guid}/github-checks/{requestId:guid}")]
    public async Task<IActionResult> ScheduleGitHubCheck(Guid id, Guid requestId, GitHubCheckRequest input,
        [FromServices] IUserIntegrationsService credentials, CancellationToken ct)
    {
        if (await Gate(ct) is { } denied) return denied;
        if (requestId == Guid.Empty || input.DelayMinutes is < 1 or > 10080 ||
            !PodGitHub.IsWorkflowBinding(input.Repo, input.Workflow))
            return BadRequest();

        var owner = User.GetUserId();
        await using var tx = await db.Database.BeginTransactionAsync(ct);
        // Serialize two devices submitting checks for the same Pod before enforcing a single
        // outstanding check. No remote request is made while the owner chooses a delay.
        var pod = await db.Pods.FromSqlInterpolated(
            $"""SELECT * FROM "Pods" WHERE "Id"={id} AND "Owner"={owner} FOR UPDATE""").AsNoTracking()
            .SingleOrDefaultAsync(ct);
        if (pod == null || pod.Repo == "") return NotFound();
        if (!string.Equals(pod.Repo, input.Repo, StringComparison.Ordinal) ||
            !string.Equals(pod.Workflow, input.Workflow, StringComparison.Ordinal))
            return BadRequest();
        var checks = db.PodGitHubChecks.Where(c => c.PodId == id);
        if (await checks.AnyAsync(c => c.Id == requestId, ct)) return Accepted();
        if (await checks.AnyAsync(c => c.Status == "queued", ct)) return Conflict(new { code = "pods_github_check_active" });
        if (!await credentials.HasGitHubTokenAsync(owner, ct))
            return UnprocessableEntity(new { code = "pods_github_connection" });

        var now = DateTime.UtcNow;
        db.PodGitHubChecks.Add(new PodGitHubCheck
        {
            PodId = id,
            Id = requestId,
            Repo = pod.Repo,
            Workflow = pod.Workflow,
            Created = now,
            Due = now.AddMinutes(input.DelayMinutes),
        });
        await db.SaveChangesAsync(ct);
        await tx.CommitAsync(ct);
        return Accepted();
    }

    [HttpDelete("{id:guid}/github-checks/{requestId:guid}")]
    public async Task<IActionResult> CancelGitHubCheck(Guid id, Guid requestId, CancellationToken ct)
    {
        if (await Gate(ct) is { } denied) return denied;
        var check = db.PodGitHubChecks.Where(c => c.PodId == id && c.Id == requestId && Mine.Any(p => p.Id == id));
        if (await check.Where(c => c.Status == "queued").ExecuteUpdateAsync(s => s
            .SetProperty(c => c.Status, "cancelled").SetProperty(c => c.CheckedAt, DateTime.UtcNow), ct) == 1)
            return NoContent();
        return await check.AnyAsync(ct) ? Conflict() : NotFound();
    }
}
