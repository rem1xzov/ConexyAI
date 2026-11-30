using System.Diagnostics;
using System.Globalization;
using System.Text;

namespace ConexyAI.Desktop;

// AGENT_CURSOR: добавлено 2026-11-19 — оверлей с разноцветными курсорами агентов поверх рабочего стола.
// Отдельный powershell.exe рисует прозрачное click-through окно на весь виртуальный экран и читает
// %APPDATA%\ConexyAI\cursors.txt (его пишет CursorFeed). Своя мышь у пользователя одна, поэтому оверлей —
// единственный способ видеть, что по экрану работают несколько агентов и кто именно где.
// CURSOR_ARROW: добавлено 2026-11-30 — курсор рисуется стрелкой-указателем (остриё ровно в точке агента),
// залитой цветом агента с толстым почти чёрным контуром; рядом компактная подпись. У каждой строки файла
// есть метка времени: оверлей показывает только свежие курсоры (TTL 20 с), поэтому после задачи они
// исчезают сами и не остаются на экране навсегда.
public static class CursorOverlay
{
    private static Process? _process;
    private static readonly object Sync = new();

    /// <summary>Запускает оверлей один раз; ошибки не мешают работе клиента.</summary>
    public static void Start()
    {
        if (!OperatingSystem.IsWindows())
            return;

        lock (Sync)
        {
            if (_process is { HasExited: false })
                return;

            try
            {
                // CONEXY_HOME: оверлей живёт рядом с настройками клиента (портативная установка/тесты).
                var directory = ProjectStore.ConfigDir;
                Directory.CreateDirectory(directory);
                var scriptPath = Path.Combine(directory, "cursor-overlay.ps1");
                // UTF-8 с BOM: Windows PowerShell 5.1 читает .ps1 без BOM как ANSI и калечит кириллицу.
                File.WriteAllText(scriptPath, Script, new UTF8Encoding(true));

                var startInfo = new ProcessStartInfo
                {
                    FileName = "powershell.exe",
                    Arguments = $"-NoLogo -NoProfile -ExecutionPolicy Bypass -WindowStyle Hidden -File \"{scriptPath}\"",
                    UseShellExecute = false,
                    CreateNoWindow = true,
                    RedirectStandardOutput = true,
                    RedirectStandardError = true,
                };
                // Скрипт читает файл курсоров по этому пути, а не по жёстко прописанному %APPDATA%.
                startInfo.Environment["CONEXY_CURSORS"] = Tools.CursorFeed.FilePath;
                // CURSOR_TTL: то же окно жизни, что и в CursorFeed, чтобы C# и оверлей не расходились.
                startInfo.Environment["CONEXY_CURSOR_TTL_MS"] =
                    Tools.CursorFeed.DefaultTtlMs.ToString(CultureInfo.InvariantCulture);
                _process = Process.Start(startInfo);
                AppDomain.CurrentDomain.ProcessExit += (_, _) => Stop();
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or System.ComponentModel.Win32Exception)
            {
                _process = null;
            }
        }
    }

    public static void Stop()
    {
        lock (Sync)
        {
            try
            {
                if (_process is { HasExited: false })
                    _process.Kill(entireProcessTree: true);
            }
            catch (Exception ex) when (ex is InvalidOperationException or System.ComponentModel.Win32Exception or NotSupportedException)
            {
                // Процесс уже завершился.
            }
            finally
            {
                _process = null;
            }
        }
    }

