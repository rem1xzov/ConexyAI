using ConexyAI.Extensions;
using ConexyAI.Service;
using ConexyAI.Service.Device;
using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Mvc;

namespace ConexyAI.Controller;

[ApiController, Authorize, Route("api/computer/{task:guid}")]
[ResponseCache(NoStore = true, Location = ResponseCacheLocation.None)]
public sealed class ComputerController : ControllerBase
{
    private ComputerSession? Session(Guid task) =>
        User.TryGetUserId(out var id) ? ComputerSession.Find(task, id) : null;

    [HttpGet]
    public IActionResult Status(Guid task) => Session(task) is { } s ? Ok(s.Status()) : NotFound();

    public record Control(bool Pause, int Revision);
    [HttpPost]
    public IActionResult Set(Guid task, [FromBody] Control command)
    {
        if (Session(task) is not { } s) return NotFound();
        return s.Change(command.Pause, command.Revision) ? Ok(s.Status()) : Conflict(s.Status());
    }

    public record Input(int Revision, int X, int Y, string? Text, string? Key);
    [HttpPost("input")]
    public async Task<IActionResult> InputAction(Guid task, [FromBody] Input request,
        [FromServices] IConexyBrowserService browser, CancellationToken ct)
    {
        if (Session(task) is not { } s) return NotFound();
        return await s.Manual(browser, request.Revision, request.X, request.Y, request.Text, request.Key, ct)
            ? Ok(s.Status()) : Conflict(s.Status());
    }

    [HttpPost("frame/{surface}")]
    public async Task<IActionResult> Frame(Guid task, string surface, [FromServices] IDeviceToolBridge device,
        [FromServices] IConexyBrowserService browser, CancellationToken ct)
    {
        if (surface is not ("desktop" or "browser") || Session(task) is not { } s) return NotFound();
        try
        {
            var image = await s.Preview(task, surface, device, browser, ct);
            if (image == null || s.Status().Target != surface) return NoContent();
            return Ok(image);
        }
        catch (OperationCanceledException) { return NoContent(); }
    }
}