using System.Diagnostics;
using System.Globalization;
using System.Text;

namespace ConexyAI.Desktop;

// AGENT_CURSOR: добавлено 2026-11-19 — оверлей с разноцветными курсорами агентов поверх рабочего стола.
// Оверлей запускается при управлении ПК и читает свежие события из
// %APPDATA%\ConexyAI\cursors.txt (его пишет CursorFeed). Своя мышь у пользователя одна, поэтому оверлей —
// единственный способ видеть, что по экрану работают несколько агентов и кто именно где.
// CURSOR_ARROW: добавлено 2026-11-30 — курсор рисуется стрелкой-указателем (остриё ровно в точке агента),
// залитой цветом агента с толстым почти чёрным контуром; рядом компактная подпись.
// CURSOR_REAL: добавлено 2026-12-02 — оверлей больше не декорация. Пока в cursors.txt есть свежие строки
// (computer use идёт), скрипт подменяет ВСЕ системные курсоры невидимым через SetSystemCursor и рисует
// стрелку АКТИВНОГО агента (самая свежая метка At) в реальной позиции мыши, опрашивая её каждые ~33 мс
// и плавно подтягивая рисунок к ней. Остальные живые агенты — мельче и приглушённо на своих последних
// координатах. Когда живых строк не осталось (TTL/конец задачи), курсоры возвращаются немедленно.
// Подмена и восстановление: маркер cursor-hidden.marker (pid|ms) + named mutex Local\ConexyAI.CursorOverlay.Hide
// (два оверлея — демон и клиент — не подменяют курсор одновременно), watchdog-процесс с heartbeat и
// C#-обработчик ProcessExit внутри оверлея; родительский клиент дополнительно возвращает SPI_SETCURSORS
// после остановки оверлея.
public static class CursorOverlay
{
    private static Process? _process;
    private static bool _exitHookInstalled;
    private static readonly object Sync = new();

    internal const string ScriptFileName = "cursor-overlay.ps1";
    internal const string WatchdogFileName = "cursor-overlay-watchdog.ps1";

    internal static string ScriptPath => Path.Combine(ProjectStore.ConfigDir, ScriptFileName);
    internal static string WatchdogPath => Path.Combine(ProjectStore.ConfigDir, WatchdogFileName);

    /// <summary>При запуске клиента восстанавливаем курсор после аварии. Рендерер запускается лениво.</summary>
    public static void Start()
    {
        if (!OperatingSystem.IsWindows())
            return;

        lock (Sync)
        {
            try
            {
                // STALE_HIDE: прошлый оверлей мог упасть, оставив системный курсор скрытым, — вернём его.
                // Чужой живой оверлей (старый демон) маркером защищён: его не трогаем.
                CursorOverlayNative.RestoreIfHidden(expectedPid: null);
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException
                                       or System.ComponentModel.Win32Exception or InvalidOperationException)
            {
            }
        }
    }

    /// <summary>Запускает оверлей один раз; ошибки не мешают работе клиента.</summary>
    internal static void EnsureRunning()
    {
        if (!OperatingSystem.IsWindows())
            return;

        lock (Sync)
        {
            if (_process is { HasExited: false })
                return;

            _process?.Dispose();
            _process = null;
            try
            {
                // CONEXY_HOME: оверлей живёт рядом с настройками клиента (портативная установка/тесты).
                var directory = ProjectStore.ConfigDir;
                Directory.CreateDirectory(directory);
                // UTF-8 с BOM: Windows PowerShell 5.1 читает .ps1 без BOM как ANSI и калечит кириллицу.
                // CRLF — Windows PowerShell 5.1 надёжнее разбирает here-string'и в скриптах с CRLF.
                File.WriteAllText(ScriptPath, Script.ReplaceLineEndings("\r\n"), new UTF8Encoding(true));
                File.WriteAllText(WatchdogPath, WatchdogScript.ReplaceLineEndings("\r\n"), new UTF8Encoding(true));

                // STALE_HIDE: прошлый оверлей мог упасть, оставив системный курсор скрытым, — вернём его
                // до запуска нового. Чужой живой оверлей (демон) маркером защищён: его не трогаем.
                CursorOverlayNative.RestoreIfHidden(expectedPid: null);

                var startInfo = new ProcessStartInfo
                {
                    FileName = Path.Combine(Environment.SystemDirectory, @"WindowsPowerShell\v1.0\powershell.exe"),
                    Arguments = $"-NoLogo -NoProfile -ExecutionPolicy Bypass -WindowStyle Hidden -File \"{ScriptPath}\"",
                    UseShellExecute = false,
                    CreateNoWindow = true,
                    WindowStyle = ProcessWindowStyle.Hidden,
                };
                // Скрипт читает файл курсоров по этому пути, а не по жёстко прописанному %APPDATA%.
                startInfo.Environment["CONEXY_CURSORS"] = Tools.CursorFeed.FilePath;
                // CURSOR_TTL: то же окно жизни, что и в CursorFeed, чтобы C# и оверлей не расходились.
                startInfo.Environment["CONEXY_CURSOR_TTL_MS"] =
                    Tools.CursorFeed.DefaultTtlMs.ToString(CultureInfo.InvariantCulture);
                // CURSOR_REAL: маркер «курсор скрыт», heartbeat для watchdog и путь к самому watchdog.
                startInfo.Environment["CONEXY_CURSOR_MARKER"] = CursorOverlayNative.HiddenMarkerPath;
                startInfo.Environment["CONEXY_CURSOR_HEARTBEAT"] = CursorOverlayNative.HeartbeatPath;
                startInfo.Environment["CONEXY_CURSOR_WATCHDOG"] = WatchdogPath;
                // PARENT_GUARD: если клиент убьют, его ProcessExit не сработает — оверлей сам заметит,
                // что родитель исчез, вернёт курсоры и выйдет.
                startInfo.Environment["CONEXY_CURSOR_PARENT_PID"] = Environment.ProcessId.ToString(CultureInfo.InvariantCulture);

                var process = Process.Start(startInfo);
                _process = process;
                if (process is not null)
                {
                    try
                    {
                        // CURSOR_RESTORE: если оверлей умер, пока курсоры были скрыты, возвращаем их сразу.
                        var overlayPid = process.Id;
                        process.EnableRaisingEvents = true;
                        process.Exited += (_, _) =>
                        {
                            try
                            {
                                CursorOverlayNative.RestoreIfHidden(overlayPid);
                            }
                            catch (Exception ex) when (ex is InvalidOperationException or ObjectDisposedException)
                            {
                            }
                        };
                    }
                    catch (Exception ex) when (ex is InvalidOperationException or ObjectDisposedException)
                    {
                        // Оверлей уже завершился / процесс отсоединён — восстановим маркером позже.
                    }
                }

                if (!_exitHookInstalled)
                {
                    _exitHookInstalled = true;
                    AppDomain.CurrentDomain.ProcessExit += (_, _) => Stop();
                }
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException
                                       or System.ComponentModel.Win32Exception or InvalidOperationException)
            {
                _process = null;
            }
        }
    }

