using System.Runtime.CompilerServices;
using ConexyAI.Desktop;
using ConexyAI.Desktop.Tools;
using ConexyAI.Service;

// AGENT_CURSOR: тесты курсоров агентов на экране. Формат cursors.txt (цвет|X|Y|роль|changed|at),
// политика протухания по метке времени и то, что оверлей рисует стрелку-полигон, а не кружок.
// CURSOR_REAL: добавлены проверки «настоящего» курсора — активный агент выбирается по самой свежей метке,
// геометрия «Пера» — около 22×23, а скрипт оверлея подменяет системные курсоры невидимым
// (SetSystemCursor), следует за [System.Windows.Forms.Cursor]::Position на быстром тике и восстанавливает
// курсоры через маркер/heartbeat/watchdog/ProcessExit. Сам PowerShell-рендеринг и реальное скрытие курсора
// в тестах НЕ исполняются (нужен рабочий стол и нельзя трогать курсор пользователя): проверяются маркеры
// скрипта и C#-хелперы; встроенный C# P/Invoke отдельно компилируется проверкой Add-Type (см. отчёт).
internal static class DesktopCursorOverlayTests
{
    [ModuleInitializer]
    internal static void Register()
    {
        TestRegistry.Add("computer use: screenshot coordinates and small changes", () =>
        {
            Assert(ComputerTools.ToShot(-800, 200, -1600, 0, 0.5, 1600, 540) == (400, 100), "virtual origin and scale");
            Assert(ComputerTools.ToShot(1919, 1079, 0, 0, 0.66, 1267, 712) == (1266, 711), "edge rounding");
            byte[]? samples = null;
            var rgb = new byte[16 * 16 * 3];
            Assert(ComputerTools.DescribeChanges(rgb, 16, 16, ref samples, out var changed) == "" && !changed, "no previous frame");
            Array.Fill(rgb, (byte)255, 0, 16 * 3);
            Assert(ComputerTools.DescribeChanges(rgb, 16, 16, ref samples, out changed).Contains("(0,0)") && changed, "changed row");
            Assert(ComputerTools.DescribeChanges(rgb, 16, 16, ref samples, out changed).Contains("изменений нет") && !changed, "stable");
            Assert(ScreenStateParser.Parse("""screen_state:{"changed":false,"detailChanged":true}""")
                is { Changed: false, DetailChanged: true }, "small change survives transport");
            Assert(!ConexyAgentRunner.RequiresCodeCheck(["data.CSV", "total.txt", "deck.pptx"]), "data only");
            Assert(ConexyAgentRunner.RequiresCodeCheck(["data.csv", "main.py"]), "mixed project");
            return Task.CompletedTask;
        });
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
        TestRegistry.Add("desktop cursor overlay: the active agent is the freshest cursor, others are passive",
            ActiveSelectionAsync);
        TestRegistry.Add("desktop cursor overlay: the feather has the approved geometry and hotspot",
            GeometryAsync);
        TestRegistry.Add("desktop cursor overlay: the script hides the system cursor and follows the real mouse",
            RealCursorScriptAsync);
        TestRegistry.Add("desktop cursor overlay: the watchdog restores the cursor if the overlay dies",
            WatchdogScriptAsync);
        TestRegistry.Add("desktop cursor overlay: the hide marker records its owner and decides who restores",
            HideMarkerAsync);
        TestRegistry.Add("desktop cursor overlay: embedded interop replaces system cursors and hears process exit",
            InteropSourceAsync);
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

        var drawStart = script.IndexOf("function Draw-AgentCursor {", StringComparison.Ordinal);
        var drawEnd = script.IndexOf("$script:refresh = {", StringComparison.Ordinal);
        Assert(drawStart >= 0 && drawEnd > drawStart, "the cursor renderer is present");
        var draw = script[drawStart..drawEnd];
        Assert(draw.Contains("FillPolygon([System.Drawing.Brushes]::Black, $points)", StringComparison.Ordinal)
               && draw.Contains("DrawPolygon((Get-CursorOutlinePen $outlineWidth), $points)", StringComparison.Ordinal),
            "every cursor uses an opaque black fill and one outline");
        Assert(!draw.Contains("$Cursor", StringComparison.Ordinal)
               && !draw.Contains("Changed", StringComparison.Ordinal)
               && !script.Contains("Get-DimColor", StringComparison.Ordinal),
            "the cursor renderer cannot tint by agent identity or screenshot change");
        Assert(script.Contains("$script:arrow", StringComparison.Ordinal),
            "the feather silhouette points are defined");
        Assert(!script.Contains("DrawEllipse", StringComparison.Ordinal)
               && !script.Contains("FillEllipse", StringComparison.Ordinal),
            "no circle-only cursor drawing remains");
        Assert(script.Contains("Pen]::new([System.Drawing.Color]::White, $Width)", StringComparison.Ordinal)
               && script.Contains("LineJoin]::Round", StringComparison.Ordinal)
               && !script.Contains("DashStyle", StringComparison.Ordinal),
            "the rim is white, solid and has round joins");
        Assert(script.Contains("CONEXY_CURSOR_TTL_MS", StringComparison.Ordinal),
            "the overlay applies the configurable TTL");
        Assert(script.Contains("FromUnixTimeMilliseconds", StringComparison.Ordinal)
               && script.Contains("LastWriteTimeUtc", StringComparison.Ordinal),
            "the overlay reads the per-line timestamp and falls back to the file time for old lines");
        Assert(!script.Contains("DrawString", StringComparison.Ordinal)
               && script.Contains("DrawPath($frame.Pen", StringComparison.Ordinal)
               && script.Contains("Screen]::AllScreens", StringComparison.Ordinal),
            "no labels under agent pointers");
        return Task.CompletedTask;
    }

