using ConexyAI.Contract;
using Microsoft.EntityFrameworkCore;

namespace ConexyAI.Service;

public sealed partial class PodAssistant
{
    // An explicitly enabled cloud binding pins the account for this source. In particular a
    // revoked work Gmail must never silently become personal Gmail via the owner's online PC.
    private async Task<IReadOnlyList<DeviceToolSpec>> DesktopToolsForPodAsync(Guid owner, Guid podId, CancellationToken ct)
    {
        var tools = PodDesktopGoogle.Available(deviceBridge, owner);
        if (tools.Count == 0) return tools;
        var cloud = await db.PodGrants.AsNoTracking().Where(g => g.PodId == podId && g.Pod.Owner == owner &&
            g.Account != "" && !g.Account.StartsWith("?")).Select(g => g.Source).ToListAsync(ct);
        return tools.Where(t => !cloud.Contains(t.Name switch
        {
            PodDesktopGoogle.GmailSearch or PodDesktopGoogle.GmailRead => "gmail",
            PodDesktopGoogle.CalendarEvents => "calendar",
            PodDesktopGoogle.DriveSearch or PodDesktopGoogle.DriveRead => "docs",
            _ => ""
        })).ToArray();
    }
}
