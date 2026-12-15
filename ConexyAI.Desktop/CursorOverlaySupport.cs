using System.Diagnostics;
using System.Globalization;
using System.Runtime.InteropServices;
using ConexyAI.Desktop.Tools;

namespace ConexyAI.Desktop;

// CURSOR_REAL: добавлено 2026-12-02 — общая (тестируемая) часть «настоящего» курсора агента.
// Раньше оверлей был только декоративной картинкой: белая системная стрелка оставалась видимой и
// реально двигалась/кликала, а цветная стрелка висела на последних координатах события. Теперь скрипт
// оверлея на время computer use (пока в cursors.txt есть живые строки) подменяет ВСЕ системные курсоры
// невидимым и рисует стрелку активного агента в текущей позиции настоящей мыши. Геометрия, тайминги и
// жизненный цикл скрытия/восстановления живут здесь, чтобы тесты проверяли числа и правила, а не «магию»
// внутри строки PowerShell.
internal static class CursorOverlayGeometry
{
    /// <summary>
    /// Силуэт классической стрелки в «единицах дизайна» 18×28; остриё — (0,0), поэтому точка указателя
    /// совпадает с реальной позицией мыши. Тело уходит вниз/вправо, как у системного курсора.
    /// </summary>
    internal static readonly (float X, float Y)[] ArrowPoints =
    [
        (0f, 0f),
        (1.2f, 22.8f),
        (6.6f, 18.3f),
        (11.4f, 28f),
        (15.8f, 25.8f),
        (11f, 16.3f),
        (18f, 15.6f),
    ];

    internal const float BaseWidth = 18f;
    internal const float BaseHeight = 28f;

    /// <summary>Активная стрелка ≈ 14.8×23 px (было ~21×32): меньше, но всё ещё читаемо на экране.</summary>
    internal const float ActiveScale = 0.82f;

    /// <summary>Фоновые агенты рисуются заметно мельче, чтобы не спорить с настоящей стрелкой.</summary>
    internal const float PassiveScale = 0.62f;

    internal const float ActiveOutlineWidth = 2.5f;
    internal const float PassiveOutlineWidth = 2f;

    /// <summary>Подпись: тонкая компактная пилюля (было 8.5 и padding 12×6).</summary>
    internal const float ActiveFontSize = 7.5f;
    internal const float PassiveFontSize = 7f;
    internal const float LabelPadX = 8f;
    internal const float LabelPadY = 4f;
    internal const float LabelTextPadX = 4f;
    internal const float LabelTextPadY = 2f;
    internal const float LabelBorderWidth = 1f;

    /// <summary>Смещение пилюли от острия: сразу за телом стрелки, чтобы не закрывать точку клика.</summary>
    internal const float ActiveLabelOffsetX = 18f;
    internal const float ActiveLabelOffsetY = 25f;
    internal const float PassiveLabelOffsetX = 14f;
    internal const float PassiveLabelOffsetY = 19f;
    internal const float LabelStackStepY = 15f;

    /// <summary>33 мс ≈ 30 fps: движение как у настоящей мыши, а не рывки раз в 150 мс.</summary>
    internal const int FastTickMs = 33;

    /// <summary>Файл/цвета/живость читаем по-прежнему редко — 150 мс достаточно.</summary>
    internal const int SlowTickMs = 150;

    /// <summary>Как часто оверлей подтверждает watchdog-у, что он жив (пока курсор скрыт).</summary>
    internal const int HeartbeatIntervalMs = 1000;

    /// <summary>Сколько watchdog ждёт свежий heartbeat, прежде чем вернуть курсоры сам.</summary>
    internal const int WatchdogStaleMs = 4000;

    /// <summary>Доля пути к реальной позиции за тик: небольшая инерция вместо телепорта.</summary>
    internal const double EaseFactor = 0.6;

    /// <summary>Если до реальной позиции осталось меньше этого, снапим — стрелка не «дрожит».</summary>
    internal const double SnapDistance = 2.0;