    // CURSOR_REAL: активный агент = самая свежая метка At. Его стрелка — «настоящий» курсор, остальные фон.
    private static Task ActiveSelectionAsync()
    {
        var now = DateTime.UtcNow;
        var older = new AgentCursorEntry(
            "agent-2", "backend", "#5FD7AF", "computer_click", 10, 20, null, null, true, now.AddSeconds(-5));
        var newest = new AgentCursorEntry(
            "lead", "lead", AgentCursorColors.Lead, "computer_click", 300, 400, null, null, true, now.AddSeconds(-1));
        var middle = new AgentCursorEntry(
            "agent-3", "frontend", "#FF87D7", "computer_click", 500, 600, null, null, true, now.AddSeconds(-3));
        var raw = string.Join("\n", new[]
        {
            CursorFeed.FormatLine(older), CursorFeed.FormatLine(newest), CursorFeed.FormatLine(middle),
        });

        var live = CursorFeed.ParseLiveLines(raw, now);
        Assert(live.Count == 3, $"all three live cursors are parsed, got {live.Count}");

        var activeIndex = CursorOverlaySelection.SelectActiveIndex(live);
        Assert(activeIndex == 1, $"the freshest cursor is active, got index {activeIndex}");
        Assert(live[activeIndex].Color == AgentCursorColors.Lead, "the active cursor keeps the agent color");

        var passive = CursorOverlaySelection.Passive(live, activeIndex);
        Assert(passive.Count == 2, $"the other agents stay visible as passive arrows, got {passive.Count}");
        Assert(passive.All(line => line.Color != AgentCursorColors.Lead),
            "the active agent is not drawn twice");
        Assert(passive.Any(line => line.X == 10 && line.Y == 20), "passive arrows keep their last event coordinates");

        Assert(CursorOverlaySelection.SelectActiveIndex(Array.Empty<CursorLine>()) == -1,
            "no live cursors means no active agent");
        Assert(CursorOverlaySelection.SelectActiveIndex(live, legacyAt: now) == 1,
            "legacy lines without At fall back to the file time and still pick the newest");

        var legacyLive = CursorFeed.ParseLiveLines("#5FD7AF|1|2|backend|1", now, legacyAt: now);
        Assert(legacyLive.Count == 1 && CursorOverlaySelection.SelectActiveIndex(legacyLive, now) == 0,
            "a single legacy cursor becomes active");
        return Task.CompletedTask;
    }

