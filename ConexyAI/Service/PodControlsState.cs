using System.Text.Json;
using System.Text.RegularExpressions;
using ConexyAI.DbContext;
using ConexyAI.Entity;
using Microsoft.EntityFrameworkCore;

namespace ConexyAI.Service;

public record PodFact(Guid Id, string Text, string Category, Guid? Message, DateTime Updated,
    DateTime? Expires = null, bool Pinned = false, string? Topic = null);
public record PodRule(string Tool, string Mode, DateTime? Until);
public record PodDecision(DateTime At, string Tool, string Decision);
public sealed class PodControlsState
{
    public bool AccountMemory { get; set; }
    public int RetentionDays { get; set; }
    public List<PodFact> Facts { get; set; } = [];
    public List<PodRule> Rules { get; set; } = [];
    public List<PodDecision> Log { get; set; } = [];
    public static readonly string[] Tools = ["coder", "cowork", "web", "gmail", "calendar", "docs"];
    public static readonly string[] Categories = ["preference", "profile", "project", "decision", "other"];
    [System.Text.Json.Serialization.JsonIgnore]
    public bool Expired { get; private set; }

    public static PodControlsState Read(ReleasePod pod)
    {
        var state = string.IsNullOrWhiteSpace(pod.Controls) ? new() :
            JsonSerializer.Deserialize<PodControlsState>(pod.Controls, PodProjectPlan.Json)!;
        state.Expired = state.Facts.RemoveAll(x => x.Expires <= DateTime.UtcNow) > 0;
        state.Expired |= state.Rules.RemoveAll(x => x.Until <= DateTime.UtcNow) > 0;
        return state;
    }

    public static async Task PurgeExpired(DbConexy db, CancellationToken ct)
    {
        Guid? last = null;
        while (true)
        {
            var query = db.Pods.AsNoTracking().Where(p => p.ControlVersion > 0);
            if (last is Guid cursor) query = query.Where(p => p.Id.CompareTo(cursor) > 0);
            var batch = await query.OrderBy(p => p.Id).Take(100).ToListAsync(ct);
            foreach (var pod in batch)
            {
                var state = Read(pod);
                if (state.Expired) await state.Save(db, pod, ct);
            }
            if (batch.Count < 100) return;
            last = batch[^1].Id;
        }
    }

    public string Mode(string tool) => Rules.FirstOrDefault(x => x.Tool == tool)?.Mode ?? "ask";
    public void Record(string tool, string decision)
    {
        Log.Insert(0, new(DateTime.UtcNow, tool, decision));
        if (Log.Count > 100) Log.RemoveRange(100, Log.Count - 100);
    }

    public static async Task<string> ModeAsync(DbConexy db, Guid id, string tool, CancellationToken ct)
    {
        var pod = await db.Pods.AsNoTracking().SingleOrDefaultAsync(x => x.Id == id, ct);
        return pod == null ? "deny" : Read(pod).Mode(tool);
    }

    public Task<int> Save(DbConexy db, ReleasePod pod, CancellationToken ct)
    {
        var json = JsonSerializer.Serialize(this, PodProjectPlan.Json);
        return db.Pods.Where(x => x.Id == pod.Id && x.Owner == pod.Owner && x.ControlVersion == pod.ControlVersion)
            .ExecuteUpdateAsync(s => s.SetProperty(x => x.Controls, json)
                .SetProperty(x => x.ControlVersion, x => x.ControlVersion + 1), ct);
    }

    public static async Task<string> Recall(DbConexy db, ReleasePod pod, string query, CancellationToken ct)
    {
        if (pod.MemoryOff) return "";
        var state = Read(pod);
        var facts = new List<PodFact>(state.Facts);
        if (state.AccountMemory && !await db.UserPreferences.AnyAsync(x => x.UserId == pod.Owner && !x.MemoryEnabled, ct))
        {
            var shared = await db.UserMemoryFacts.AsNoTracking().Where(x => x.UserId == pod.Owner && !x.IsSuppressed)
                .OrderByDescending(x => x.UpdatedAt).Take(100).ToListAsync(ct);
            facts.AddRange(shared.Select(x => new PodFact(x.Id, TextSanitizer.Truncate(x.FactText, 320), "account", null, x.UpdatedAt)));
        }
        if (facts.Count == 0) return "";
        var terms = Regex.Matches(query.ToLowerInvariant(), @"[\p{L}\d]{4,}").Select(m => m.Value)
            .Distinct().Take(64).ToArray();
        var top = facts.OrderByDescending(x => x.Pinned)
            .ThenByDescending(x => terms.Count(t => x.Text.Contains(t, StringComparison.OrdinalIgnoreCase)))
            .ThenByDescending(x => x.Updated).Take(16).Select(x => new { x.Category, x.Text });
        return JsonSerializer.Serialize(top, PodProjectPlan.Json);
    }
}
