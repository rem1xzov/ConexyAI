using ConexyAI.DbContext;
using ConexyAI.Service.Push;
using Microsoft.EntityFrameworkCore;

namespace ConexyAI.Service;

/// <summary>A bounded, durable GitHub Actions assessment. Does not use a model or the agent runner.</summary>
public sealed class PodGitHubCheckJobs(DbConexy db, PodGitHub github, IPushService push,
    IUserIntegrationsService credentials)
{
    public async Task<bool> Process(CancellationToken ct)
    {
        // The row lock serializes worker replicas, cancellation and Pod deletion. An interrupted
        // process rolls the claim back; repeating the authenticated read has no external side effects.
        await using var tx = await db.Database.BeginTransactionAsync(ct);
        var check = (await db.PodGitHubChecks.FromSqlRaw("""
            SELECT c.* FROM "PodGitHubChecks" c JOIN "Pods" p ON p."Id"=c."PodId"
            WHERE c."Status"='queued' AND c."Due" <= now() AND NOT p."BackgroundPaused"
            ORDER BY c."Due", c."Created" LIMIT 1 FOR UPDATE OF p, c SKIP LOCKED
            """).ToListAsync(ct)).SingleOrDefault();
        if (check == null) return false;

        var pod = await db.Pods.AsNoTracking().SingleAsync(p => p.Id == check.PodId, ct);
        var binding = PodGitHub.CheckBinding(pod);
        PodGitHub.CheckResult result;
        if (!string.Equals(check.Repo, binding.Repo, StringComparison.Ordinal) ||
            !string.Equals(check.Workflow, binding.Workflow, StringComparison.Ordinal))
        {
            result = new("unavailable");
        }
        else if (!await PodsEntitlement.IsAllowedAsync(db, pod.Owner, ct))
        {
            result = new("plan");
        }
        else
        {
            using var limit = CancellationTokenSource.CreateLinkedTokenSource(ct);
            limit.CancelAfter(TimeSpan.FromSeconds(15));
            try { result = await github.CheckLatest(pod.Owner, check.Repo, check.Workflow, limit.Token); }
            catch (PodAccessException) { result = new("access"); }
            catch (Exception ex) when (!ct.IsCancellationRequested &&
                ex is HttpRequestException or OperationCanceledException or System.Text.Json.JsonException
                    or InvalidOperationException or KeyNotFoundException or FormatException)
            {
                result = new("unavailable");
            }
        }

        check.Status = result.Status;
        check.RunUrl = result.RunUrl;
        check.Conclusion = result.Conclusion;
        check.FailureDetail = result.FailureDetail;
        check.CheckedAt = DateTime.UtcNow;
        check.Delivery = result is { Status: "failed", RunUrl: not null } ? (push.IsConfigured ? "pending" : "off") : null;
        await db.SaveChangesAsync(ct);
        await tx.CommitAsync(ct);
        db.ChangeTracker.Clear();
        return true;
    }

    public async Task Deliver(CancellationToken ct)
    {
        var check = await db.PodGitHubChecks.AsNoTracking()
            .Where(c => c.Status == "failed" && c.Delivery == "pending" && c.RunUrl != null)
            .OrderBy(c => c.CheckedAt)
            .Select(c => new { c.Id, c.PodId, c.Pod.Owner, c.Repo, c.Workflow, BoundRepo = c.Pod.GitHubCheckRepo ?? c.Pod.Repo,
                BoundWorkflow = c.Pod.GitHubCheckWorkflow ?? c.Pod.Workflow, c.Pod.BackgroundPaused, c.ChatPrompt })
            .FirstOrDefaultAsync(ct);
        if (check == null) return;

        var row = db.PodGitHubChecks.Where(c => c.PodId == check.PodId && c.Id == check.Id);
        var pending = row.Where(c => c.Status == "failed" && c.Delivery == "pending");
        if (check.BackgroundPaused || check.Repo != check.BoundRepo || check.Workflow != check.BoundWorkflow ||
            !push.IsConfigured || !await PodsEntitlement.IsAllowedAsync(db, check.Owner, ct) ||
            !await credentials.HasGitHubTokenAsync(check.Owner, ct))
        {
            await pending.ExecuteUpdateAsync(s => s.SetProperty(c => c.Delivery, "off"), ct);
            return;
        }

        // Claim delivery once. A crash or uncertain provider response is not a reason to spam.
        if (await pending.ExecuteUpdateAsync(s => s.SetProperty(c => c.Delivery, "unknown"), ct) != 1) return;
        var sent = await push.SendAsync(check.Owner, new Dictionary<string, string>
        {
            ["type"] = "completed",
            ["title"] = "GitHub Actions",
            ["body"] = "Workflow check failed",
            ["taskId"] = $"pod:{check.PodId}:{check.Id}:{(check.ChatPrompt != null ? "github-chat" : "github-checks")}",
            ["podId"] = check.PodId.ToString(),
        }, ct);
        await row.ExecuteUpdateAsync(s => s.SetProperty(c => c.Delivery, sent > 0 ? "sent" : "failed"), ct);
    }
}