    // Сверяем утверждённую форму; остриё остаётся в точке указателя.
    private static Task GeometryAsync()
    {
        var width = CursorOverlayGeometry.ActiveWidth;
        var height = CursorOverlayGeometry.ActiveHeight;
        Assert(Math.Abs(width - 21.6f) < 0.01f, $"the active feather is 21.6 px wide, got {width}");
        Assert(Math.Abs(height - 22.56f) < 0.01f, $"the active feather is 22.56 px tall, got {height}");
        Assert(CursorOverlayGeometry.PassiveWidth < width && CursorOverlayGeometry.PassiveHeight < height,
            "passive agents are drawn smaller than the real cursor");
        Assert(Math.Abs(CursorOverlayGeometry.PassiveScale / CursorOverlayGeometry.ActiveScale - 0.62f / 0.82f) < 0.001f,
            "the passive pointer keeps its relative size");
        Assert(CursorOverlayGeometry.ActiveOutlineWidth == 1.68f
               && CursorOverlayGeometry.PassiveOutlineWidth < CursorOverlayGeometry.ActiveOutlineWidth,
            "thin white rim scales with the pointer size");
        Assert(CursorOverlayGeometry.ArrowPoints.SequenceEqual(new (float X, float Y)[]
            { (0f, 0f), (22.5f, 12f), (12.5f, 14.5f), (8f, 23.5f) }),
            "exact approved feather vertices; the first vertex is the hotspot");

        Assert(CursorOverlayGeometry.FastTickMs is >= 30 and <= 40,
            $"the real-mouse timer is 30-40 ms, got {CursorOverlayGeometry.FastTickMs}");
        Assert(CursorOverlayGeometry.SlowTickMs == 150, "file polling stays slow");
        Assert(CursorOverlayGeometry.EaseFactor is > 0 and < 1, "the drawn arrow eases toward the real pointer");
        Assert(CursorOverlayGeometry.SystemCursorIds.Contains(32512),
            "the standard arrow cursor (OCR_NORMAL) is among the hidden system cursors");
        Assert(CursorOverlayGeometry.SystemCursorIds.Length >= 10,
            "text/wait/size/hand cursors are hidden too, so no white cursor stays visible");
        return Task.CompletedTask;
    }

