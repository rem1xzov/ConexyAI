using System.Runtime.CompilerServices;
using ConexyAI.Desktop;
using ConexyAI.Desktop.Tools;
using ConexyAI.Service;

// AGENT_CURSOR: тесты курсоров агентов на экране. Формат cursors.txt (цвет|X|Y|роль|changed|at),
// политика протухания по метке времени и то, что оверлей рисует стрелку-полигон, а не кружок.
// Сам PowerShell-рендеринг в тестах не исполняется (нет рабочего стола/окна) — проверяются маркеры
// скрипта; геометрия и вызовы GDI+ проверены чтением CursorOverlay.Script.
internal static class DesktopCursorOverlayTests
{
    [ModuleInitializer]
    internal static void Register()
    {
        TestRegistry.Add("desktop cursor overlay: a line round-trips color, coordinates, flag and timestamp",
            LineRoundTripAsync);
        TestRegistry.Add("desktop cursor overlay: stale cursors expire, fresh ones stay",
            ExpiryAsync);
        TestRegistry.Add("desktop cursor overlay: every agent keeps its own color and coordinates",
            MultipleAgentsAsync);
        TestRegistry.Add("desktop cursor overlay: legacy lines without a timestamp use the file time",
            LegacyLinesAsync);
        TestRegistry.Add("desktop cursor overlay: cursors.txt carries the timestamp and Clear empties it",
            PersistedFileAsync);
        TestRegistry.Add("desktop cursor overlay: the script draws an arrow polygon, not a circle",
            ArrowScriptAsync);
    }

    private static void Assert(bool condition, string message) => TestRegistry.Assert(condition, message);

    private static Task LineRoundTripAsync()
    {
        var at = DateTimeOffset.FromUnixTimeMilliseconds(1_790_000_000_123).UtcDateTime;
        var entry = new AgentCursorEntry(
            "agent-2", "backend", "#5FD7AF", "computer_click", 120, 80, null, null, true, at);
        var line = CursorFeed.FormatLine(entry);

        Assert(line.Contains("|120|80|backend|1|", StringComparison.Ordinal),
            $"coordinates, role and changed flag are written, got '{line}'");
        Assert(CursorFeed.TryParseLine(line, out var parsed), "the serialized line parses back");
        Assert(parsed.Color == "#5FD7AF", "the agent color round-trips");
        Assert(parsed.X == 120 && parsed.Y == 80, "the coordinates round-trip");
        Assert(parsed.Role == "backend" && parsed.Changed, "the role and changed flag round-trip");
        Assert(parsed.At == at, $"the timestamp round-trips to the millisecond, got {parsed.At:o}");
        return Task.CompletedTask;
    }

    private static Task ExpiryAsync()
    {
        var now = DateTime.UtcNow;
        var fresh = new AgentCursorEntry(
            "lead", "lead", "#FF8787", "computer_click", 10, 20, null, null, true, now.AddSeconds(-2));
        var stale = new AgentCursorEntry(
            "agent-2", "backend", "#5FD7AF", "computer_click", 30, 40, null, null, true, now.AddSeconds(-40));
        var raw = string.Join("\n", new[] { CursorFeed.FormatLine(fresh), CursorFeed.FormatLine(stale) });

        // TTL — те же 20 с, что видит оверлей через CONEXY_CURSOR_TTL_MS.
        Assert(CursorFeed.DefaultTtl == TimeSpan.FromSeconds(20), "the default cursor lifetime is 20 seconds");

        var live = CursorFeed.ParseLiveLines(raw, now);
        Assert(live.Count == 1, $"only the recent cursor is drawn, got {live.Count}");
        Assert(live[0].Color == "#FF8787", "the surviving cursor is the fresh one");

        Assert(CursorFeed.ParseLiveLines(raw, now.AddSeconds(60)).Count == 0,
            "after the TTL every cursor is hidden, so old arrows cannot stay on screen");
        return Task.CompletedTask;
    }