    public static void Stop()
    {
        Process? process;
        lock (Sync)
        {
            process = _process;
            _process = null;
        }

        if (process is null)
        {
            // Оверлей в этом процессе не запускался: чужие маркеры не трогаем.
            return;
        }

        int? overlayPid = null;
        try
        {
            overlayPid = process.Id;
        }
        catch (Exception ex) when (ex is InvalidOperationException)
        {
            // Процесс уже отсоединён — восстановим по маркеру.
        }

        try
        {
            if (!process.HasExited)
            {
                // Убиваем дерево (оверлей + watchdog): восстановление делает родитель ниже.
                process.Kill(entireProcessTree: true);
            }
        }
        catch (Exception ex) when (ex is InvalidOperationException or System.ComponentModel.Win32Exception or NotSupportedException)
        {
            // Процесс уже завершился.
        }

        try
        {
            process.WaitForExit(500);
        }
        catch (Exception ex) when (ex is InvalidOperationException)
        {
        }

        try
        {
            process.Dispose();
        }
        catch (Exception ex) when (ex is InvalidOperationException)
        {
        }

        // CURSOR_RESTORE: последний рубеж — SPI_SETCURSORS вернёт курсорную схему из реестра.
        CursorOverlayNative.RestoreIfHidden(overlayPid);
    }

