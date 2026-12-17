using System.Text.RegularExpressions;
using ConexyAI.DbContext;
using ConexyAI.Entity;
using ConexyAI.Extensions;
using ConexyAI.Service;
using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Mvc;
using Microsoft.EntityFrameworkCore;

namespace ConexyAI.Controller;

[ApiController, Authorize, Route("api/pods")]
public partial class PodsController(DbConexy db) : ControllerBase
{
    private IQueryable<ReleasePod> Mine => db.Pods.Where(p => p.Owner == User.GetUserId());

    private Task<IActionResult?> Gate(CancellationToken ct) =>
        PodsEntitlement.GateAsync(db, User.GetUserId(), ct);

    [HttpGet]
    public async Task<IActionResult> List(CancellationToken ct)
    {
        if (await Gate(ct) is { } denied) return denied;
        // CALLS_REMOVED: old voice-call rows and their transcripts must not surface as Pod activity.
        return Ok(await Mine.OrderBy(p => p.Name)
            .Select(p => new { p.Id, p.Name, p.Avatar, p.Repo, p.Workflow, p.Minutes, p.Next, p.BackgroundPaused,
                lastMessage = db.PodWork.Where(m => m.PodId == p.Id && m.Thread == null &&
                        m.Kind != "call" && m.CallId == null)
                    .OrderByDescending(m => m.Created).Select(m => new {m.State,m.Created,m.Kind}).FirstOrDefault(),
                nextReminder = db.PodSchedules.Where(s => s.PodId == p.Id && !s.Paused)
                    .OrderBy(s => s.Next).Select(s => (DateTime?)s.Next).FirstOrDefault(),
                runs = p.Runs.OrderByDescending(r => r.Created).Take(50)
                    .Select(r => new { r.Id, r.Created, r.State, r.Events, r.Delivery, manual = r.Key.StartsWith("m") })
            }).ToListAsync(ct));
    }

    // The first 144 avatar IDs remain the classic collection; modern IDs pack
    // body, finish, eyewear and headwear. All profiles use the existing Avatar column.
    private const int AvatarLimit = 144 + 3 * 6 * 4 * 4;

    private static bool IsValidAvatar(int avatar) => avatar is >= 0 and < AvatarLimit;

    public record Input(string Name, string Repo, string Workflow, int Minutes, int Avatar = 0);

    [HttpPost("personal")]
    public async Task<IActionResult> Personal(Profile input, CancellationToken ct)
    {
        if (await Gate(ct) is { } denied) return denied;
        if (!IsValidAvatar(input.Avatar) || string.IsNullOrWhiteSpace(input.Name) || input.Name.Length > 80 ||
            await Mine.CountAsync(ct) >= 20) return BadRequest();
        var pod = new ReleasePod { Name = input.Name.Trim(), Avatar = input.Avatar, Owner = User.GetUserId(),
            Repo = "", Workflow = "", Minutes = 0 };
        db.Pods.Add(pod);
        await db.SaveChangesAsync(ct);
        return Ok(pod.Id);
    }

    [HttpPost]
    public async Task<IActionResult> Create(Input input, CancellationToken ct)
    {
        if (await Gate(ct) is { } denied) return denied;
        if (!IsValidAvatar(input.Avatar) || string.IsNullOrWhiteSpace(input.Name) || input.Name.Length > 80 ||
            !Regex.IsMatch(input.Repo, @"\A[A-Za-z0-9-]{1,39}/[A-Za-z0-9_-][A-Za-z0-9_.-]{0,99}\z") ||
            !Regex.IsMatch(input.Workflow, @"\A([0-9]{1,20}|[A-Za-z0-9_.-]{1,100}\.ya?ml)\z") ||
            input.Minutes is < 1 or > 10080 || await Mine.CountAsync(ct) >= 20) return BadRequest();
        var pod = new ReleasePod { Name = input.Name.Trim(), Avatar = input.Avatar, Repo = input.Repo, Workflow = input.Workflow,
            Owner = User.GetUserId(), Minutes = input.Minutes, Next = DateTime.UtcNow.AddMinutes(input.Minutes) };
        db.Pods.Add(pod);
        await db.SaveChangesAsync(ct);
        return Ok(pod.Id);
    }

    [HttpPost("{id:guid}/run/{key:guid}")]
    public async Task<IActionResult> Run(Guid id, Guid key, CancellationToken ct)
    {
        if (await Gate(ct) is { } denied) return denied;
        await using var tx = await db.Database.BeginTransactionAsync(ct);
        var owner = User.GetUserId();
        var pod = await db.Pods.FromSqlInterpolated(
            $"""SELECT * FROM "Pods" WHERE "Id"={id} AND "Owner"={owner} FOR UPDATE""").SingleOrDefaultAsync(ct);
        if (pod == null) return NotFound();
        if (pod.Repo == "") return BadRequest();
        var runs = db.PodRuns.Where(r => r.PodId == id);
        var request = "m" + key;
        if (await runs.AnyAsync(r => r.Key == request, ct)) return Accepted();
        if (await runs.AnyAsync(r => r.State == "queued" || r.Created > DateTime.UtcNow.AddSeconds(-10), ct))
            return Conflict();
        db.PodRuns.Add(new PodRun { PodId = id, Key = request });
        await db.SaveChangesAsync(ct);
        await tx.CommitAsync(ct);
        return Accepted();
    }

    [HttpPut("{id:guid}")]
    public async Task<IActionResult> Schedule(Guid id, [FromQuery] bool paused, [FromQuery] int minutes, CancellationToken ct)
    {
        if (await Gate(ct) is { } denied) return denied;
        if (minutes is < 1 or > 10080) return BadRequest();
        DateTime? next = paused ? null : DateTime.UtcNow.AddMinutes(minutes);
        return await Mine.Where(p => p.Id == id && p.Repo != "").ExecuteUpdateAsync(s => s
            .SetProperty(p => p.Next, next).SetProperty(p => p.Minutes, minutes), ct) == 1 ? NoContent() : NotFound();
    }

    public record Profile(string Name, int Avatar);

    [HttpPut("{id:guid}/profile")]
    public async Task<IActionResult> Edit(Guid id, Profile input, CancellationToken ct)
    {
        if (await Gate(ct) is { } denied) return denied;
        if (!IsValidAvatar(input.Avatar) || string.IsNullOrWhiteSpace(input.Name) || input.Name.Length > 80)
            return BadRequest();
        return await Mine.Where(p => p.Id == id).ExecuteUpdateAsync(s => s
            .SetProperty(p => p.Name, input.Name.Trim()).SetProperty(p => p.Avatar, input.Avatar), ct) == 1
            ? NoContent() : NotFound();
    }

    [HttpDelete("{id:guid}")]
    public async Task<IActionResult> Delete(Guid id, CancellationToken ct)
    {
        if (await Gate(ct) is { } denied) return denied;
        return await Mine.Where(p => p.Id == id).ExecuteDeleteAsync(ct) == 1 ? NoContent() : NotFound();
    }
}
