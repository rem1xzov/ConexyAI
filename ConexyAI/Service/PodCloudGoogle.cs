using ConexyAI.Contract;
using ConexyAI.Entity;
using Microsoft.EntityFrameworkCore;

namespace ConexyAI.Service;

public sealed partial class PodAssistant
{
    // Capabilities for one turn, derived only from the owner's actual request, never from
    // history, a transcribed attachment, a model tool call or fetched content. A named grant
    // is an explicit choice of that cloud source alone, not authorization for the whole PC.
    private sealed record TurnAccess(PodGoogleIntent Google, IReadOnlyList<DeviceToolSpec> Desktop, bool AllowAgent)
    {
        public bool HasTools => AllowAgent || Desktop.Count != 0;
        public bool AllowsDesktop(string name) =>
            (Google & PodDesktopGoogle.SourceForTool(name)) != 0 && Desktop.Any(t => t.Name == name);
    }

    private async Task<TurnAccess> AccessForTurnAsync(PodWork job, Guid owner, CancellationToken ct)
    {
        if (!IsToolJob(job) || job.GrantId.HasValue)
            return new(PodGoogleIntent.None, [], false);

        // With an attachment “read the document/email” can refer to the supplied file. The
        // owner's explicit source picker still works; attachment content itself grants nothing.
        var intent = job.FileName == null ? PodGoogleIntentDetector.Detect(job.Prompt) : PodGoogleIntent.None;
        if (intent == PodGoogleIntent.None)
            return new(intent, [], agents != null && job.Thread == null && !PodGoogleIntentDetector.MayInvolveGoogle(job.Prompt));

        var available = PodDesktopGoogle.Available(deviceBridge, owner)
            .Where(t => (intent & PodDesktopGoogle.SourceForTool(t.Name)) != 0).ToArray();
        if (available.Length == 0) return new(intent, [], false);
        var pinned = await db.PodGrants.AsNoTracking().Where(g => g.PodId == job.PodId && g.Pod.Owner == owner &&
            g.Account != "" && !g.Account.StartsWith("?")).Select(g => g.Source).ToListAsync(ct);
        var blocked = pinned.Aggregate(PodGoogleIntent.None, (all, source) => all | (source switch
        {
            "gmail" => PodGoogleIntent.Mail, "calendar" => PodGoogleIntent.Calendar, "docs" => PodGoogleIntent.Docs,
            _ => PodGoogleIntent.None
        }));
        return new(intent, available.Where(t => (blocked & PodDesktopGoogle.SourceForTool(t.Name)) == 0).ToArray(), false);
    }
    // Re-check the account pin immediately before calling the PC, not just when advertising
    // tools: the owner can enable a cloud account while the model is thinking.
    private Task<bool> IsPinnedAsync(Guid podId, string name, CancellationToken ct)
    {
        var source = PodGoogleIntentDetector.Sources(PodDesktopGoogle.SourceForTool(name)).Single();
        return db.PodGrants.AnyAsync(g => g.PodId == podId && g.Source == source &&
            g.Account != "" && !g.Account.StartsWith("?"), ct);
    }
}
