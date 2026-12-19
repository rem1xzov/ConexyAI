using ConexyAI.Extensions;
using ConexyAI.Service.Office;
using ConexyAI.Entity;
using ConexyAI.Contract;
using ConexyAI.Service;
using Microsoft.AspNetCore.Mvc;
using Microsoft.EntityFrameworkCore;

namespace ConexyAI.Controller;

public partial class PodsController
{
    [HttpGet("{id:guid}/conversation")]
    public async Task<IActionResult> Conversation(Guid id, Guid? thread, CancellationToken ct)
    {
        if (await Gate(ct) is { } denied) return denied;
        var pod = await Mine.Where(p => p.Id == id).Select(p => new
        {
            p.Instructions,
            p.AutoMemory,
            p.MemoryOff,
            Memory = thread == null ? p.Memory : "",
            p.BackgroundPaused
        }).SingleOrDefaultAsync(ct);
        if (pod == null) return NotFound();
        // CALLS_REMOVED: old voice-call rows and their transcripts are no longer part of conversation.
        var messages = await db.PodWork.Where(m => m.PodId == id && m.Thread == thread &&
                m.Kind != "call" && m.CallId == null)
            .OrderByDescending(m => m.Created).Take(100).Select(m => new
            {
                m.Id,
                m.Kind,
                m.Created,
                m.Finished,
                m.CallId,
                m.Prompt,
                m.Answer,
                m.State,
                m.Delivery,
                m.FileName,
                m.Mime,
                m.Transcript,
                m.GrantId,
                m.Request
            }).ToListAsync(ct);
        messages.Reverse();
        var schedules = await db.PodSchedules.AsNoTracking().Where(s => s.PodId == id && thread == null)
            .OrderBy(s => s.Next).Select(s => new { s.Id, s.Prompt, s.Next, s.Minutes, s.Zone, s.GrantId, s.Paused }).ToListAsync(ct);
        var grants = await db.PodGrants.Where(g => g.PodId == id && thread == null)
            .Select(g => new { g.Id, g.Source, g.Resource, g.Account, needsReconnect = g.Secret == "" }).ToListAsync(ct);
        // A scheduled GitHub card is a view of the durable check, not an LLM message.
        // Temporary chats never expose these persistent request/result pairs.
        var githubChecks = await db.PodGitHubChecks.AsNoTracking().Where(c => c.PodId == id &&
                thread == null && c.ChatPrompt != null)
            .OrderByDescending(c => c.Created).ThenBy(c => c.Id).Take(100)
            .Select(c => new { c.Id, c.Repo, c.Workflow, c.Created, c.Due, c.CheckedAt, c.Status, c.RunUrl,
                c.Conclusion, c.FailureDetail, c.Delivery, prompt = c.ChatPrompt })
            .ToListAsync(ct);
        githubChecks.Reverse();
        return Ok(new { pod, messages, schedules, grants, githubChecks });
    }

    public record Notes(string Instructions, string Memory, bool MemoryOff, bool AutoMemory = false);

    [HttpPut("{id:guid}/memory")]
    public async Task<IActionResult> Remember(Guid id, Notes input, CancellationToken ct)
    {
        if (await Gate(ct) is { } denied) return denied;
        if (input.Instructions.Length > 4000 || input.Memory.Length > 8000) return BadRequest();
        return await Mine.Where(p => p.Id == id).ExecuteUpdateAsync(s => s
            .SetProperty(p => p.Instructions, input.Instructions)
            .SetProperty(p => p.ControlVersion, p => p.ControlVersion + 1)
            .SetProperty(p => p.AutoMemory, input.AutoMemory && !input.MemoryOff)
            .SetProperty(p => p.Memory, input.Memory).SetProperty(p => p.MemoryOff, input.MemoryOff), ct) == 1
            ? NoContent() : NotFound();
    }

    public record Message(Guid Request, string Prompt, string Kind = "chat", Guid? Thread = null,
        TaskAttachment? File = null, string? Transcript = null, Guid? GrantId = null, Guid? CallId = null);

