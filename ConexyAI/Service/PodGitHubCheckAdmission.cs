using ConexyAI.DbContext;
using ConexyAI.Entity;
using Microsoft.EntityFrameworkCore;

namespace ConexyAI.Service;

public enum PodGitHubAdmissionResult { Accepted, NotFound, Scope, BindingMismatch, Connection, Conflict }

/// <summary>One narrow admission path for the explicit form and deterministic chat command.</summary>
public sealed class PodGitHubCheckAdmission(DbConexy db, IUserIntegrationsService credentials)
{
    public const int MaxDelayMinutes = 7 * 24 * 60;

    public async Task<PodGitHubAdmissionResult> ScheduleAsync(Guid owner, Guid podId, Guid request,
        int delay, string? expectedRepo, string? expectedWorkflow, string? chatPrompt, CancellationToken ct,
        string? chatRepo = null)
    {
        if (request == Guid.Empty || delay is < 1 or > MaxDelayMinutes)
            return PodGitHubAdmissionResult.BindingMismatch;
        await using var tx = await db.Database.BeginTransactionAsync(ct);
        // Selection changes and admissions serialize on the same Pod row, while worker
        // replicas serialize on the Pod and check. No remote request while scheduling.
        var pod = await db.Pods.FromSqlInterpolated(
            $"""SELECT * FROM "Pods" WHERE "Id"={podId} AND "Owner"={owner} FOR UPDATE""").AsNoTracking()
            .SingleOrDefaultAsync(ct);
        if (pod == null) return PodGitHubAdmissionResult.NotFound;

        var checks = db.PodGitHubChecks.Where(c => c.PodId == podId);
        if (await checks.AnyAsync(c => c.Id == request, ct)) return PodGitHubAdmissionResult.Accepted;
        if (chatPrompt != null && await db.PodWork.AnyAsync(w => w.PodId == podId && w.Request == request, ct))
            return PodGitHubAdmissionResult.Accepted;

        var (repo, workflow) = PodGitHub.CheckBinding(pod);
        if (!PodGitHub.IsWorkflowBinding(repo, workflow)) return PodGitHubAdmissionResult.Scope;
        if (chatRepo != null && !string.Equals(repo, chatRepo, StringComparison.OrdinalIgnoreCase) &&
            (chatRepo.Contains('/') || !string.Equals(repo[(repo.IndexOf('/') + 1)..], chatRepo, StringComparison.OrdinalIgnoreCase)))
            return PodGitHubAdmissionResult.Scope;
        if (expectedRepo != null && !string.Equals(repo, expectedRepo, StringComparison.Ordinal) ||
            expectedWorkflow != null && !string.Equals(workflow, expectedWorkflow, StringComparison.Ordinal))
            return PodGitHubAdmissionResult.BindingMismatch;
        if (await checks.AnyAsync(c => c.Status == "queued", ct)) return PodGitHubAdmissionResult.Conflict;
        if (!await credentials.HasGitHubTokenAsync(owner, ct)) return PodGitHubAdmissionResult.Connection;

        var now = DateTime.UtcNow;
        db.PodGitHubChecks.Add(new PodGitHubCheck
        {
            PodId = podId,
            Id = request,
            Repo = repo,
            Workflow = workflow,
            Created = now,
            Due = now.AddMinutes(delay),
            ChatPrompt = chatPrompt,
        });
        await db.SaveChangesAsync(ct);
        await tx.CommitAsync(ct);
        return PodGitHubAdmissionResult.Accepted;
    }
}