    // CURSOR_REAL: главный скрипт — подмена невидимым курором, слежение за настоящей мышью на 33 мс,
    // восстановление по TTL/закрытию формы и защитные механизмы (mutex, маркер, watchdog, ProcessExit).
    private static Task RealCursorScriptAsync()
    {
        var script = CursorOverlay.Script;

        // Подмена системного курсора невидимым и восстановление.
        Assert(script.Contains("SetSystemCursor", StringComparison.Ordinal),
            "the overlay replaces the system cursor via SetSystemCursor");
        Assert(script.Contains("CreateCursor", StringComparison.Ordinal)
               && script.Contains("CopyIcon", StringComparison.Ordinal)
               && script.Contains("LoadCursor", StringComparison.Ordinal),
            "an invisible cursor is created and the original handles are saved");
        Assert(script.Contains("$andPlane[$i] = 255", StringComparison.Ordinal),
            "the invisible cursor has a fully transparent AND mask");
        Assert(script.Contains("SystemParametersInfo", StringComparison.Ordinal)
               && script.Contains("0x0057", StringComparison.Ordinal),
            "SPI_SETCURSORS (0x0057) is the last-resort restore");

        // Слежение за реальной мышью и плавность.
        Assert(script.Contains("[System.Windows.Forms.Cursor]::Position", StringComparison.Ordinal),
            "the overlay polls the real mouse position");
        Assert(script.Contains("$script:originX", StringComparison.Ordinal),
            "real mouse coordinates are converted to the overlay's virtual-screen client space");
        Assert(script.Contains("# DPI_AWARE", StringComparison.Ordinal)
               && script.Contains("$script:dpiScale", StringComparison.Ordinal),
            "the overlay is per-monitor DPI-aware and scales the arrow so it does not look tiny on 4K");
        Assert(script.Contains("$script:rapidMs = 33", StringComparison.Ordinal),
            "the real-mouse timer ticks every 33 ms");
        Assert(script.Contains("$script:refreshMs = 150", StringComparison.Ordinal),
            "file/color polling stays on the old 150 ms tick");
        Assert(script.Contains("$script:fastTimer.Start()", StringComparison.Ordinal)
               && script.Contains("$script:fastTimer.Stop()", StringComparison.Ordinal),
            "the fast timer runs only while a live cursor exists (no busy CPU)");
        Assert(script.Contains("$script:ease = 0.6", StringComparison.Ordinal)
               && script.Contains("$script:snapDistance = 2", StringComparison.Ordinal),
            "the drawn arrow eases toward the real pointer and snaps when close");

        // Геометрия/подпись из C#-констант (те же числа, что проверяет GeometryAsync).
        Assert(script.Contains("$script:activeScale = 0.96", StringComparison.Ordinal)
               && script.Contains("$script:passiveScale = " + CursorOverlayGeometry.PsFloat(CursorOverlayGeometry.PassiveScale), StringComparison.Ordinal),
            "the script uses the approved active scale and the smaller passive one");
        Assert(script.Contains("System.Drawing.PointF]::new(0, 0)", StringComparison.Ordinal),
            "the arrow tip is the first polygon point (exact hotspot)");
        Assert(!script.Contains("labelFont") && !script.Contains("MeasureString"), "no cursor caption");
        Assert(script.Contains("$script:activeRectW = 208", StringComparison.Ordinal),
            "only a small region is invalidated on each fast tick");

        // Жизненный цикл скрытия/восстановления.
        Assert(script.Contains("CONEXY_CURSOR_MARKER", StringComparison.Ordinal)
               && script.Contains("CONEXY_CURSOR_HEARTBEAT", StringComparison.Ordinal)
               && script.Contains("CONEXY_CURSOR_WATCHDOG", StringComparison.Ordinal),
            "marker/heartbeat/watchdog paths come from the client");
        Assert(script.Contains("Local\\ConexyAI.CursorOverlay.Hide", StringComparison.Ordinal),
            "a named mutex prevents two overlays from hiding the cursor at once");
        Assert(script.Contains("Test-StaleMarker", StringComparison.Ordinal)
               && script.Contains("Get-OtherOverlayHides", StringComparison.Ordinal),
            "the overlay handles staled/foreign hide markers");
        Assert(script.Contains("Remove-HiddenMarker", StringComparison.Ordinal)
               && script.Contains("Update-Heartbeat", StringComparison.Ordinal)
               && script.Contains("Start-Watchdog", StringComparison.Ordinal),
            "restoring removes the marker; the watchdog gets a heartbeat");
        Assert(script.Contains("$script:hideRetryAt", StringComparison.Ordinal),
            "a failed cursor swap is backed off instead of retried every 150 ms");
        Assert(script.Contains("# WATCHDOG_RESTART", StringComparison.Ordinal),
            "the watchdog is re-armed for the next computer-use session after a restore");
        Assert(script.Contains("[CxGuard]::Install", StringComparison.Ordinal),
            "the embedded C# ProcessExit guard is installed inside the overlay");
        Assert(script.Contains("CONEXY_CURSOR_PARENT_PID", StringComparison.Ordinal)
               && script.Contains("# PARENT_GUARD", StringComparison.Ordinal),
            "the overlay restores the cursor and exits when the parent client dies");
        Assert(script.Contains("Add_FormClosing", StringComparison.Ordinal)
               && script.Contains("Application]::Run", StringComparison.Ordinal)
               && script.Contains("Restore-SystemCursors", StringComparison.Ordinal),
            "form closing and the application loop always restore the system cursors");
        Assert(script.Contains("Get-OtherOverlayHides", StringComparison.Ordinal)
               && script.Contains("if ($live.Count -gt 0)", StringComparison.Ordinal),
            "hiding happens only while live cursor entries exist");

        // Оверлей остаётся click-through/topmost и не крадёт фокус.
        Assert(script.Contains("0x20 -bor 0x80000", StringComparison.Ordinal),
            "WS_EX_TRANSPARENT/WS_EX_LAYERED keep the overlay click-through");

        Assert(!script.Contains("__", StringComparison.Ordinal),
            "every placeholder was replaced by the C# builder (no template tokens leak)");
        Assert(!script.Contains("$script:scale = 1.15", StringComparison.Ordinal),
            "the old oversized 21x32 arrow is gone");
        return Task.CompletedTask;
    }