    // ---------------------------------------------------------------------------------------------------
    // Основной скрипт оверлея. __PLACEHOLDER__ подставляются из CursorOverlayGeometry/CursorOverlayNative,
    // чтобы тесты проверяли числа в одном месте, а не искали их по тексту PowerShell.
    // ВАЖНО: шаблоны объявлены раньше готовых Script/WatchdogScript — статические поля инициализируются
    // в порядке объявления, и BuildScript() должен видеть инициализированный RawScript.
    // ---------------------------------------------------------------------------------------------------
    private static readonly string RawScript =
        """
        $ErrorActionPreference = 'SilentlyContinue'
        $ProgressPreference = 'SilentlyContinue'
        Add-Type -AssemblyName System.Windows.Forms
        Add-Type -AssemblyName System.Drawing
        # CURSOR_REAL: P/Invoke для подмены системных курсоров невидимым и аварийного восстановления схемы.
        Add-Type -TypeDefinition @'
        __INTEROP__
        '@

        # DPI_AWARE: Desktop снимает экран и двигает мышь в физических пикселях (per-monitor v2). PowerShell
        # по умолчанию DPI-unaware — на масштабе 125–200% координаты мыши и виртуального экрана разъезжались бы.
        # Включаем per-monitor v2 ДО создания окна; старые Windows — SetProcessDPIAware.
        $dpiOk = $false
        try { $dpiOk = [CxWin]::SetProcessDpiAwarenessContext([IntPtr](-4)) } catch { $dpiOk = $false }
        if (-not $dpiOk) {
            try { [void][CxWin]::SetProcessDPIAware() } catch { }
        }

        $script:path = $env:CONEXY_CURSORS
        if (-not $script:path) { $script:path = Join-Path $env:APPDATA 'ConexyAI\cursors.txt' }
        $script:markerPath = $env:CONEXY_CURSOR_MARKER
        if (-not $script:markerPath) { $script:markerPath = Join-Path (Split-Path -Parent $script:path) 'cursor-hidden.marker' }
        $script:heartbeatPath = $env:CONEXY_CURSOR_HEARTBEAT
        if (-not $script:heartbeatPath) { $script:heartbeatPath = Join-Path (Split-Path -Parent $script:path) 'cursor-overlay.heartbeat' }
        $script:watchdogPath = $env:CONEXY_CURSOR_WATCHDOG
        # PARENT_GUARD: pid клиента, запустившего оверлей. Пока он жив, оверлей работает; исчез — выходим.
        $script:parentPid = 0
        $parentText = $env:CONEXY_CURSOR_PARENT_PID
        if ($parentText) {
            $parsedParent = 0
            if ([int]::TryParse($parentText, [ref]$parsedParent) -and $parsedParent -gt 0) { $script:parentPid = $parsedParent }
        }

        # CURSOR_TTL: сколько курсор живёт после последнего обновления; CursorFeed ставит ту же величину.
        $script:ttlMs = 20000
        $ttlText = $env:CONEXY_CURSOR_TTL_MS
        if ($ttlText) {
            $parsedTtl = 0
            if ([int]::TryParse($ttlText, [ref]$parsedTtl) -and $parsedTtl -gt 0) { $script:ttlMs = $parsedTtl }
        }

        # CURSOR_REAL: медленный тик читает файл/цвета/живость; быстрый — настоящую позицию мыши.
        $script:rapidMs = __FAST_TICK_MS__
        $script:refreshMs = __SLOW_TICK_MS__
        $script:heartbeatMs = __HEARTBEAT_MS__
        $script:staleMs = __STALE_MS__
        $script:ease = __EASE__
        $script:snapDistance = __SNAP_DISTANCE__
        $script:dimNoEffect = 0.55
        $script:dimPassive = 0.8
        $script:shadowOffsetActive = 2.0
        $script:shadowOffsetPassive = 1.0
        $script:activeRectW = __ACTIVE_RECT_W__
        $script:activeRectH = __ACTIVE_RECT_H__

        # SILHOUETTE: остриё (0,0) — hotspot точно в точке указателя; тело вниз/вправо, как у системной стрелки.
        $script:arrow = @(
        __ARROW_POINTS__
        )
        $script:activeScale = __ACTIVE_SCALE__
        $script:passiveScale = __PASSIVE_SCALE__
        $script:outline = [System.Drawing.ColorTranslator]::FromHtml('#101010')
        # Тень непрозрачная: на окне с TransparencyKey полупрозрачные пиксели дают цветную кайму.
        $script:shadow = [System.Drawing.Color]::FromArgb(255, 30, 30, 30)
        $script:pill = [System.Drawing.Color]::FromArgb(255, 14, 14, 14)
        $script:outlineWidth = __OUTLINE_WIDTH__
        $script:passiveOutlineWidth = __PASSIVE_OUTLINE_WIDTH__
        $script:labelFontActive = New-Object System.Drawing.Font('Segoe UI', __ACTIVE_FONT__, [System.Drawing.FontStyle]::Bold)
        $script:labelFontPassive = New-Object System.Drawing.Font('Segoe UI', __PASSIVE_FONT__, [System.Drawing.FontStyle]::Bold)
        $script:labelPadX = __LABEL_PAD_X__
        $script:labelPadY = __LABEL_PAD_Y__
        $script:labelTextX = __LABEL_TEXT_X__
        $script:labelTextY = __LABEL_TEXT_Y__
        $script:activeLabelX = __ACTIVE_LABEL_X__
        $script:activeLabelY = __ACTIVE_LABEL_Y__
        $script:passiveLabelX = __PASSIVE_LABEL_X__
        $script:passiveLabelY = __PASSIVE_LABEL_Y__
        $script:labelStepY = __LABEL_STEP_Y__
        $script:labelBorderWidth = __LABEL_BORDER__
        # OCR_*: все системные курсоры подменяются невидимым, чтобы видимой осталась только наша стрелка.
        $script:ocrIds = @(__OCR_IDS__)
        $script:brushCache = @{}
        $script:penCache = @{}

        # WinForms активирует обычную Form при первом Show даже с WS_EX_NOACTIVATE.
        # Создаём окно с нужными стилями сразу, в том числе при пересоздании HWND.
        Add-Type -ReferencedAssemblies System.Windows.Forms,System.Drawing -TypeDefinition @'
        public sealed class ConexyPointerWindow : System.Windows.Forms.Form
        {
            protected override bool ShowWithoutActivation { get { return true; } }
            protected override System.Windows.Forms.CreateParams CreateParams
            {
                get
                {
                    var p = base.CreateParams;
                    p.ExStyle |= 0x20 | 0x80000 | 0x80 | 0x08000000;
                    return p;
                }
            }
        }
        '@
        $script:form = New-Object ConexyPointerWindow
        if ($null -eq $script:form) { exit 1 }
        $script:form.FormBorderStyle = 'None'
        $script:form.ShowInTaskbar = $false
        $script:form.TopMost = $true
        $script:form.StartPosition = 'Manual'
        # Цвет-ключ почти чёрный, а не Fuchsia: сглаженные края стрелки выглядят тёмной каймой, а не розовой.
        $key = [System.Drawing.Color]::FromArgb(1, 2, 3)
        $script:form.BackColor = $key
        $script:form.TransparencyKey = $key
        $script:form.Bounds = [System.Windows.Forms.SystemInformation]::VirtualScreen
        $null = $script:form.Handle
        $ex = [CxWin]::GetWindowLong($script:form.Handle, -20)
        # WS_EX_TRANSPARENT | WS_EX_LAYERED | WS_EX_TOOLWINDOW | WS_EX_NOACTIVATE:
        # клики проходят сквозь оверлей, фокус не крадётся, окна в Alt-Tab нет.
        [CxWin]::SetWindowLong($script:form.Handle, -20, $ex -bor 0x20 -bor 0x80000 -bor 0x80 -bor 0x08000000) | Out-Null
        # CLIENT_ORIGIN: клиент (0,0) окна == начало виртуального экрана. Cursor.Position и системные
        # координаты — экранные, поэтому для настоящей мыши вычитаем начало (важно на мониторе слева/сверху,
        # где VirtualScreen.X/Y отрицательные).
        $script:originX = [int]$script:form.Bounds.X
        $script:originY = [int]$script:form.Bounds.Y
        # DPI_SCALE: на 125–200% стрелка и подпись должны оставаться того же визуального размера
        # (15 px на 4K-экране выглядели бы точкой). Шрифт в пунктах GDI+ масштабирует сам, поэтому
        # здесь масштабируем геометрию/отступы.
        $script:dpiScale = 1.0
        try {
            $formGraphics = [System.Drawing.Graphics]::FromHwnd($script:form.Handle)
            $script:dpiScale = [double]$formGraphics.DpiX / 96.0
            $formGraphics.Dispose()
        } catch { $script:dpiScale = 1.0 }
        if ($script:dpiScale -le 0) { $script:dpiScale = 1.0 }

        # CURSOR_LAST_RESORT: если скрипт завершится аварийно, C#-обработчик ProcessExit вернёт схему курсоров.
        try { [CxGuard]::Install($script:markerPath, $PID) } catch { }

        $script:fileStamp = $null
        $script:lines = @()
        $script:live = @()
        $script:active = $null
        $script:others = @()
        $script:activeKey = ''
        $script:sig = $null
        $script:legacyAt = $null
        $script:hasDrawPos = $false
        $script:drawX = 0.0
        $script:drawY = 0.0
        $script:lastHeartbeat = [long]0
        $script:hidden = $false
        $script:origCursors = @{}
        $script:forceSpiRestore = $false
        # HIDE_BACKOFF: если подмена курсора не удалась (права/не тот десктоп), не долбим систему каждые 150 мс.
        $script:hideRetryAt = [DateTime]::MinValue
        $script:hideMutex = $null
        $script:ownsHideMutex = $false
        $script:watchdogStarted = $false
        $script:paintedTips = @()
        $script:parentGone = $false
        $script:lastParentCheckMs = [long]0

        function Get-DimColor {
            param([System.Drawing.Color]$Color, [double]$Factor)
            return [System.Drawing.Color]::FromArgb(255, [int]($Color.R * $Factor), [int]($Color.G * $Factor), [int]($Color.B * $Factor))
        }

        function Get-CachedBrush {
            param([string]$Key, [System.Drawing.Color]$Color)
            $existing = $script:brushCache[$Key]
            if ($null -ne $existing) { return $existing }
            $created = New-Object System.Drawing.SolidBrush($Color)
            $script:brushCache[$Key] = $created
            return $created
        }

        function Get-CachedPen {
            param([string]$Key, [System.Drawing.Color]$Color, [float]$Width, [bool]$Dashed)
            $existing = $script:penCache[$Key]
            if ($null -ne $existing) { return $existing }
            $created = New-Object System.Drawing.Pen($Color, $Width)
            $created.LineJoin = [System.Drawing.Drawing2D.LineJoin]::Round
            if ($Dashed) { $created.DashStyle = [System.Drawing.Drawing2D.DashStyle]::Dash }
            $script:penCache[$Key] = $created
            return $created
        }

        function Write-HiddenMarker {
            try {
                $utcMs = [DateTimeOffset]::UtcNow.ToUnixTimeMilliseconds()
                [System.IO.File]::WriteAllText($script:markerPath, "$PID|$utcMs")
            } catch { }
        }

        function Remove-HiddenMarker {
            try {
                if ([System.IO.File]::Exists($script:markerPath)) { [System.IO.File]::Delete($script:markerPath) }
            } catch { }
        }

        function Update-Heartbeat {
            if (-not $script:hidden) { return }
            $utcMs = [DateTimeOffset]::UtcNow.ToUnixTimeMilliseconds()
            if (($utcMs - $script:lastHeartbeat) -lt $script:heartbeatMs) { return }
            $script:lastHeartbeat = $utcMs
            try { [System.IO.File]::WriteAllText($script:heartbeatPath, "$utcMs") } catch { }
        }

        function Test-StaleMarker {
            # Маркер есть, но его PID — не мы и уже не жив: прошлый оверлей упал, курсор мог остаться скрытым.
            if (-not [System.IO.File]::Exists($script:markerPath)) { return $false }
            $text = ''
            try { $text = [System.IO.File]::ReadAllText($script:markerPath) } catch { return $false }
            $parts = $text.Trim().Split('|')
            $owner = 0
            if ($parts.Length -lt 1 -or -not [int]::TryParse($parts[0], [ref]$owner)) { return $false }
            if ($owner -eq $PID) { return $false }
            try {
                $proc = [System.Diagnostics.Process]::GetProcessById($owner)
                if ($null -ne $proc -and -not $proc.HasExited) { return $false }
            } catch { }
            return $true
        }

        function Get-OtherOverlayHides {
            # Маркер принадлежит другому ЖИВОМУ оверлею: он скрыл курсор, нам нельзя его трогать.
            if (-not [System.IO.File]::Exists($script:markerPath)) { return $false }
            $text = ''
            try { $text = [System.IO.File]::ReadAllText($script:markerPath) } catch { return $false }
            $parts = $text.Trim().Split('|')
            $owner = 0
            if ($parts.Length -lt 1 -or -not [int]::TryParse($parts[0], [ref]$owner)) { return $false }
            if ($owner -eq $PID) { return $false }
            try {
                $proc = [System.Diagnostics.Process]::GetProcessById($owner)
                if ($null -ne $proc -and -not $proc.HasExited) { return $true }
            } catch { }
            return $false
        }

        function Enter-HideMutex {
            if ($script:ownsHideMutex) { return $true }
            if ($null -eq $script:hideMutex) {
                $script:hideMutex = New-Object System.Threading.Mutex($false, 'Local\ConexyAI.CursorOverlay.Hide')
            }
            $got = $false
            try {
                $got = $script:hideMutex.WaitOne(0)
            } catch [System.Threading.AbandonedMutexException] {
                $got = $true
            } catch {
                $got = $false
            }
            $script:ownsHideMutex = $got
            return $got
        }

        function Exit-HideMutex {
            if (-not $script:ownsHideMutex) { return }
            $script:ownsHideMutex = $false
            try { $script:hideMutex.ReleaseMutex() } catch { }
        }

        function Start-Watchdog {
            # WATCHDOG: отдельный powershell.exe вернёт курсорную схему, если этот процесс умрёт, не успев
            # восстановить курсоры (heartbeat перестанет обновляться или PID исчезнет).
            if ($script:watchdogStarted) { return }
            if (-not $script:watchdogPath) { return }
            if (-not [System.IO.File]::Exists($script:watchdogPath)) { return }
            $script:watchdogStarted = $true
            try {
                $psi = New-Object System.Diagnostics.ProcessStartInfo
                $psi.FileName = 'powershell.exe'
                $psi.Arguments = "-NoLogo -NoProfile -ExecutionPolicy Bypass -WindowStyle Hidden -File `"$($script:watchdogPath)`" -OverlayPid $PID -Marker `"$($script:markerPath)`" -Heartbeat `"$($script:heartbeatPath)`" -StaleMs $($script:staleMs)"
                $psi.UseShellExecute = $false
                $psi.CreateNoWindow = $true
                [void][System.Diagnostics.Process]::Start($psi)
            } catch {
                $script:watchdogStarted = $false
            }
        }

        function Hide-SystemCursors {
            if ($script:hidden) { return }
            if ([DateTime]::UtcNow -lt $script:hideRetryAt) { return }
            # HIDE_OWNER: пока другой оверлей скрывает курсор, не вмешиваемся; mutex — против гонки двух оверлеев.
            if (Get-OtherOverlayHides) { return }
            if (-not (Enter-HideMutex)) { return }
            if (Test-StaleMarker) {
                # Нормализуем схему перед сохранением «оригиналов», иначе сохраним невидимый курсор.
                [void][CxWin]::SystemParametersInfo(0x0057, 0, [IntPtr]::Zero, 2)
            }
            $script:origCursors = @{}
            $unsaved = 0
            foreach ($id in $script:ocrIds) {
                $current = [CxWin]::LoadCursor([IntPtr]::Zero, [IntPtr]$id)
                $saved = [IntPtr]::Zero
                if ($current -ne [IntPtr]::Zero) { $saved = [CxWin]::CopyIcon($current) }
                if ($saved -ne [IntPtr]::Zero) { $script:origCursors[$id] = $saved } else { $unsaved = $unsaved + 1 }
            }
            # Невидимый 32x32 монохромный курсор: AND-плоскость вся 1 (экран сохраняется), XOR вся 0.
            $andPlane = New-Object 'byte[]' 128
            for ($i = 0; $i -lt 128; $i++) { $andPlane[$i] = 255 }
            $xorPlane = New-Object 'byte[]' 128
            # MARKER_FIRST: маркер пишем ДО подмены курсоров. Если процесс убьют посреди цикла
            # SetSystemCursor, родитель/watchdog увидят маркер и вернут схему; иначе часть курсоров
            # осталась бы невидимой без всякого следа.
            $script:lastHeartbeat = [long]0
            Write-HiddenMarker
            # MARKER_REQUIRED: без маркера падение оверлея оставило бы курсор скрытым без всякого следа —
            # в таком случае лучше не скрывать системный курсор вовсе (останется только рисунок).
            if (-not [System.IO.File]::Exists($script:markerPath)) {
                $script:hideRetryAt = [DateTime]::UtcNow.AddSeconds(5)
                Exit-HideMutex
                return
            }
            $replaced = 0
            foreach ($id in $script:ocrIds) {
                $invisible = [CxWin]::CreateCursor([IntPtr]::Zero, 0, 0, 32, 32, $andPlane, $xorPlane)
                if ($invisible -eq [IntPtr]::Zero) { continue }
                # SetSystemCursor забирает владение хэндлом; при ошибке просто продолжаем.
                if ([CxWin]::SetSystemCursor($invisible, [int]$id)) { $replaced = $replaced + 1 }
            }
            if ($replaced -gt 0) {
                $script:hidden = $true
                # ORIGINAL_UNSAVED: не все оригиналы сохранили — такие вернём только схемой из реестра.
                $script:forceSpiRestore = ($unsaved -gt 0)
                Update-Heartbeat
                Start-Watchdog
            } else {
                # Подмена не удалась (нет прав/не тот десктоп): оставляем только рисунок, курсор не трогаем.
                Remove-HiddenMarker
                Exit-HideMutex
                $script:hideRetryAt = [DateTime]::UtcNow.AddSeconds(5)
            }
        }

        function Restore-SystemCursors {
            if (-not $script:hidden) { return }
            $script:hidden = $false
            $failed = $false
            foreach ($id in @($script:origCursors.Keys)) {
                $saved = $script:origCursors[$id]
                # SetSystemCursor уничтожает переданный хэндл, поэтому восстанавливаем копией.
                $copy = [CxWin]::CopyIcon($saved)
                if ($copy -ne [IntPtr]::Zero) {
                    if (-not [CxWin]::SetSystemCursor($copy, [int]$id)) { $failed = $true }
                } else {
                    $failed = $true
                }
                [void][CxWin]::DestroyCursor($saved)
            }
            $script:origCursors = @{}
            if ($failed -or $script:forceSpiRestore) {
                # LAST_RESORT: часть курсоров вернуть по сохранённым хэндлам не удалось/не сохранили —
                # перезагружаем курсорную схему из реестра (ту, что видит пользователь).
                [void][CxWin]::SystemParametersInfo(0x0057, 0, [IntPtr]::Zero, 2)
            }
            $script:forceSpiRestore = $false
            Remove-HiddenMarker
            Exit-HideMutex
            # WATCHDOG_RESTART: watchdog выходит, когда маркер исчезает; следующее скрытие запустит новый.
            $script:watchdogStarted = $false
        }

        # Рамки кэшируем: на быстрых тиках перерисовывается только область указателя.
        function New-RoundedPath {
            param([float]$X, [float]$Y, [float]$W, [float]$H, [float]$D)
            $path = [System.Drawing.Drawing2D.GraphicsPath]::new()
            $path.AddArc($X, $Y, $D, $D, 180, 90)
            $path.AddArc(($X + $W - $D), $Y, $D, $D, 270, 90)
            $path.AddArc(($X + $W - $D), ($Y + $H - $D), $D, $D, 0, 90)
            $path.AddArc($X, ($Y + $H - $D), $D, $D, 90, 90)
            $path.CloseFigure()
            return $path
        }

        $script:frames = @(foreach ($display in [System.Windows.Forms.Screen]::AllScreens) {
            $bounds = $display.Bounds
            $bounds.Offset(-$script:originX, -$script:originY)
            $stroke = [float][Math]::Max(2.0, 2.5 * $script:dpiScale)
            $inset = $stroke / 2
            $borderPath = New-RoundedPath ($bounds.X + $inset) ($bounds.Y + $inset) ($bounds.Width - $stroke) ($bounds.Height - $stroke) (24 * $script:dpiScale)
            $cyan = [System.Drawing.ColorTranslator]::FromHtml('#51D8FF')
            $rose = [System.Drawing.ColorTranslator]::FromHtml('#FF81B9')
            $violet = [System.Drawing.ColorTranslator]::FromHtml('#9277FF')
            $gradient = [System.Drawing.Drawing2D.LinearGradientBrush]::new($bounds, $cyan, $rose, [float]28)
            $blend = [System.Drawing.Drawing2D.ColorBlend]::new(3)
            $blend.Colors = [System.Drawing.Color[]]@($cyan, $violet, $rose)
            $blend.Positions = [single[]]@(0, 0.53, 1)
            $gradient.InterpolationColors = $blend
            [pscustomobject]@{ Path = $borderPath; Pen = [System.Drawing.Pen]::new($gradient, $stroke); Brush = $gradient; Bounds = $bounds }
        })

        function Draw-AgentCursor {
            param($G, $Cursor, [bool]$IsActive, [double]$TipX, [double]$TipY)
            $dpi = $script:dpiScale
            $scale = $script:passiveScale * $dpi
            $outlineWidth = $script:passiveOutlineWidth * $dpi
            $font = $script:labelFontPassive
            $labelOffsetX = $script:passiveLabelX * $dpi
            $labelOffsetY = $script:passiveLabelY * $dpi
            $shadowOffset = $script:shadowOffsetPassive * $dpi
            if ($IsActive) {
                $scale = $script:activeScale * $dpi
                $outlineWidth = $script:outlineWidth * $dpi
                $font = $script:labelFontActive
                $labelOffsetX = $script:activeLabelX * $dpi
                $labelOffsetY = $script:activeLabelY * $dpi
                $shadowOffset = $script:shadowOffsetActive * $dpi
            }
            $color = [System.Drawing.ColorTranslator]::FromHtml([string]$Cursor.Color)
            if ($color.IsEmpty) { $color = [System.Drawing.Color]::White }
            $count = $script:arrow.Count
            $points = New-Object 'System.Drawing.PointF[]' $count
            $shadowPoints = New-Object 'System.Drawing.PointF[]' $count
            for ($k = 0; $k -lt $count; $k++) {
                $px = [float]($TipX + $script:arrow[$k].X * $scale)
                $py = [float]($TipY + $script:arrow[$k].Y * $scale)
                $points[$k] = [System.Drawing.PointF]::new($px, $py)
                $shadowPoints[$k] = [System.Drawing.PointF]::new([float]($px + $shadowOffset), [float]($py + $shadowOffset))
            }
            # Тень под стрелкой — контраст на светлом фоне.
            $G.FillPolygon((Get-CachedBrush 'shadow' $script:shadow), $shadowPoints)
            # Changed=false (кадр не изменился): приглушённая заливка + пунктирный контур, форма та же.
            $fillColor = $color
            if (-not $Cursor.Changed) { $fillColor = Get-DimColor $color $script:dimNoEffect }
            if (-not $IsActive) { $fillColor = Get-DimColor $fillColor $script:dimPassive }
            $dashed = -not [bool]$Cursor.Changed
            $penKey = "outline|" + $outlineWidth + "|" + $dashed
            $G.FillPolygon((Get-CachedBrush ("fill|" + $fillColor.ToArgb()) $fillColor), $points)
            $G.DrawPolygon((Get-CachedPen $penKey $script:outline $outlineWidth $dashed), $points)

            # Компактная тёмная пилюля с цветом агента: несколько стрелок на экране различимы.
            $label = [string]$Cursor.Role
            if (-not $Cursor.Changed) { $label = $label + ' ·' }
            $textSize = $G.MeasureString($label, $font)
            $labelX = [float]($TipX + $labelOffsetX)
            $labelY = [float]($TipY + $labelOffsetY)
            # Агенты в одной точке: подписи разводим вниз, остриё стрелки оставляем точным.
            foreach ($tip in $script:paintedTips) {
                if ([math]::Abs($tip.X - $TipX) -lt 26 * $dpi -and [math]::Abs($tip.Y - $TipY) -lt 26 * $dpi) {
                    $labelY = [float]($labelY + $script:labelStepY * $dpi)
                }
            }
            $script:paintedTips += [System.Drawing.PointF]::new([float]$TipX, [float]$TipY)
            $rect = [System.Drawing.RectangleF]::new($labelX, $labelY, [float]($textSize.Width + $script:labelPadX * $dpi), [float]($textSize.Height + $script:labelPadY * $dpi))
            foreach ($frame in $script:frames) {
                $b = $frame.Bounds
                if (-not $b.Contains([int]$TipX, [int]$TipY)) { continue }
                if ($rect.Right -gt $b.Right - 6) { $labelX = [float]($TipX - $rect.Width - 9 * $dpi) }
                if ($rect.Bottom -gt $b.Bottom - 6) { $labelY = [float]($TipY - $rect.Height - 8 * $dpi) }
                break
            }
            $pillPath = New-RoundedPath $labelX $labelY $rect.Width $rect.Height $rect.Height
            try {
                $G.FillPath((Get-CachedBrush 'pill' $script:pill), $pillPath)
                $G.DrawPath((Get-CachedPen ("label|" + $color.ToArgb()) $color ($script:labelBorderWidth * $dpi) $false), $pillPath)
            } finally { $pillPath.Dispose() }
            $G.DrawString($label, $font, (Get-CachedBrush ("text|" + $color.ToArgb()) $color), [float]($labelX + $script:labelTextX * $dpi), [float]($labelY + $script:labelTextY * $dpi))
        }

        $script:refresh = {
            if ($script:parentGone) { return }
            # PARENT_GUARD: клиент мог быть убит (Task Manager/crash) — ProcessExit тогда не сработает,
            # поэтому раз в секунду проверяем родителя сами: курсоры возвращаем и выходим.
            if ($script:parentPid -gt 0) {
                $checkMs = [DateTimeOffset]::UtcNow.ToUnixTimeMilliseconds()
                if (($checkMs - $script:lastParentCheckMs) -ge 1000) {
                    $script:lastParentCheckMs = $checkMs
                    $parentAlive = $false
                    try {
                        $parentProc = [System.Diagnostics.Process]::GetProcessById($script:parentPid)
                        if ($null -ne $parentProc -and -not $parentProc.HasExited) { $parentAlive = $true }
                    } catch { $parentAlive = $false }
                    if (-not $parentAlive) {
                        $script:parentGone = $true
                        Restore-SystemCursors
                        try { $script:form.Close() } catch { }
                        return
                    }
                }
            }
            # Читаем файл только когда изменились время/размер — медленный тик остаётся почти бесплатным.
            $exists = [System.IO.File]::Exists($script:path)
            $fileStamp = ''
            $item = $null
            if ($exists) {
                $item = [System.IO.FileInfo]::new($script:path)
                $fileStamp = "$($item.LastWriteTimeUtc.Ticks)|$($item.Length)"
            }
            if ($fileStamp -ne $script:fileStamp) {
                $script:fileStamp = $fileStamp
                # Старый формат без метки времени: возраст — по времени изменения файла.
                $script:legacyAt = $null
                $raw = ''
                if ($exists) {
                    try {
                        $raw = [System.IO.File]::ReadAllText($script:path)
                    } catch {
                        # Файл занят другим процессом — попробуем на следующем тике.
                        $script:fileStamp = $null
                        return
                    }
                    $script:legacyAt = $item.LastWriteTimeUtc
                }
                $script:lines = @($raw -split "`r?`n" | ForEach-Object {
                    $line = $_.Trim()
                    if (-not $line) { return }
                    $parts = $line.Split('|')
                    if ($parts.Length -lt 5) { return }
                    if ($parts[0] -notmatch '^#[0-9A-Fa-f]{6}$') { return }
                    $x = 0
                    $y = 0
                    if (-not [int]::TryParse($parts[1], [ref]$x)) { return }
                    if (-not [int]::TryParse($parts[2], [ref]$y)) { return }
                    $at = $null
                    if ($parts.Length -ge 6) {
                        $atMs = [long]0
                        if ([long]::TryParse($parts[5], [ref]$atMs) -and $atMs -gt 0) {
                            $at = [DateTimeOffset]::FromUnixTimeMilliseconds($atMs).UtcDateTime
                        }
                    }
                    $role = 'agent'
                    if (-not [string]::IsNullOrWhiteSpace($parts[3])) { $role = $parts[3] }
                    [pscustomobject]@{
                        Color = $parts[0].ToUpperInvariant()
                        X = $x
                        Y = $y
                        Role = $role
                        Changed = ($parts[4] -ne '0')
                        At = $at
                    }
                })
            }

            # Каждый тик пересчитываем свежие курсоры: протухшие исчезают без изменения файла.
            $now = [DateTime]::UtcNow
            $live = @($script:lines | Where-Object {
                $stamp = $_.At
                if ($null -eq $stamp) { $stamp = $script:legacyAt }
                if ($null -eq $stamp) { return $false }
                $age = ($now - $stamp).TotalMilliseconds
                return ($age -le $script:ttlMs) -and ($age -ge -120000)
            })

            # ACTIVE: активен агент с самой свежей меткой At (та же логика, что CursorOverlaySelection);
            # его стрелка рисуется в реальной позиции мыши, остальные — на своих последних координатах.
            $activeIndex = -1
            if ($live.Count -gt 0) {
                $activeIndex = 0
                $bestStamp = $live[0].At
                if ($null -eq $bestStamp) { $bestStamp = $script:legacyAt }
                for ($i = 1; $i -lt $live.Count; $i++) {
                    $stamp = $live[$i].At
                    if ($null -eq $stamp) { $stamp = $script:legacyAt }
                    if ($null -ne $stamp -and ($null -eq $bestStamp -or $stamp -gt $bestStamp)) {
                        $activeIndex = $i
                        $bestStamp = $stamp
                    }
                }
            }
            $others = @()
            if ($activeIndex -ge 0) {
                for ($i = 0; $i -lt $live.Count; $i++) {
                    if ($i -ne $activeIndex) { $others = $others + $live[$i] }
                }
            }

            $sig = ($live | ForEach-Object { "$($_.Color)|$($_.X)|$($_.Y)|$($_.Role)|$($_.Changed)|$($_.At)" }) -join ';'
            $activeKey = ''
            if ($activeIndex -ge 0) { $activeKey = "$($live[$activeIndex].Color)|$($live[$activeIndex].Role)" }
            if ($activeKey -ne $script:activeKey) {
                $script:activeKey = $activeKey
                # Сменился активный агент — подтягивание позиции начинаем заново, без «полёта» через экран.
                $script:hasDrawPos = $false
            }
            $script:live = $live
            $script:active = $null
            if ($activeIndex -ge 0) { $script:active = $live[$activeIndex] }
            $script:others = $others
            if ($sig -ne $script:sig) {
                $script:sig = $sig
                $script:form.Invalidate()
            }

            if ($live.Count -gt 0) {
                # REAL_CURSOR: пока computer use идёт, белый системный курсор скрыт, а живёт наша стрелка.
                if (-not $script:hidden) { Hide-SystemCursors }
                if (-not $script:fastTimer.Enabled) {
                    $script:fastTimer.Start()
                    $script:hasDrawPos = $false
                }
                Update-Heartbeat
            } else {
                if ($script:fastTimer.Enabled) { $script:fastTimer.Stop() }
                if ($script:hidden) {
                    # IDLE_RESTORE: живых строк нет (конец задачи/TTL) — сразу возвращаем обычный курсор.
                    Restore-SystemCursors
                    $script:form.Invalidate()
                }
            }
        }

        $script:fastTick = {
            if ($script:parentGone -or $script:live.Count -eq 0) { return }
            $position = [System.Windows.Forms.Cursor]::Position
            $targetX = [double]$position.X - $script:originX
            $targetY = [double]$position.Y - $script:originY
            $oldX = $script:drawX
            $oldY = $script:drawY
            $hadPos = $script:hasDrawPos
            if (-not $hadPos) {
                # Первый тик нового активного агента: встаём точно в реальную позицию, без «полёта».
                $script:drawX = $targetX
                $script:drawY = $targetY
                $script:hasDrawPos = $true
            } else {
                $dx = $targetX - $script:drawX
                $dy = $targetY - $script:drawY
                if ([math]::Abs($dx) -le $script:snapDistance -and [math]::Abs($dy) -le $script:snapDistance) {
                    $script:drawX = $targetX
                    $script:drawY = $targetY
                } else {
                    # Ease: немного инерции, чтобы движение выглядело как настоящий указатель, а не рывки.
                    $script:drawX = $script:drawX + $dx * $script:ease
                    $script:drawY = $script:drawY + $dy * $script:ease
                }
            }
            Update-Heartbeat
            $moved = (-not $hadPos) -or ([math]::Abs($script:drawX - $oldX) -ge 0.01) -or ([math]::Abs($script:drawY - $oldY) -ge 0.01)
            if (-not $moved) { return }
            # Инвалидируем только область вокруг старой и новой стрелки: полный экран на 30 fps не нужен.
            # У правого и нижнего краёв подпись отражается относительно указателя.
            $pad = [int][math]::Ceiling($script:activeRectW * $script:dpiScale)
            $left = [int][math]::Floor([math]::Min($oldX, $script:drawX) - $pad)
            $top = [int][math]::Floor([math]::Min($oldY, $script:drawY) - $pad)
            $right = [int][math]::Ceiling([math]::Max($oldX, $script:drawX) + $script:activeRectW * $script:dpiScale)
            $bottom = [int][math]::Ceiling([math]::Max($oldY, $script:drawY) + $script:activeRectH * $script:dpiScale)
            $rect = New-Object System.Drawing.Rectangle($left, $top, [int]($right - $left), [int]($bottom - $top))
            $script:form.Invalidate($rect)
        }

        $script:form.Add_Paint({
            param($sender, $e)
            $g = $e.Graphics
            $g.SmoothingMode = [System.Drawing.Drawing2D.SmoothingMode]::AntiAlias
            $g.TextRenderingHint = [System.Drawing.Text.TextRenderingHint]::AntiAlias
            $script:paintedTips = @()
            if ($script:live.Count -gt 0) {
                foreach ($frame in $script:frames) {
                    $g.DrawPath($frame.Pen, $frame.Path)
                }
            }
            # Фоновые агенты — первыми, мельче и приглушённо.
            foreach ($c in $script:others) {
                Draw-AgentCursor -G $g -Cursor $c -IsActive $false -TipX ([double]$c.X) -TipY ([double]$c.Y)
            }
            # Активный — последним, поверх остальных, в реальной позиции мыши.
            if ($null -ne $script:active) {
                if ($script:hasDrawPos) {
                    $x = $script:drawX
                    $y = $script:drawY
                } else {
                    # До первого быстрого тика активную стрелку ставим сразу в реальную позицию мыши,
                    # а не в координаты последнего события (иначе был бы кадр-вспышка в чужом месте).
                    $position = [System.Windows.Forms.Cursor]::Position
                    $x = [double]$position.X - $script:originX
                    $y = [double]$position.Y - $script:originY
                }
                Draw-AgentCursor -G $g -Cursor $script:active -IsActive $true -TipX $x -TipY $y
            }
        })

        $script:form.Add_FormClosing({
            param($sender, $e)
            # Форма закрывается (нормальный выход/логoff) — курсор возвращаем сразу.
            Restore-SystemCursors
        })

        $script:fastTimer = New-Object System.Windows.Forms.Timer
        $script:fastTimer.Interval = $script:rapidMs
        $script:fastTimer.Add_Tick({ & $script:fastTick })
        $slowTimer = New-Object System.Windows.Forms.Timer
        $slowTimer.Interval = $script:refreshMs
        $slowTimer.Add_Tick({ & $script:refresh })
        $slowTimer.Start()
        & $script:refresh
        try {
            [void][System.Windows.Forms.Application]::Run($script:form)
        } finally {
            # IDLE_RESTORE: любой выход из цикла сообщений возвращает обычный курсор.
            Restore-SystemCursors
            $script:fastTimer.Stop()
            $slowTimer.Stop()
            foreach ($frame in $script:frames) {
                $frame.Pen.Dispose()
                $frame.Brush.Dispose()
                $frame.Path.Dispose()
            }
        }
        """;