    private static Task MultipleAgentsAsync()
    {
        var now = DateTime.UtcNow;
        var lead = new AgentCursorEntry(
            "lead", "lead", AgentCursorColors.Lead, "computer_click", 100, 200, null, null, true, now);
        var helper = new AgentCursorEntry(
            "agent-2", "backend", "#5FD7AF", "computer_type", 500, 600, null, null, false, now);
        var raw = string.Join("\n", new[] { CursorFeed.FormatLine(lead), CursorFeed.FormatLine(helper) });

        var live = CursorFeed.ParseLiveLines(raw, now);
        Assert(live.Count == 2, $"both agents are parsed, got {live.Count}");
        Assert(live[0].Color == AgentCursorColors.Lead && live[0].X == 100 && live[0].Y == 200,
            "the lead keeps its own color and coordinates");
        Assert(live[1].Color == "#5FD7AF" && live[1].X == 500 && live[1].Y == 600,
            "the helper keeps its own color and coordinates");
        Assert(!live[1].Changed, "the changed flag is preserved per agent");
        return Task.CompletedTask;
    }

    private static Task LegacyLinesAsync()
    {
        var now = DateTime.UtcNow;
        // Старый формат (до CURSOR_TTL): метки времени нет, только пять полей.
        const string legacy = "#5FD7AF|30|40|backend|1";

        Assert(CursorFeed.TryParseLine(legacy, out var parsed) && parsed.At is null,
            "an old line still parses, with no timestamp");
        Assert(CursorFeed.ParseLiveLines(legacy, now, legacyAt: now.AddSeconds(-3)).Count == 1,
            "an old line is drawn while its file was just written (backward compatible with an old client)");
        Assert(CursorFeed.ParseLiveLines(legacy, now).Count == 0,
            "an old line without file time is stale, not drawn forever");
        return Task.CompletedTask;
    }

    // Реальная запись файла, который читает оверлей: at на месте, Clear() гасит стрелки сразу.
    private static Task PersistedFileAsync()
    {
        var previousHome = Environment.GetEnvironmentVariable("CONEXY_HOME");
        var home = Path.Combine(Path.GetTempPath(), "conexy-cursor-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(home);
        try
        {
            Environment.SetEnvironmentVariable("CONEXY_HOME", home);
            using (DesktopSessionScope.Enter(new DesktopSessionState()))
            {
                CursorFeed.Update(new AgentCursorEntry(
                    "lead", "lead", AgentCursorColors.Lead, "computer_click", 10, 20, null, null, true, DateTime.UtcNow));

                var raw = File.ReadAllText(CursorFeed.FilePath).Trim();
                Assert(CursorFeed.TryParseLine(raw, out var parsed), "the overlay file line parses");
                Assert(parsed.At is { } at && (DateTime.UtcNow - at).Duration() < TimeSpan.FromMinutes(1),
                    "the overlay file carries the update timestamp");
                Assert(parsed.Role == "lead" && parsed.X == 10 && parsed.Y == 20, "the overlay file keeps the entry");

                CursorFeed.Clear();
                Assert(File.ReadAllText(CursorFeed.FilePath).Trim().Length == 0,
                    "clearing the feed empties cursors.txt, so the arrows disappear at turn end");
            }
        }
        finally
        {
            Environment.SetEnvironmentVariable("CONEXY_HOME", previousHome);
            try { Directory.Delete(home, recursive: true); }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException) { }
        }

        return Task.CompletedTask;
    }

    private static Task ArrowScriptAsync()
    {
        var script = CursorOverlay.Script;

        Assert(script.Contains("DrawPolygon", StringComparison.Ordinal),
            "the cursor body is filled as a polygon");
        Assert(script.Contains("$script:arrow", StringComparison.Ordinal),
            "the classic mouse-pointer silhouette points are defined");
        Assert(!script.Contains("DrawEllipse", StringComparison.Ordinal)
               && !script.Contains("FillEllipse", StringComparison.Ordinal),
            "no circle-only cursor drawing remains");
        Assert(script.Contains("$script:outline", StringComparison.Ordinal)
               && script.Contains("#101010", StringComparison.Ordinal),
            "the outline is thick near-black, as in the reference image");
        Assert(script.Contains("CONEXY_CURSOR_TTL_MS", StringComparison.Ordinal),
            "the overlay applies the configurable TTL");
        Assert(script.Contains("FromUnixTimeMilliseconds", StringComparison.Ordinal)
               && script.Contains("LastWriteTimeUtc", StringComparison.Ordinal),
            "the overlay reads the per-line timestamp and falls back to the file time for old lines");
        Assert(script.Contains("FillRectangle", StringComparison.Ordinal)
               && script.Contains("DashStyle", StringComparison.Ordinal),
            "each arrow keeps a dark label pill; unchanged cursors get a dashed outline");
        return Task.CompletedTask;
    }
}