    /// <summary>Область инвалидации вокруг активной стрелки/подписи (полный экран на 30 fps не нужен).</summary>
    internal const int ActiveInvalidateWidth = 208;
    internal const int ActiveInvalidateHeight = 72;

    /// <summary>
    /// OCR_* системные курсоры, которые подменяются невидимым. Пока computer use идёт, ни один
    /// системный курсор не должен быть виден — иначе белая стрелка «спорит» с цветной.
    /// OCR_SIZE (32640) и OCR_ICON (32641) не включены: это устаревшие слоты, LoadCursor для них
    /// возвращает NULL (проверено на Windows 11), а реально используемые курсоры — 14 ниже.
    /// Если в каком-то окружении оригинал курсора сохранить не удалось, скрипт всё равно прячет его,
    /// а восстанавливает курсорную схему из реестра (SPI_SETCURSORS) — см. forceSpiRestore.
    /// </summary>
    internal static readonly int[] SystemCursorIds =
    [
        32512, // OCR_NORMAL  / IDC_ARROW
        32513, // OCR_IBEAM
        32514, // OCR_WAIT
        32515, // OCR_CROSS
        32516, // OCR_UP
        32642, // OCR_SIZENWSE
        32643, // OCR_SIZENESW
        32644, // OCR_SIZEWE
        32645, // OCR_SIZENS
        32646, // OCR_SIZEALL
        32648, // OCR_NO
        32649, // OCR_HAND
        32650, // OCR_APPSTARTING
        32651, // OCR_HELP
    ];

    internal static float ActiveWidth => BaseWidth * ActiveScale;
    internal static float ActiveHeight => BaseHeight * ActiveScale;
    internal static float PassiveWidth => BaseWidth * PassiveScale;
    internal static float PassiveHeight => BaseHeight * PassiveScale;

    internal static string PsFloat(float value) => value.ToString("0.###", CultureInfo.InvariantCulture);

    internal static string PsDouble(double value) => value.ToString("0.###", CultureInfo.InvariantCulture);
}

/// <summary>
/// Правило «кто сейчас настоящий курсор»: активен агент с самой свежей меткой At, остальные — фон.
/// Скрипт оверлея реализует ровно это правило; C#-версия существует как исполняемая спецификация и
/// проверяется тестами (PowerShell-рендеринг в тестах не исполняется — нет рабочего стола).
/// </summary>
internal static class CursorOverlaySelection
{
    /// <summary>Индекс активной строки (максимум At; старые строки без At — по времени файла), -1 если пусто.</summary>
    internal static int SelectActiveIndex(IReadOnlyList<CursorLine> live, DateTime? legacyAt = null)
    {
        if (live.Count == 0)
            return -1;

        var bestIndex = 0;
        var bestAt = live[0].At ?? legacyAt;

        for (var i = 1; i < live.Count; i++)
        {
            var at = live[i].At ?? legacyAt;
            // Строго больше: при равных метках стабильно побеждает первая строка.
            if (at is { } stamp && (bestAt is not { } known || stamp > known))
            {
                bestIndex = i;
                bestAt = stamp;
            }
        }

        return bestIndex;
    }

    /// <summary>Все живые строки, кроме активной: рисуются последними координатами, мельче и приглушённо.</summary>
    internal static IReadOnlyList<CursorLine> Passive(IReadOnlyList<CursorLine> live, int activeIndex)
    {
        if (activeIndex < 0 || activeIndex >= live.Count)
            return live;

        var passive = new List<CursorLine>(Math.Max(0, live.Count - 1));
        for (var i = 0; i < live.Count; i++)
        {
            if (i != activeIndex)
                passive.Add(live[i]);
        }

        return passive;
    }
}

