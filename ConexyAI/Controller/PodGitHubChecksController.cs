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
        var pod = await Mine.AsNoTracking().SingleOrDefaultAsync(p => p.Id == id, ct);
        if (pod == null) return NotFound();
        var binding = PodGitHub.CheckBinding(pod);
        var connected = await credentials.HasGitHubTokenAsync(pod.Owner, ct);
        var checks = await db.PodGitHubChecks.AsNoTracking().Where(c => c.PodId == id)
            .OrderByDescending(c => c.Created).ThenBy(c => c.Id).Take(20)
            .Select(c => new { c.Id, c.Repo, c.Workflow, c.Due, c.CheckedAt, c.Status, c.RunUrl, c.Conclusion, c.Delivery, c.FailureDetail })
            .ToListAsync(ct);
        return Ok(new { connected, binding = binding.Repo.Length == 0 ? null : new { binding.Repo, binding.Workflow }, checks });
    }

    [HttpPut("{id:guid}/github-checks/{requestId:guid}")]
    public async Task<IActionResult> ScheduleGitHubCheck(Guid id, Guid requestId, GitHubCheckRequest input,
        [FromServices] PodGitHubCheckAdmission admission, CancellationToken ct)
    {
        if (await Gate(ct) is { } denied) return denied;
        if (requestId == Guid.Empty || input.DelayMinutes is < 1 or > PodGitHubCheckAdmission.MaxDelayMinutes ||
            !PodGitHub.IsWorkflowBinding(input.Repo, input.Workflow))
            return BadRequest();
        return GitHubAdmissionResponse(await admission.ScheduleAsync(User.GetUserId(), id, requestId,
            input.DelayMinutes, input.Repo, input.Workflow, null, ct));
    }

    private IActionResult GitHubAdmissionResponse(PodGitHubAdmissionResult result) => result switch
    {
        PodGitHubAdmissionResult.Accepted => Accepted(),
        PodGitHubAdmissionResult.NotFound => NotFound(),
        PodGitHubAdmissionResult.Scope => UnprocessableEntity(new { code = "pods_github_scope" }),
        PodGitHubAdmissionResult.Connection => UnprocessableEntity(new { code = "pods_github_connection" }),
        PodGitHubAdmissionResult.Conflict => Conflict(new { code = "pods_github_check_active" }),
        _ => BadRequest(),
    };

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