    [HttpPost("{id:guid}/messages"), RequestSizeLimit(8_000_000)]
    public async Task<IActionResult> Send(Guid id, Message input, CancellationToken ct,
        [FromServices] PodGitHubCheckAdmission? githubAdmission = null)
    {
        if (await Gate(ct) is { } denied) return denied;
        if (input.Kind is not ("chat" or "task") || input.Request == Guid.Empty ||
            input.Prompt.Contains((char)0) || input.Prompt.Length > 12000 || input.Transcript?.Length > 6000 ||
            input.Thread != null && (input.Kind != "chat" || input.GrantId != null)) return BadRequest();
        if (!await Mine.AnyAsync(p => p.Id == id, ct)) return NotFound();

        var githubCommand = PodGitHubChatCommand.Parse(input.Prompt, out var githubDelay, out var mentionedRepo);
        if (githubCommand != PodGitHubChatCommand.Match.None)
        {
            if (input.Kind != "chat" || input.Thread != null || input.File != null ||
                input.Transcript != null || input.GrantId != null || input.CallId != null)
                return UnprocessableEntity(new { code = "pods_github_check_mode" });
            if (githubCommand == PodGitHubChatCommand.Match.Invalid)
                return UnprocessableEntity(new { code = "pods_github_check_phrase" });
            ArgumentNullException.ThrowIfNull(githubAdmission);
            return GitHubAdmissionResponse(await githubAdmission.ScheduleAsync(User.GetUserId(), id,
                input.Request, githubDelay, null, null, input.Prompt.Trim(), ct, mentionedRepo));
        }

        if (input.CallId is Guid session)
        {
            if (input.Thread != null || input.File != null || input.GrantId != null || input.Request == session) return BadRequest();
            if (await db.PodWork.AnyAsync(m => m.PodId == id && m.Request == input.Request && m.CallId == session, ct)) return Accepted();
            if (!await db.PodWork.AnyAsync(m => m.PodId == id && m.Request == session && m.Kind == "call" &&
                m.State == "live" && m.Lease > DateTime.UtcNow, ct)) return Conflict();
        }
        if (input.GrantId != null && !await db.PodGrants.AnyAsync(g => g.Id == input.GrantId && g.PodId == id && g.Secret != "" && g.Account != "" && !g.Account.StartsWith("?"), ct))
            return NotFound();
        var row = new PodWork
        {
            PodId = id,
            Request = input.Request,
            CallId = input.CallId,
            Prompt = input.Prompt.Trim(),
            Kind = input.Kind,
            Thread = input.Thread,
            GrantId = input.GrantId
        };
        if (input.File is { } file)
        {
            byte[] data;
            try { data = Convert.FromBase64String(file.ContentBase64); }
            catch (FormatException) { return BadRequest(); }
            if (data.Length is < 1 or > 5242880 || file.FileName.Length is < 1 or > 150 ||
                file.FileName.Any(char.IsControl) || file.FileName.IndexOfAny(['/', '\\']) >= 0) return BadRequest();
            var ext = Path.GetExtension(file.FileName).ToLowerInvariant();
            row.Mime = ext switch
            {
                ".png" when AttachmentMedia.DetectContentType(data) == "image/png" => "image/png",
                ".jpeg" or ".jpg" when AttachmentMedia.DetectContentType(data) == "image/jpeg" => "image/jpeg",
                ".webp" when AttachmentMedia.DetectContentType(data) == "image/webp" => "image/webp",
                ".pdf" when data.AsSpan().StartsWith("%PDF-"u8) => "application/pdf",
                ".docx" or ".xlsx" or ".pptx" when data.AsSpan().StartsWith("PK"u8) => "application/octet-stream",
                ".txt" or ".csv" or ".md" or ".json" or ".py" or ".cs" or ".js" or ".ts" when !data.Contains((byte)0) => "text/plain",
                ".wav" when data.AsSpan().StartsWith("RIFF"u8) && data.Length > 44 && data.AsSpan(8, 4).SequenceEqual("WAVE"u8) => "audio/wav",
                ".webm" when data.AsSpan().StartsWith(new byte[] { 26, 69, 223, 163 }) => "audio/webm",
                ".ogg" when data.AsSpan().StartsWith("OggS"u8) => "audio/ogg",
                ".m4a" when data.Length > 12 && data.AsSpan(4, 4).SequenceEqual("ftyp"u8) => "audio/mp4",
                _ => null
            };
            if (row.Mime == null) return BadRequest();
            if (row.Mime.StartsWith("audio/"))
            {
                if (string.IsNullOrWhiteSpace(input.Transcript)) return BadRequest();
                row.Transcript = input.Transcript;
            }
            row.FileName = file.FileName;
            row.File = new PodBlob { Data = data };
        }
        if (row.Prompt.Length == 0 && string.IsNullOrWhiteSpace(row.Transcript)) return BadRequest();
        var existing = db.PodWork.Where(m => m.PodId == id);
        if (await existing.AnyAsync(m => m.Request == input.Request, ct)) return Accepted();
        if (await existing.CountAsync(m => m.State == "queued" || m.Created > DateTime.UtcNow.AddMinutes(-1), ct) >= 20)
            return StatusCode(429);
        db.PodWork.Add(row);
        try { await db.SaveChangesAsync(ct); }
        catch (DbUpdateException e) when (e.InnerException is Npgsql.PostgresException { SqlState: "23505" }) { }
        return Accepted();
    }