/// <summary>
/// Подмена системного курсора невидимым и восстановление. Оверлей — отдельный powershell.exe, поэтому
/// сам он делает подмену через SetSystemCursor (P/Invoke ниже, <see cref="InteropSource"/>), а этот класс:
///   • читает маркер «курсор скрыт» (PID владельца), чтобы не трогать чужой оверлей и уметь восстановить
///     курсор после падения владельца;
///   • возвращает курсорную схему из реестра (SPI_SETCURSORS) как последний рубеж — из родительского
///     процесса при остановке оверлея и из CxGuard внутри оверлея на ProcessExit.
/// </summary>
internal static class CursorOverlayNative
{
    internal const string HiddenMarkerFile = "cursor-hidden.marker";
    internal const string HeartbeatFile = "cursor-overlay.heartbeat";

    internal const uint SpiSetCursors = 0x0057;
    internal const uint SpifSendChange = 0x02;

    private static readonly object Sync = new();

    [DllImport("user32.dll", SetLastError = true)]
    private static extern bool SystemParametersInfo(uint uiAction, uint uiParam, IntPtr pvParam, uint fWinIni);

    /// <summary>
    /// C#-код, который компилирует сам оверлей через Add-Type. Держим его здесь, чтобы тесты проверяли
    /// наличие нужных P/Invoke (SetSystemCursor/CreateCursor/...) и аварийного CxGuard.
    /// </summary>
    internal const string InteropSource = """
        using System;
        using System.Runtime.InteropServices;

        public static class CxWin
        {
            [DllImport("user32.dll")] public static extern int GetWindowLong(IntPtr h, int i);
            [DllImport("user32.dll")] public static extern int SetWindowLong(IntPtr h, int i, int v);
            [DllImport("user32.dll")] public static extern bool SetProcessDpiAwarenessContext(IntPtr value);
            [DllImport("user32.dll")] public static extern bool SetProcessDPIAware();
            [DllImport("user32.dll")] public static extern bool SetSystemCursor(IntPtr hcur, int id);
            [DllImport("user32.dll")] public static extern IntPtr LoadCursor(IntPtr hInstance, IntPtr name);
            [DllImport("user32.dll")] public static extern IntPtr CopyIcon(IntPtr hIcon);
            [DllImport("user32.dll")] public static extern bool DestroyCursor(IntPtr hCursor);
            [DllImport("user32.dll")] public static extern IntPtr CreateCursor(IntPtr hInst, int xHotSpot, int yHotSpot, int nWidth, int nHeight, byte[] pvANDPlane, byte[] pvXORPlane);
            [DllImport("user32.dll")] public static extern bool SystemParametersInfo(uint uiAction, uint uiParam, IntPtr pvParam, uint fWinIni);
        }

        // CURSOR_LAST_RESORT: если PowerShell-обработчики не успели (падение скрипта/аварийное завершение),
        // ProcessExit вернёт курсорную схему из реестра. Восстанавливаем только если маркер скрытия наш —
        // иначе можно «включить» белую стрелку, пока другой оверлей законно рисует агентские курсоры.
        public static class CxGuard
        {
            public static void Install(string markerPath, int ownerPid)
            {
                try { AppDomain.CurrentDomain.ProcessExit += delegate { RestoreIfOwner(markerPath, ownerPid); }; }
                catch (Exception) { }
                try { Console.CancelKeyPress += delegate { RestoreIfOwner(markerPath, ownerPid); }; }
                catch (Exception) { }
            }

            private static void RestoreIfOwner(string markerPath, int ownerPid)
            {
                try
                {
                    if (String.IsNullOrEmpty(markerPath) || !System.IO.File.Exists(markerPath)) return;
                    string[] parts = System.IO.File.ReadAllText(markerPath).Trim().Split('|');
                    int owner = 0;
                    if (parts.Length < 1 || !Int32.TryParse(parts[0], out owner) || owner != ownerPid) return;
                    CxWin.SystemParametersInfo(0x0057, 0, IntPtr.Zero, 0x02);
                    System.IO.File.Delete(markerPath);
                }
                catch (Exception) { }
            }
        }
        """;

