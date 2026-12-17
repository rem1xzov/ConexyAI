using ConexyAI.Extensions;
using ConexyAI.Service;
using Microsoft.AspNetCore.Mvc;
using Microsoft.EntityFrameworkCore;

namespace ConexyAI.Controller;

public partial class PodsController
{
    public record GitHubBindingRequest(string Repo, string Workflow);

    [HttpPut("{id:guid}/github-checks/binding")]
    public async Task<IActionResult> BindGitHubChecks(Guid id, GitHubBindingRequest input,
        [FromServices] PodGitHub github, CancellationToken ct)
    {
        if (await Gate(ct) is { } denied) return denied;
        var repo = input.Repo?.Trim();
        var workflow = input.Workflow?.Trim();
        if (!PodGitHub.IsWorkflowBinding(repo, workflow)) return BadRequest();
        if (!await Mine.AnyAsync(p => p.Id == id, ct)) return NotFound();

        using var limit = CancellationTokenSource.CreateLinkedTokenSource(ct);
        limit.CancelAfter(TimeSpan.FromSeconds(8));
        try { await github.VerifyCheckBinding(User.GetUserId(), repo!, workflow!, limit.Token); }
        catch (PodAccessException) { return UnprocessableEntity(new { code = "pods_github_connection" }); }
        catch (Exception ex) when (!ct.IsCancellationRequested && ex is HttpRequestException or OperationCanceledException)
        {
            return StatusCode(503, new { code = "pods_github_unavailable" });
        }
        return await ChangeGitHubBinding(id, repo!, workflow!, ct);
    }

    [HttpDelete("{id:guid}/github-checks/binding")]
    public async Task<IActionResult> RevokeGitHubChecks(Guid id, CancellationToken ct)
    {
        if (await Gate(ct) is { } denied) return denied;
        return await ChangeGitHubBinding(id, "", "", ct);
    }

    private async Task<IActionResult> ChangeGitHubBinding(Guid id, string repo, string workflow, CancellationToken ct)
    {
        await using var tx = await db.Database.BeginTransactionAsync(ct);
        // Schedule and the worker lock the Pod first as well; no stale request can start
        // using the old grant after this update commits.
        if (await Mine.Where(p => p.Id == id).ExecuteUpdateAsync(s => s
            .SetProperty(p => p.GitHubCheckRepo, repo).SetProperty(p => p.GitHubCheckWorkflow, workflow), ct) != 1)
            return NotFound();

        var obsolete = db.PodGitHubChecks.Where(c => c.PodId == id && (c.Repo != repo || c.Workflow != workflow));
        await obsolete.Where(c => c.Status == "queued").ExecuteUpdateAsync(s => s
            .SetProperty(c => c.Status, "cancelled").SetProperty(c => c.CheckedAt, DateTime.UtcNow), ct);
        await obsolete.Where(c => c.Delivery == "pending").ExecuteUpdateAsync(s => s
            .SetProperty(c => c.Delivery, "off"), ct);
        await tx.CommitAsync(ct);
        return NoContent();
    }

    [HttpGet("{id:guid}/github-checks/{requestId:guid}/log")]
    public async Task<IActionResult> GitHubFailureLog(Guid id, Guid requestId,
        [FromServices] PodGitHub github, CancellationToken ct)
    {
        Response.Headers.CacheControl = "no-store";
        if (await Gate(ct) is { } denied) return denied;
        var pod = await Mine.AsNoTracking().SingleOrDefaultAsync(p => p.Id == id, ct);
        if (pod == null) return NotFound();
        var binding = PodGitHub.CheckBinding(pod);
        var check = await db.PodGitHubChecks.AsNoTracking().SingleOrDefaultAsync(c =>
            c.PodId == id && c.Id == requestId && c.Status == "failed" &&
            c.Repo == binding.Repo && c.Workflow == binding.Workflow, ct);
        if (check?.RunUrl is not { } link) return NotFound();
        using var limit = CancellationTokenSource.CreateLinkedTokenSource(ct);
        limit.CancelAfter(TimeSpan.FromSeconds(8));
        try
        {
            var excerpt = await github.ReadFailureLog(pod.Owner, binding.Repo, link, limit.Token);
            if (excerpt == null) return NotFound();
            // The grant may have changed during the outbound request. No returned bytes for the old grant.
            var current = await Mine.AsNoTracking().SingleOrDefaultAsync(p => p.Id == id, ct);
            if (current == null || PodGitHub.CheckBinding(current) != binding) return NotFound();
            return Ok(excerpt);
        }
        catch (PodAccessException) { return NotFound(); }
        catch (Exception ex) when (!ct.IsCancellationRequested && ex is HttpRequestException or OperationCanceledException
            or System.Text.Json.JsonException or InvalidOperationException or IOException)
        {
            return StatusCode(503, new { code = "pods_github_unavailable" });
        }
    }
}