    [HttpGet("{id:guid}/answers/{work:guid}/{format}")]
    public async Task<IActionResult> Export(Guid id, Guid work, string format, CancellationToken ct)
    {
        if (await Gate(ct) is { } denied) return denied;
        var answer = await db.PodWork.Where(m => m.PodId == id && m.Id == work && m.Pod.Owner == User.GetUserId() &&
            m.State == "done").Select(m => m.Answer).SingleOrDefaultAsync(ct);
        if (answer == null) return NotFound();
        Response.Headers.CacheControl = "private, no-store";
        if (format == "md") return File(System.Text.Encoding.UTF8.GetBytes(answer), "text/markdown", $"Pod-{work}.md");
        if (!OfficeDocumentWriter.TryParseFormat(format, out var office)) return BadRequest();
        return File(OfficeDocumentWriter.Create(office, answer), OfficeDocumentWriter.ContentType(office),
            $"Pod-{work}" + OfficeDocumentWriter.Extension(office));
    }
    [HttpGet("{id:guid}/files/{work:guid}")]
    public async Task<IActionResult> Download(Guid id, Guid work, CancellationToken ct)
    {
        if (await Gate(ct) is { } denied) return denied;
        var file = await db.PodWork.Where(m => m.Id == work && m.PodId == id && m.File != null &&
            Mine.Any(p => p.Id == m.PodId)).Select(m => new { m.File!.Data, m.Mime, m.FileName }).SingleOrDefaultAsync(ct);
        if (file == null) return NotFound();
        Response.Headers.CacheControl = "private, no-store";
        Response.Headers["X-Content-Type-Options"] = "nosniff";
        return File(file.Data, file.Mime!, file.FileName);
    }

    [HttpPost("{id:guid}/messages/{work:guid}/first")]
    public async Task<IActionResult> Prioritize(Guid id, Guid work, CancellationToken ct)
    {
        if (await Gate(ct) is { } denied) return denied;
        return await db.PodWork.Where(m => m.Id == work && m.PodId == id && Mine.Any(p => p.Id == id)
            && m.State == "queued" && m.Kind == "task").ExecuteUpdateAsync(s => s
            .SetProperty(m => m.Due, DateTime.UtcNow.AddYears(-1)), ct) == 1 ? NoContent() : NotFound();
    }

    [HttpPost("{id:guid}/messages/{work:guid}/retry")]
    public async Task<IActionResult> Retry(Guid id, Guid work, CancellationToken ct)
    {
        if (await Gate(ct) is { } denied) return denied;
        var conversation = db.PodWork.Where(m => m.PodId == id && Mine.Any(p => p.Id == id));
        // Retry only user-submitted work; recurring summaries, reminders and old calls
        // have a separate lifecycle. Reuse the row so all original input is kept.
        var row = conversation.Where(m => m.Id == work && m.CallId == null &&
            (m.Kind == "chat" || m.Kind == "task"));

        var state = await row.Select(m => m.State).SingleOrDefaultAsync(ct);
        if (state == null) return NotFound();
        if (state != "error") return Conflict();

        var now = DateTime.UtcNow;
        if (await conversation.CountAsync(m => m.Id != work &&
                (m.State == "queued" || m.Created > now.AddMinutes(-1)), ct) >= 20)
            return StatusCode(429);

        var requeued = await row.Where(m => m.State == "error").ExecuteUpdateAsync(s => s
            .SetProperty(m => m.State, "queued")
            .SetProperty(m => m.Due, now)
            .SetProperty(m => m.Attempts, 0)
            .SetProperty(m => m.Answer, (string?)null)
            .SetProperty(m => m.Finished, (DateTime?)null)
            .SetProperty(m => m.Lease, (DateTime?)null)
            .SetProperty(m => m.Claim, (Guid?)null)
            .SetProperty(m => m.Delivery, (string?)null), ct);
        return requeued == 1 ? Accepted() : Conflict();
    }

