using ConexyAI.DbContext;
using ConexyAI.Entity;
using ConexyAI.Service.Push;
using Microsoft.EntityFrameworkCore;

namespace ConexyAI.Service;

public sealed class PodWorker(IServiceScopeFactory scopes, ILogger<PodWorker> log) : BackgroundService
{
    protected override async Task ExecuteAsync(CancellationToken ct)
    {
        while (!ct.IsCancellationRequested)
        {
            try
            {
                await using var scope = scopes.CreateAsyncScope();
                var jobs = scope.ServiceProvider.GetRequiredService<PodJobs>();
                var checks = scope.ServiceProvider.GetRequiredService<PodGitHubCheckJobs>();
                await jobs.Schedule(ct);
                await jobs.Deliver(ct);
                await checks.Deliver(ct);
                var checkedGitHub = await checks.Process(ct);
                if (await jobs.Process(ct) || checkedGitHub) continue;
            }
            catch (Exception ex) when (!ct.IsCancellationRequested)
            {
                log.LogWarning("Pod worker failed ({Kind})", ex.GetType().Name);
            }
            await Task.Delay(2000, ct);
        }
    }
}

public sealed class PodJobs(DbConexy db, PodGitHub github, IPushService push)
{
    public static DateTime NextCheck(DateTime utc, int minutes) => utc.AddMinutes(minutes);

    public async Task Schedule(CancellationToken ct)
    {
        await using var tx = await db.Database.BeginTransactionAsync(ct);
        var pods = await db.Pods.FromSqlRaw("""
            SELECT * FROM "Pods" p WHERE "Next" <= now() AND NOT p."BackgroundPaused"
            AND NOT EXISTS (SELECT FROM "PodRuns" WHERE "PodId"=p."Id" AND "State"='queued')
            ORDER BY "Next" LIMIT 20 FOR UPDATE SKIP LOCKED
            """).ToListAsync(ct);
        var allowedByOwner = new Dictionary<Guid, bool>();
        foreach (var pod in pods)
        {
            if (!allowedByOwner.TryGetValue(pod.Owner, out var allowed))
                allowedByOwner[pod.Owner] = allowed = await PodsEntitlement.IsAllowedAsync(db, pod.Owner, ct);
            if (allowed)
                db.PodRuns.Add(new PodRun { PodId = pod.Id, Key = "s" + pod.Next!.Value.Ticks });
            // Skip this occurrence on downgrade without piling up old scheduled checks.
            pod.Next = NextCheck(DateTime.UtcNow, pod.Minutes);
        }
        await db.SaveChangesAsync(ct);
        await tx.CommitAsync(ct);
        db.ChangeTracker.Clear();
    }

    // The transaction holds both rows during bounded read-only HTTP. Disconnect releases the claim.
    public async Task<bool> Process(CancellationToken ct)
    {
        await using var tx = await db.Database.BeginTransactionAsync(ct);
        // Due and Lease are assigned by the app. A VM clock can lag behind a freshly queued run.
        var now = DateTime.UtcNow;
        var run = (await db.PodRuns.FromSqlInterpolated($"""
            SELECT r.* FROM "PodRuns" r JOIN "Pods" p ON p."Id"=r."PodId"
            WHERE NOT EXISTS (SELECT FROM "PodWork" w WHERE w."PodId"=p."Id" AND w."State"='running' AND w."Lease">{now})
            AND (NOT p."BackgroundPaused" OR "Key" LIKE 'm%') AND "State"='queued' AND "Due" <= {now} AND ("Next" IS NOT NULL OR "Key" LIKE 'm%')
            ORDER BY "Due" LIMIT 1 FOR UPDATE OF p,r SKIP LOCKED
            """).ToListAsync(ct)).SingleOrDefault();
        if (run == null) return false;
        var pod = await db.Pods.SingleAsync(p => p.Id == run.PodId, ct);
        if (!await PodsEntitlement.IsAllowedAsync(db, pod.Owner, ct))
        {
            run.State = "plan";
            run.Delivery = "off";
            await db.SaveChangesAsync(ct);
            await tx.CommitAsync(ct);
            return true;
        }

        using var limit = CancellationTokenSource.CreateLinkedTokenSource(ct);
        limit.CancelAfter(TimeSpan.FromSeconds(25));
        run.Attempts++;
        try
        {
            var current = await github.Read(pod, limit.Token);
            var prior = pod.Seen?.ToHashSet();
            run.Events = current.Where(x => prior != null && !prior.Contains(x.Key) && x.Value != null)
                .Select(x => x.Value!).ToArray();
            run.State = prior == null ? "baseline" : run.Events.Length == 0 ? "unchanged" : "changed";
            pod.Seen = current.Keys.Concat(pod.Seen ?? []).Distinct().Take(10000).ToArray();
            if (run.Events.Length > 0) run.Delivery = push.IsConfigured ? "pending" : "off";
        }
        catch (PodAccessException) { run.State = "access"; }
        catch (Exception) when (!ct.IsCancellationRequested)
        {
            if (run.Attempts >= 3) run.State = "error";
            else run.Due = DateTime.UtcNow.AddSeconds(15 * run.Attempts);
        }
        await db.SaveChangesAsync(ct);
        await tx.CommitAsync(ct);
        return true;
    }

    public async Task Deliver(CancellationToken ct)
    {
        var item = await db.PodRuns.Where(r => r.Delivery == "pending").OrderBy(r => r.Created)
            .Select(r => new { r.Id, r.Pod.Owner, r.PodId }).FirstOrDefaultAsync(ct);
        if (item == null) return;
        var row = db.PodRuns.Where(r => r.Id == item.Id);
        var pending = row.Where(r => r.Delivery == "pending");
        if (!push.IsConfigured || !await PodsEntitlement.IsAllowedAsync(db, item.Owner, ct))
        {
            await pending.ExecuteUpdateAsync(s => s.SetProperty(r => r.Delivery, "off"), ct);
            return;
        }

        // Claim before FCM. Never replay an ambiguous send after a crash.
        if (await pending.ExecuteUpdateAsync(s => s.SetProperty(r => r.Delivery, "unknown"), ct) != 1) return;
        var sent = await push.SendAsync(item.Owner, new Dictionary<string,string> {
            ["type"] = "completed", ["title"] = "Conexy Pods", ["body"] = "GitHub · Pods",
            ["taskId"] = $"pod:{item.PodId}:{item.Id}", ["podId"] = item.PodId.ToString()
        }, ct);
        await row.ExecuteUpdateAsync(s => s.SetProperty(r => r.Delivery, sent > 0 ? "sent" : "failed"), ct);
    }
}
