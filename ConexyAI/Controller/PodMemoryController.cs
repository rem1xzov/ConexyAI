using Microsoft.AspNetCore.Mvc;
using Microsoft.EntityFrameworkCore;

namespace ConexyAI.Controller;

public partial class PodsController
{
    [HttpDelete("{id:guid}/memory")]
    public async Task<IActionResult> ClearMemory(Guid id, CancellationToken ct)
    {
        if (await Gate(ct) is { } denied) return denied;
        // A separate clear action cannot overwrite settings saved from another device.
        return await Mine.Where(p => p.Id == id).ExecuteUpdateAsync(s => s
            .SetProperty(p => p.Memory, ""), ct) == 1 ? NoContent() : NotFound();
    }
}