    // ---------------------------------------------------------------------------------------------------
    // Watchdog: возвращает курсорную схему, если оверлей умер, не успев восстановить курсоры сам.
    // ---------------------------------------------------------------------------------------------------
    private static readonly string RawWatchdogScript =
        """
        param(
            [int]$OverlayPid,
            [string]$Marker,
            [string]$Heartbeat,
            [int]$StaleMs = 4000
        )
        $ErrorActionPreference = 'SilentlyContinue'
        Add-Type -TypeDefinition @'
        __WATCHDOG_INTEROP__
        '@
        # CURSOR_WATCHDOG: пока маркер скрытия жив, ждём свежий heartbeat. PID исчез или heartbeat
        # протух — оверлей умер/завис: возвращаем схему из реестра и убираем маркер.
        $deadline = [DateTime]::UtcNow.AddMinutes(30)
        while ([DateTime]::UtcNow -lt $deadline) {
            Start-Sleep -Milliseconds 500
            if (-not [System.IO.File]::Exists($Marker)) { exit 0 }
            $alive = $false
            try {
                $proc = [System.Diagnostics.Process]::GetProcessById($OverlayPid)
                if ($null -ne $proc -and -not $proc.HasExited) { $alive = $true }
            } catch { $alive = $false }
            $fresh = $false
            if ($alive) {
                try {
                    $stamp = [long]([System.IO.File]::ReadAllText($Heartbeat))
                    $age = [DateTimeOffset]::UtcNow.ToUnixTimeMilliseconds() - $stamp
                    if ($age -ge -5000 -and $age -le $StaleMs) { $fresh = $true }
                } catch { $fresh = $false }
            }
            if (-not $alive -or -not $fresh) {
                # LAST_RESORT: вернуть курсорную схему и убрать маркер, иначе белый курсор останется скрытым.
                [void][CxRestore]::SystemParametersInfo(0x0057, 0, [IntPtr]::Zero, 2)
                try { [System.IO.File]::Delete($Marker) } catch { }
                exit 0
            }
        }
        """;

