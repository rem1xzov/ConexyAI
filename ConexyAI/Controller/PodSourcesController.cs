using ConexyAI.DbContext;
using ConexyAI.Extensions;
using ConexyAI.Service;
using ConexyAI.Service.Device;
using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Mvc;
using Microsoft.EntityFrameworkCore;

namespace ConexyAI.Controller;

[ApiController, Authorize, Route("api/pods")]
public class PodSourcesController(DbConexy db, PodSources sources, IDeviceToolBridge? deviceBridge = null) : ControllerBase
{
    private Task<IActionResult?> Gate(CancellationToken ct) =>
        PodsEntitlement.GateAsync(db, User.GetUserId(), ct);

    [HttpGet("catalog")]
    public async Task<IActionResult> Catalog(CancellationToken ct)
    {
        if (await Gate(ct) is { } denied) return denied;
        var desktopSources = PodDesktopGoogle.Sources(PodDesktopGoogle.Available(deviceBridge, User.GetUserId()));
        return Ok(new
        {
            google = sources.Enabled,
            setupOrigin = sources.SetupOrigin,
            desktopGoogle = desktopSources.Count > 0,
            desktopSources
        });
    }

    [HttpPost("{id:guid}/sources/{source}")]
    public async Task<IActionResult> Begin(Guid id, string source, [FromQuery] string? resource, CancellationToken ct)
    {
        if (await Gate(ct) is { } denied) return denied;
        if (!await db.Pods.AnyAsync(p => p.Id == id && p.Owner == User.GetUserId(), ct)) return NotFound();
        var url = await sources.Begin(id, source, resource ?? "", ct);
        return url == null ? BadRequest() : Ok(new { url });
    }

    // Finish OAuth only in the authenticated browser of the Pod owner. The URL fragment
    // stays out of the frontend access log and is removed before the code exchange.
    [AllowAnonymous, HttpGet("google/callback")]
    public IActionResult Callback(string? state, string? code, string? error = null)
    {
        Response.Headers["Referrer-Policy"] = "no-referrer";
        Response.Headers.CacheControl = "no-store";
        // Do not echo raw provider error strings or leave credentials in a query/deep link.
        if (string.IsNullOrEmpty(state) || state.Length > 4096) return BadRequest();
        var target = "/#pod-google=" + Uri.EscapeDataString(state);
        return LocalRedirect(!string.IsNullOrEmpty(error) || string.IsNullOrEmpty(code) || code.Length > 4096
            ? target + "&canceled=1" : target + "&code=" + Uri.EscapeDataString(code));
    }

    public record GoogleCallback(string State, string Code);

    [HttpPost("google/finish")]
    public async Task<IActionResult> Finish(GoogleCallback callback, CancellationToken ct)
    {
        if (await Gate(ct) is { } denied) return denied;
        try { return Ok(new { id = await sources.Complete(User.GetUserId(), callback.State, callback.Code, ct) }); }
        catch (Exception) when (!ct.IsCancellationRequested) { return BadRequest(); }
    }

    [HttpPut("{id:guid}/grants/{key:guid}")]
    public async Task<IActionResult> Enable(Guid id, Guid key, CancellationToken ct)
    {
        if (await Gate(ct) is { } denied) return denied;
        return await db.PodGrants.Where(g => g.Id == key && g.PodId == id && g.Pod.Owner == User.GetUserId() && g.Account.StartsWith("?"))
            .ExecuteUpdateAsync(s => s.SetProperty(g => g.Account, g => g.Account.Substring(1)), ct) == 1 ? NoContent() : NotFound();
    }

    [HttpDelete("{id:guid}/grants/{key:guid}")]
    public async Task<IActionResult> Revoke(Guid id, Guid key, CancellationToken ct)
    {
        if (await Gate(ct) is { } denied) return denied;
        await using var tx = await db.Database.BeginTransactionAsync(ct);
        if (await db.PodGrants.Where(g => g.Id == key && g.PodId == id && g.Pod.Owner == User.GetUserId())
            .ExecuteDeleteAsync(ct) != 1) return NotFound();
        await db.PodSchedules.Where(s => s.PodId == id && s.GrantId == key)
            .ExecuteUpdateAsync(s => s.SetProperty(x => x.Paused, true), ct);
        await tx.CommitAsync(ct);
        return NoContent();
    }
}