    private static Task WatchdogScriptAsync()
    {
        var script = CursorOverlay.WatchdogScript;

        Assert(script.Contains("param(", StringComparison.Ordinal)
               && script.Contains("$OverlayPid", StringComparison.Ordinal)
               && script.Contains("$StaleMs", StringComparison.Ordinal),
            "the watchdog takes the overlay pid and the heartbeat timeout");
        Assert(script.Contains("Start-Sleep -Milliseconds 500", StringComparison.Ordinal),
            "the watchdog polls cheaply, not in a busy loop");
        Assert(script.Contains("[System.IO.File]::Exists($Marker)", StringComparison.Ordinal),
            "no hide marker means the cursor is restored and the watchdog can exit");
        Assert(script.Contains("GetProcessById($OverlayPid)", StringComparison.Ordinal)
               && script.Contains("ReadAllText($Heartbeat)", StringComparison.Ordinal),
            "the watchdog notices a dead overlay or a stale heartbeat");
        Assert(script.Contains("SystemParametersInfo(0x0057", StringComparison.Ordinal),
            "the watchdog restores the cursor scheme as the last resort");
        Assert(!script.Contains("__", StringComparison.Ordinal),
            "the watchdog interop placeholder is replaced");
        return Task.CompletedTask;
    }

    // CURSOR_REAL: маркер скрытия — «кто скрыл курсор». Свой оверлей восстанавливает; чужой живой — нет;
    // маркер мёртвого владельца — восстанавливаем (иначе белый курсор остался бы скрытым навсегда).
    private static Task HideMarkerAsync()
    {
        var previousHome = Environment.GetEnvironmentVariable("CONEXY_HOME");
        var home = Path.Combine(Path.GetTempPath(), "conexy-cursor-hide-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(home);
        try
        {
            Environment.SetEnvironmentVariable("CONEXY_HOME", home);

            Assert(CursorOverlayNative.HiddenMarkerPath.StartsWith(home, StringComparison.OrdinalIgnoreCase),
                "the hide marker lives in the client config dir (CONEXY_HOME)");
            Assert(!CursorOverlayNative.TryReadMarker(out _, out _), "no marker before the cursor is hidden");

            var at = DateTimeOffset.FromUnixTimeMilliseconds(1_790_000_000_123).UtcDateTime;
            File.WriteAllText(CursorOverlayNative.HiddenMarkerPath, $"1234|{new DateTimeOffset(at).ToUnixTimeMilliseconds()}");
            Assert(CursorOverlayNative.TryReadMarker(out var pid, out var parsedAt),
                "the marker written as pid|epochMs parses");
            Assert(pid == 1234, $"the marker records the owner pid, got {pid}");
            Assert(parsedAt == at, $"the marker keeps the hide time, got {parsedAt:o}");

            File.WriteAllText(CursorOverlayNative.HiddenMarkerPath, "not-a-pid|garbage");
            Assert(!CursorOverlayNative.TryReadMarker(out _, out _),
                "a corrupt marker is ignored instead of hiding the cursor forever");

            File.Delete(CursorOverlayNative.HiddenMarkerPath);
            Assert(!CursorOverlayNative.TryReadMarker(out _, out _), "a deleted marker means no hide");

            // Truth table without touching the real cursor: the SPI call is injected via isAlive.
            static bool OurAndForeignAlive(int pid) => pid is 111 or 222;
            Assert(CursorOverlayNative.ShouldRestore(111, 111, OurAndForeignAlive),
                "our own overlay restores the cursor it hid");
            Assert(!CursorOverlayNative.ShouldRestore(222, 111, OurAndForeignAlive),
                "a live foreign overlay (daemon) keeps ownership of its hide");
            Assert(CursorOverlayNative.ShouldRestore(333, 111, OurAndForeignAlive),
                "a dead foreign owner's marker is recovered");
            Assert(CursorOverlayNative.ShouldRestore(333, null, OurAndForeignAlive),
                "a stale marker from a crashed overlay is restored on start");
            Assert(!CursorOverlayNative.ShouldRestore(111, null, OurAndForeignAlive),
                "a live owner is not overridden when the overlay only starts/stops");

            Assert(!CursorOverlayNative.RestoreIfHidden(expectedPid: null),
                "without a marker nothing is restored and no system call is made");
        }
        finally
        {
            Environment.SetEnvironmentVariable("CONEXY_HOME", previousHome);
            try { Directory.Delete(home, recursive: true); }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException) { }
        }

        return Task.CompletedTask;
    }