    /// <summary>Минимальный P/Invoke для отдельного watchdog-процесса (он умеет только вернуть схему).</summary>
    internal const string WatchdogInteropSource = """
        using System;
        using System.Runtime.InteropServices;

        public static class CxRestore
        {
            [DllImport("user32.dll")] public static extern bool SystemParametersInfo(uint uiAction, uint uiParam, IntPtr pvParam, uint fWinIni);
        }
        """;

    internal static string HiddenMarkerPath => Path.Combine(ProjectStore.ConfigDir, HiddenMarkerFile);

    internal static string HeartbeatPath => Path.Combine(ProjectStore.ConfigDir, HeartbeatFile);

    /// <summary>Маркер пишет PowerShell: строка «pid|epochMs». Нет маркера — системный курсор не скрыт.</summary>
    internal static bool TryReadMarker(out int pid, out DateTime atUtc)
    {
        pid = 0;
        atUtc = default;
        try
        {
            if (!File.Exists(HiddenMarkerPath))
                return false;

            var parts = File.ReadAllText(HiddenMarkerPath).Trim().Split('|');
            if (parts.Length < 1
                || !int.TryParse(parts[0], NumberStyles.Integer, CultureInfo.InvariantCulture, out pid)
                || pid <= 0)
            {
                pid = 0;
                return false;
            }

            if (parts.Length >= 2
                && long.TryParse(parts[1], NumberStyles.Integer, CultureInfo.InvariantCulture, out var atMs)
                && atMs > 0)
            {
                atUtc = DateTimeOffset.FromUnixTimeMilliseconds(atMs).UtcDateTime;
            }

            return true;
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            pid = 0;
            return false;
        }
    }

    /// <summary>
    /// Можно ли восстанавливать курсор. Свой оверлей (или убитый нами процесс) — да; чужой живой
    /// оверлей — нет (он скроет курсор снова и сам вернёт его в конце). Маркер мёртвого владельца —
    /// да: иначе после падения оверлея белый курсор остался бы скрытым навсегда.
    /// </summary>
    internal static bool ShouldRestore(int markerPid, int? expectedPid, Func<int, bool> isAlive) =>
        (expectedPid is { } expected && markerPid == expected) || !isAlive(markerPid);

    internal static bool IsProcessAlive(int pid)
    {
        if (pid <= 0)
            return false;

        try
        {
            using var process = Process.GetProcessById(pid);
            return !process.HasExited;
        }
        catch (Exception ex) when (ex is ArgumentException or InvalidOperationException or System.ComponentModel.Win32Exception)
        {
            return false;
        }
    }

    /// <summary>
    /// Последний рубеж: SPI_SETCURSORS перезагружает курсорную схему из реестра (ту, что видит пользователь).
    /// Возвращает false, если скрывать было нечего или восстановление не удалось (тогда маркер остаётся для повтора).
    /// </summary>
    internal static bool RestoreIfHidden(int? expectedPid)
    {
        lock (Sync)
        {
            if (!TryReadMarker(out var markerPid, out _))
                return false;

            if (!ShouldRestore(markerPid, expectedPid, IsProcessAlive))
                return false;

            var restored = RestoreSystemCursors();
            if (restored)
                DeleteMarkerFiles();

            return restored;
        }
    }

    internal static bool RestoreSystemCursors()
    {
        if (!OperatingSystem.IsWindows())
            return false;

        try
        {
            return SystemParametersInfo(SpiSetCursors, 0, IntPtr.Zero, SpifSendChange);
        }
        catch (Exception ex) when (ex is DllNotFoundException or EntryPointNotFoundException)
        {
            return false;
        }
    }

    internal static void DeleteMarkerFiles()
    {
        try
        {
            if (File.Exists(HiddenMarkerPath))
                File.Delete(HiddenMarkerPath);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
        }

        try
        {
            if (File.Exists(HeartbeatPath))
                File.Delete(HeartbeatPath);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
        }
    }
}