    [HttpDelete("{id:guid}/messages/{work:guid}")]
    public async Task<IActionResult> Cancel(Guid id, Guid work, CancellationToken ct)
    {
        if (await Gate(ct) is { } denied) return denied;
        return await db.PodWork.Where(m => m.Id == work && m.PodId == id && Mine.Any(p => p.Id == id)
            && (m.State == "queued" || m.State == "running")).ExecuteUpdateAsync(s => s
            .SetProperty(m => m.State, "stopped").SetProperty(m => m.Finished, DateTime.UtcNow), ct) == 1 ? NoContent() : NotFound();
    }

    [HttpDelete("{id:guid}/temporary/{thread:guid}")]
    public async Task<IActionResult> ForgetThread(Guid id, Guid thread, CancellationToken ct)
    {
        if (await Gate(ct) is { } denied) return denied;
        await db.PodWork.Where(m => m.PodId == id && m.Thread == thread && Mine.Any(p => p.Id == id)).ExecuteDeleteAsync(ct);
        return NoContent();
    }

    public record ScheduleInput(string Prompt, DateTimeOffset Next, string Zone, int Minutes, Guid? GrantId = null);

    [HttpPut("{id:guid}/schedules/{key:guid}")]
    public async Task<IActionResult> SetSchedule(Guid id, Guid key, ScheduleInput input, CancellationToken ct)
    {
        if (await Gate(ct) is { } denied) return denied;
        if ((input.Minutes != 0 && input.Minutes is < 15 or > 525600) || input.Next <= DateTimeOffset.UtcNow ||
            input.Next > DateTimeOffset.UtcNow.AddYears(5) || string.IsNullOrWhiteSpace(input.Prompt) ||
            input.Prompt.Length > 4000 || !TimeZoneInfo.TryFindSystemTimeZoneById(input.Zone, out _) ||
            input.Minutes == 0 && input.GrantId != null) return BadRequest();
        if (!await Mine.AnyAsync(p => p.Id == id, ct) || input.GrantId != null &&
            !await db.PodGrants.AnyAsync(g => g.Id == input.GrantId && g.PodId == id && g.Secret != "" && g.Account != "" && !g.Account.StartsWith("?"), ct)) return NotFound();
        if (await db.PodSchedules.AnyAsync(s => s.Id == key && s.PodId != id, ct)) return NotFound();
        var list = db.PodSchedules.Where(s => s.PodId == id);
        var row = await list.SingleOrDefaultAsync(s => s.Id == key, ct);
        if (row == null)
        {
            if (await list.CountAsync(ct) >= 30) return BadRequest();
            row = new PodSchedule { Id = key, PodId = id };
            db.PodSchedules.Add(row);
        }
        row.Next = input.Next.UtcDateTime;
        row.Minutes = input.Minutes;
        row.Prompt = input.Prompt;
        row.Zone = input.Zone;
        row.GrantId = input.GrantId;
        await db.SaveChangesAsync(ct);
        return NoContent();
    }

    [HttpPost("{id:guid}/schedules/{key:guid}/{actionName}")]
    public async Task<IActionResult> Control(Guid id, Guid key, string actionName, CancellationToken ct)
    {
        if (await Gate(ct) is { } denied) return denied;
        var row = db.PodSchedules.Where(s => s.PodId == id && s.Id == key && Mine.Any(p => p.Id == id));
        if (actionName == "now") row = row.Where(s => !s.Paused && !s.Pod.BackgroundPaused);
        if (actionName is "now" or "resume")
            row = row.Where(s => s.GrantId == null || db.PodGrants.Any(g => g.Id == s.GrantId && g.PodId == s.PodId &&
                g.Account != "" && !g.Account.StartsWith("?") && g.Secret != ""));
        var count = actionName switch
        {
            "pause" or "resume" => await row.ExecuteUpdateAsync(s => s.SetProperty(x => x.Paused, actionName == "pause"), ct),
            "now" => await row.ExecuteUpdateAsync(s => s.SetProperty(x => x.Next, DateTime.UtcNow), ct),
            "delete" => await row.ExecuteDeleteAsync(ct),
            _ => 0
        };
        return count == 1 ? NoContent() : NotFound();
    }

    [HttpPut("{id:guid}/background")]
    public async Task<IActionResult> Background(Guid id, bool paused, CancellationToken ct)
    {
        if (await Gate(ct) is { } denied) return denied;
        return await Mine.Where(p => p.Id == id).ExecuteUpdateAsync(s => s.SetProperty(p => p.BackgroundPaused, paused), ct) == 1
            ? NoContent() : NotFound();
    }
}