    // Встроенный в оверлей C# компилируется Add-Type: здесь проверяем, что нужные P/Invoke и
    // аварийный ProcessExit-обработчик объявлены (сам Add-Type-компилят проверен отдельно).
    private static Task InteropSourceAsync()
    {
        var interop = CursorOverlayNative.InteropSource;

        Assert(interop.Contains("SetSystemCursor", StringComparison.Ordinal)
               && interop.Contains("CreateCursor", StringComparison.Ordinal)
               && interop.Contains("CopyIcon", StringComparison.Ordinal)
               && interop.Contains("LoadCursor", StringComparison.Ordinal)
               && interop.Contains("DestroyCursor", StringComparison.Ordinal),
            "interop declares everything needed to swap the system cursor for an invisible one");
        Assert(interop.Contains("SystemParametersInfo", StringComparison.Ordinal)
               && interop.Contains("0x0057", StringComparison.Ordinal),
            "interop can reload the cursor scheme from the registry as a last resort");
        Assert(interop.Contains("ProcessExit", StringComparison.Ordinal)
               && interop.Contains("CancelKeyPress", StringComparison.Ordinal)
               && interop.Contains("RestoreIfOwner", StringComparison.Ordinal),
            "the emergency CxGuard restores only the cursor this overlay hid");
        Assert(interop.Contains("SetProcessDpiAwarenessContext", StringComparison.Ordinal)
               && interop.Contains("SetProcessDPIAware", StringComparison.Ordinal),
            "interop can switch the PowerShell overlay to per-monitor DPI awareness");
        Assert(interop.Contains("byte[] pvANDPlane", StringComparison.Ordinal),
            "the invisible cursor mask planes are marshaled explicitly");

        Assert(CursorOverlayNative.WatchdogInteropSource.Contains("SystemParametersInfo", StringComparison.Ordinal),
            "the watchdog interop can restore the cursor scheme");
        Assert(CursorOverlayNative.HiddenMarkerFile == "cursor-hidden.marker"
               && CursorOverlayNative.HeartbeatFile == "cursor-overlay.heartbeat",
            "marker/heartbeat file names are stable");
        return Task.CompletedTask;
    }
}