    // Готовые скрипты собираются из шаблонов (объявлены выше — порядок статической инициализации важен).
    // Скрипт намеренно без Add-Type-компиляции C# в основной сборке: только WinForms/GDI+, P/Invoke
    // (SetSystemCursor/CreateCursor/CopyIcon) и режим «скрытый курсор». internal — тесты проверяют
    // геометрию (стрелка-полигон, а не кружок), тайминги и маркеры подмены курсора.
    internal static readonly string Script = BuildScript();

    internal static readonly string WatchdogScript = BuildWatchdogScript();

    private static string BuildScript()
    {
        var arrow = string.Join(",\n", CursorOverlayGeometry.ArrowPoints.Select(point =>
            $"    [System.Drawing.PointF]::new({CursorOverlayGeometry.PsFloat(point.X)}, {CursorOverlayGeometry.PsFloat(point.Y)})"));

        return RawScript
            .Replace("__INTEROP__", CursorOverlayNative.InteropSource)
            .Replace("__ARROW_POINTS__", arrow)
            .Replace("__OCR_IDS__", string.Join(", ", CursorOverlayGeometry.SystemCursorIds))
            .Replace("__ACTIVE_SCALE__", CursorOverlayGeometry.PsFloat(CursorOverlayGeometry.ActiveScale))
            .Replace("__PASSIVE_SCALE__", CursorOverlayGeometry.PsFloat(CursorOverlayGeometry.PassiveScale))
            .Replace("__OUTLINE_WIDTH__", CursorOverlayGeometry.PsFloat(CursorOverlayGeometry.ActiveOutlineWidth))
            .Replace("__PASSIVE_OUTLINE_WIDTH__", CursorOverlayGeometry.PsFloat(CursorOverlayGeometry.PassiveOutlineWidth))
            .Replace("__ACTIVE_FONT__", CursorOverlayGeometry.PsFloat(CursorOverlayGeometry.ActiveFontSize))
            .Replace("__PASSIVE_FONT__", CursorOverlayGeometry.PsFloat(CursorOverlayGeometry.PassiveFontSize))
            .Replace("__LABEL_PAD_X__", CursorOverlayGeometry.PsFloat(CursorOverlayGeometry.LabelPadX))
            .Replace("__LABEL_PAD_Y__", CursorOverlayGeometry.PsFloat(CursorOverlayGeometry.LabelPadY))
            .Replace("__LABEL_TEXT_X__", CursorOverlayGeometry.PsFloat(CursorOverlayGeometry.LabelTextPadX))
            .Replace("__LABEL_TEXT_Y__", CursorOverlayGeometry.PsFloat(CursorOverlayGeometry.LabelTextPadY))
            .Replace("__ACTIVE_LABEL_X__", CursorOverlayGeometry.PsFloat(CursorOverlayGeometry.ActiveLabelOffsetX))
            .Replace("__ACTIVE_LABEL_Y__", CursorOverlayGeometry.PsFloat(CursorOverlayGeometry.ActiveLabelOffsetY))
            .Replace("__PASSIVE_LABEL_X__", CursorOverlayGeometry.PsFloat(CursorOverlayGeometry.PassiveLabelOffsetX))
            .Replace("__PASSIVE_LABEL_Y__", CursorOverlayGeometry.PsFloat(CursorOverlayGeometry.PassiveLabelOffsetY))
            .Replace("__LABEL_STEP_Y__", CursorOverlayGeometry.PsFloat(CursorOverlayGeometry.LabelStackStepY))
            .Replace("__LABEL_BORDER__", CursorOverlayGeometry.PsFloat(CursorOverlayGeometry.LabelBorderWidth))
            .Replace("__FAST_TICK_MS__", CursorOverlayGeometry.FastTickMs.ToString(CultureInfo.InvariantCulture))
            .Replace("__SLOW_TICK_MS__", CursorOverlayGeometry.SlowTickMs.ToString(CultureInfo.InvariantCulture))
            .Replace("__HEARTBEAT_MS__", CursorOverlayGeometry.HeartbeatIntervalMs.ToString(CultureInfo.InvariantCulture))
            .Replace("__STALE_MS__", CursorOverlayGeometry.WatchdogStaleMs.ToString(CultureInfo.InvariantCulture))
            .Replace("__EASE__", CursorOverlayGeometry.PsDouble(CursorOverlayGeometry.EaseFactor))
            .Replace("__SNAP_DISTANCE__", CursorOverlayGeometry.PsDouble(CursorOverlayGeometry.SnapDistance))
            .Replace("__ACTIVE_RECT_W__", CursorOverlayGeometry.ActiveInvalidateWidth.ToString(CultureInfo.InvariantCulture))
            .Replace("__ACTIVE_RECT_H__", CursorOverlayGeometry.ActiveInvalidateHeight.ToString(CultureInfo.InvariantCulture));
    }

    private static string BuildWatchdogScript() =>
        RawWatchdogScript.Replace("__WATCHDOG_INTEROP__", CursorOverlayNative.WatchdogInteropSource);
}