    // Скрипт намеренно без Add-Type-компиляции C#: только WinForms/GDI+ и два P/Invoke.
    // internal — тесты проверяют, что курсор нарисован полигоном-стрелкой, а не кружком.
    internal const string Script =
        """
        $ErrorActionPreference = 'SilentlyContinue'
        Add-Type -AssemblyName System.Windows.Forms
        Add-Type -AssemblyName System.Drawing
        Add-Type -TypeDefinition 'using System; using System.Runtime.InteropServices; public static class CxWin { [DllImport("user32.dll")] public static extern int GetWindowLong(IntPtr h, int i); [DllImport("user32.dll")] public static extern int SetWindowLong(IntPtr h, int i, int v); }'

        $path = $env:CONEXY_CURSORS
        if (-not $path) { $path = Join-Path $env:APPDATA 'ConexyAI\cursors.txt' }
        # CURSOR_TTL: сколько курсор живёт после последнего обновления; CursorFeed ставит ту же величину.
        $ttlMs = 20000
        $ttlText = $env:CONEXY_CURSOR_TTL_MS
        if ($ttlText) {
            $parsedTtl = 0
            if ([int]::TryParse($ttlText, [ref]$parsedTtl) -and $parsedTtl -gt 0) { $ttlMs = $parsedTtl }
        }

        # Классическая стрелка мыши: остриё ровно в (X,Y) агента, тело уходит вниз/вправо.
        # Координаты в условных единицах (18x28), масштаб ~1.15 → курсор ~21x32 px — читаемо на экране.
        $script:arrow = @(
            [System.Drawing.PointF]::new(0.0, 0.0),
            [System.Drawing.PointF]::new(0.0, 24.0),
            [System.Drawing.PointF]::new(6.0, 18.0),
            [System.Drawing.PointF]::new(11.0, 28.0),
            [System.Drawing.PointF]::new(15.0, 26.0),
            [System.Drawing.PointF]::new(10.0, 16.0),
            [System.Drawing.PointF]::new(18.0, 16.0)
        )
        $script:scale = 1.15
        $script:outline = [System.Drawing.ColorTranslator]::FromHtml('#101010')
        # Тень непрозрачная: на окне с TransparencyKey полупрозрачные пиксели дают цветную кайму.
        $script:shadow = [System.Drawing.Color]::FromArgb(255, 30, 30, 30)

        $form = New-Object System.Windows.Forms.Form
        $form.FormBorderStyle = 'None'
        $form.ShowInTaskbar = $false
        $form.TopMost = $true
        $form.StartPosition = 'Manual'
        # Цвет-ключ почти чёрный, а не Fuchsia: сглаженные края стрелки выглядят тёмной каймой, а не розовой.
        $key = [System.Drawing.Color]::FromArgb(1, 2, 3)
        $form.BackColor = $key
        $form.TransparencyKey = $key
        $form.Bounds = [System.Windows.Forms.SystemInformation]::VirtualScreen
        $null = $form.Handle
        $ex = [CxWin]::GetWindowLong($form.Handle, -20)
        [CxWin]::SetWindowLong($form.Handle, -20, $ex -bor 0x20 -bor 0x80000 -bor 0x80 -bor 0x08000000) | Out-Null

        $script:fileStamp = $null
        $script:lines = @()
        $script:cursors = @()
        $script:sig = $null
        $script:legacyAt = $null

        $refresh = {
            # Читаем файл только когда изменились время/размер — тик 150 мс остаётся почти бесплатным.
            $exists = [System.IO.File]::Exists($path)
            $fileStamp = ''
            $item = $null
            if ($exists) {
                $item = [System.IO.FileInfo]::new($path)
                $fileStamp = "$($item.LastWriteTimeUtc.Ticks)|$($item.Length)"
            }
            if ($fileStamp -ne $script:fileStamp) {
                $script:fileStamp = $fileStamp
                # Старый формат без метки времени: возраст — по времени изменения файла.
                $script:legacyAt = $null
                $raw = ''
                if ($exists) {
                    try {
                        $raw = [System.IO.File]::ReadAllText($path)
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
                    $p = $line.Split('|')
                    if ($p.Length -lt 5) { return }
                    if ($p[0] -notmatch '^#[0-9A-Fa-f]{6}$') { return }
                    $x = 0
                    $y = 0
                    if (-not [int]::TryParse($p[1], [ref]$x)) { return }
                    if (-not [int]::TryParse($p[2], [ref]$y)) { return }
                    $at = $null
                    if ($p.Length -ge 6) {
                        $atMs = [long]0
                        if ([long]::TryParse($p[5], [ref]$atMs) -and $atMs -gt 0) {
                            $at = [DateTimeOffset]::FromUnixTimeMilliseconds($atMs).UtcDateTime
                        }
                    }
                    $role = 'agent'
                    if (-not [string]::IsNullOrWhiteSpace($p[3])) { $role = $p[3] }
                    [pscustomobject]@{
                        Color = $p[0].ToUpperInvariant()
                        X = $x
                        Y = $y
                        Role = $role
                        Changed = ($p[4] -ne '0')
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
                return ($age -le $ttlMs) -and ($age -ge -120000)
            })
            $sig = ($live | ForEach-Object { "$($_.Color)|$($_.X)|$($_.Y)|$($_.Role)|$($_.Changed)" }) -join ';'
            if ($sig -ne $script:sig) {
                # Перерисовываем только когда набор курсоров реально изменился — иначе CPU не тратим.
                $script:sig = $sig
                $script:cursors = $live
                $form.Invalidate()
            } else {
                $script:cursors = $live
            }
        }

        $form.Add_Paint({
            param($sender, $e)
            $g = $e.Graphics
            $g.SmoothingMode = [System.Drawing.Drawing2D.SmoothingMode]::AntiAlias
            $g.TextRenderingHint = [System.Drawing.Text.TextRenderingHint]::AntiAlias
            $shadowBrush = New-Object System.Drawing.SolidBrush($script:shadow)
            $pillBrush = New-Object System.Drawing.SolidBrush([System.Drawing.Color]::FromArgb(255, 14, 14, 14))
            $labelFont = New-Object System.Drawing.Font('Segoe UI', 8.5, [System.Drawing.FontStyle]::Bold)
            for ($i = 0; $i -lt $script:cursors.Count; $i++) {
                $c = $script:cursors[$i]
                $color = [System.Drawing.ColorTranslator]::FromHtml($c.Color)
                $points = New-Object 'System.Drawing.PointF[]' $script:arrow.Count
                $shadowPoints = New-Object 'System.Drawing.PointF[]' $script:arrow.Count
                for ($k = 0; $k -lt $script:arrow.Count; $k++) {
                    $px = [float]($c.X + $script:arrow[$k].X * $script:scale)
                    $py = [float]($c.Y + $script:arrow[$k].Y * $script:scale)
                    $points[$k] = [System.Drawing.PointF]::new($px, $py)
                    $shadowPoints[$k] = [System.Drawing.PointF]::new(($px + 2), ($py + 2))
                }
                # Тень под стрелкой — контраст на светлом фоне.
                $g.FillPolygon($shadowBrush, $shadowPoints)
                # Changed=false (кадр не изменился): приглушённая заливка + пунктирный контур, форма та же.
                $fillColor = $color
                $pen = New-Object System.Drawing.Pen($script:outline, 3.0)
                $pen.LineJoin = [System.Drawing.Drawing2D.LineJoin]::Round
                if (-not $c.Changed) {
                    $fillColor = [System.Drawing.Color]::FromArgb(255, [int]($color.R * 0.55), [int]($color.G * 0.55), [int]($color.B * 0.55))
                    $pen.DashStyle = [System.Drawing.Drawing2D.DashStyle]::Dash
                    $pen.Width = 2.5
                }
                $fillBrush = New-Object System.Drawing.SolidBrush($fillColor)
                $g.FillPolygon($fillBrush, $points)
                $g.DrawPolygon($pen, $points)

                # Компактная тёмная пилюля с цветом агента: несколько стрелок на экране различимы.
                $label = $c.Role
                if (-not $c.Changed) { $label = $label + ' ·' }
                $size = $g.MeasureString($label, $labelFont)
                $labelX = [float]($c.X + 20 * $script:scale)
                $labelY = [float]($c.Y + 30 * $script:scale)
                # Агенты в одной точке: подписи разводим вниз (высота пилюли ~21 px), остриё стрелки оставляем точным.
                for ($j = 0; $j -lt $i; $j++) {
                    $prev = $script:cursors[$j]
                    if ([math]::Abs($prev.X - $c.X) -lt 28 -and [math]::Abs($prev.Y - $c.Y) -lt 28) { $labelY = $labelY + 22 }
                }
                $rect = [System.Drawing.RectangleF]::new($labelX, [float]$labelY, [float]($size.Width + 12), [float]($size.Height + 6))
                $g.FillRectangle($pillBrush, $rect)
                $borderPen = New-Object System.Drawing.Pen($color, 1.5)
                $g.DrawRectangle($borderPen, $rect.X, $rect.Y, $rect.Width, $rect.Height)
                $textBrush = New-Object System.Drawing.SolidBrush($color)
                $g.DrawString($label, $labelFont, $textBrush, ($labelX + 6), ($labelY + 3))
                $fillBrush.Dispose(); $pen.Dispose(); $borderPen.Dispose(); $textBrush.Dispose()
            }
            $shadowBrush.Dispose(); $pillBrush.Dispose(); $labelFont.Dispose()
        })

        $timer = New-Object System.Windows.Forms.Timer
        $timer.Interval = 150
        $timer.Add_Tick({ & $refresh })
        $timer.Start()
        & $refresh
        [System.Windows.Forms.Application]::Run($form)
        """;
}
