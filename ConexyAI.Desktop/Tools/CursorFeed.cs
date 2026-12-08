using System.Globalization;

namespace ConexyAI.Desktop.Tools;

// AGENT_CURSOR: добавлено 2026-11-19 — лента «где сейчас работает каждый агент». Сервер присылает
// событие AgentCursor (координаты, цвет, инструмент); клиент складывает последние точки в файл,
// который читает оверлей с разноцветными курсорами, и отдаёт их TUI/снимкам как текстовую легенду.
// DESKTOP_SESSION_STATE: сами точки теперь принадлежат сеансу (DesktopSessionState.CursorEntries),
// а не статическому словарю процесса — демон и интерактивный сеанс не смешивают агентов.
// CURSOR_TTL: в каждой строке теперь есть метка времени (epoch ms), а у ленты — политика «протухания»:
// оверлей рисует только свежие курсоры, поэтому после задачи стрелки исчезают сами, а не висят вечно.
// CURSOR_REAL: At — не только TTL. Оверлей считает активным агента с самой свежей меткой: его стрелка
// рисуется в реальной позиции мыши (и системный белый курсор на время computer use скрывается).
// Поэтому метку нельзя «округлять» или обновлять реже одного действия — иначе активным окажется не тот.
/// <summary>Last known screen action of one agent on this PC.</summary>
public sealed record AgentCursorEntry(
    string AgentId,
    string AgentRole,
    string Color,
    string Tool,
    int? X,
    int? Y,
    int? ToX,
    int? ToY,
    bool? Changed,
    DateTime At);

/// <summary>
/// Одна разобранная строка cursors.txt — ровно то, что рисует оверлей, и когда это обновляли.
/// CURSOR_REAL: <see cref="At"/> определяет активного агента (максимум метки) — его стрелка и есть
/// настоящий курсор на экране; остальные живые агенты рисуются фоном.
/// </summary>
public sealed record CursorLine(string Color, int X, int Y, string Role, bool Changed, DateTime? At);

public static class CursorFeed
{
    /// <summary>
    /// Сколько курсор живёт после последнего обновления. То же значение по умолчанию применяет
    /// оверлей (env CONEXY_CURSOR_TTL_MS), поэтому поведение в C# и в PowerShell совпадает.
    /// </summary>
    public const int DefaultTtlMs = 20_000;

    /// <summary>Допуск на часы, убежавшие вперёд: метка «из будущего» не должна навсегда скрыть курсор.</summary>
    private static readonly TimeSpan FutureSkew = TimeSpan.FromMinutes(2);

    private static Dictionary<string, AgentCursorEntry> Entries => DesktopSessionScope.Current.CursorEntries;
    private static object Sync => DesktopSessionScope.Current.CursorSync;

    /// <summary>File the overlay sidecar polls (same folder as the client IPC files).</summary>
    public static string FilePath => Path.Combine(ProjectStore.ConfigDir, "cursors.txt");

    public static TimeSpan DefaultTtl => TimeSpan.FromMilliseconds(DefaultTtlMs);

    public static void Update(AgentCursorEntry entry)
    {
        lock (Sync)
        {
            Entries[entry.AgentId] = entry;
        }

        Persist();
    }

    public static void Clear()
    {
        lock (Sync)
        {
            Entries.Clear();
        }

        Persist();
    }

    public static IReadOnlyList<AgentCursorEntry> Snapshot()
    {
        lock (Sync)
        {
            return Entries.Values
                .OrderBy(entry => entry.AgentId == "lead" ? 0 : 1)
                .ThenBy(entry => entry.AgentRole, StringComparer.Ordinal)
                .ToList();
        }
    }

    /// <summary>Курсоры, которые ещё не протухли: именно они попадают в файл оверлея и в легенду.</summary>
    public static IReadOnlyList<AgentCursorEntry> LiveSnapshot(DateTime nowUtc) =>
        Snapshot().Where(entry => IsLive(entry.At, nowUtc)).ToList();

    /// <summary>Text legend for the model: who else is on the screen and where (screenshots are the human's view).</summary>
    public static string Legend()
    {
        var items = LiveSnapshot(DateTime.UtcNow);
        if (items.Count == 0)
            return string.Empty;

        return string.Join(" · ", items.Select(entry =>
        {
            var point = entry.X is { } x && entry.Y is { } y ? $" ({x},{y})" : string.Empty;
            var changed = entry.Changed == false ? " без эффекта" : string.Empty;
            return $"{entry.AgentRole}{point}{changed}";
        }));
    }

    // CURSOR_TTL: формат строки — color|x|y|role|changed|at(epoch ms). at добавлен последним, чтобы
    // старые строки без него (и старые клиенты) продолжали читаться: оверлей берёт время изменения файла.
    /// <summary>Одна строка cursors.txt для оверлея.</summary>
    public static string FormatLine(AgentCursorEntry entry) =>
        string.Join('|',
            entry.Color,
            entry.X?.ToString(CultureInfo.InvariantCulture) ?? string.Empty,
            entry.Y?.ToString(CultureInfo.InvariantCulture) ?? string.Empty,
            Sanitize(entry.AgentRole),
            entry.Changed == false ? "0" : "1",
            UnixMs(entry.At).ToString(CultureInfo.InvariantCulture));

    /// <summary>
    /// Разбирает строку cursors.txt. Старая строка без метки времени тоже считается валидной
    /// (<see cref="CursorLine.At"/> == null); мусор и слишком короткие строки отбрасываются.
    /// </summary>
    public static bool TryParseLine(string? line, out CursorLine parsed)
    {
        parsed = null!;
        if (string.IsNullOrWhiteSpace(line))
            return false;

        var parts = line.Trim().Split('|');
        if (parts.Length < 5)
            return false;
        if (!IsHexColor(parts[0]))
            return false;
        if (!int.TryParse(parts[1], NumberStyles.Integer, CultureInfo.InvariantCulture, out var x))
            return false;
        if (!int.TryParse(parts[2], NumberStyles.Integer, CultureInfo.InvariantCulture, out var y))
            return false;

        DateTime? at = null;
        if (parts.Length >= 6
            && long.TryParse(parts[5], NumberStyles.Integer, CultureInfo.InvariantCulture, out var atMs)
            && atMs > 0)
        {
            at = DateTimeOffset.FromUnixTimeMilliseconds(atMs).UtcDateTime;
        }

        var role = string.IsNullOrWhiteSpace(parts[3]) ? "agent" : parts[3];
        parsed = new CursorLine(parts[0], x, y, role, parts[4] != "0", at);
        return true;
    }

    /// <summary>
    /// Parses cursors.txt and keeps only entries that are recent enough to draw. <paramref name="legacyAt"/>
    /// is the file's last write time: old lines without a timestamp are treated as written then, so an
    /// in-flight cursor of an old client still shows while a leftover file from an old task does not.
    /// </summary>
    public static IReadOnlyList<CursorLine> ParseLiveLines(
        string? raw, DateTime nowUtc, TimeSpan? ttl = null, DateTime? legacyAt = null)
    {
        var live = new List<CursorLine>();
        if (string.IsNullOrWhiteSpace(raw))
            return live;

        foreach (var line in raw.Split('\n'))
        {
            if (!TryParseLine(line.TrimEnd('\r'), out var parsed))
                continue;
            if (!IsLive(parsed.At ?? legacyAt, nowUtc, ttl))
                continue;
            live.Add(parsed);
        }

        return live;
    }

    /// <summary>
    /// True when the cursor was updated no longer than <paramref name="ttl"/> ago. A missing timestamp
    /// (an old-format line) is stale unless the caller supplies the file timestamp as a fallback.
    /// </summary>
    public static bool IsLive(DateTime? at, DateTime nowUtc, TimeSpan? ttl = null)
    {
        if (at is not { } stamp)
            return false;

        var age = nowUtc - stamp;
        return age <= (ttl ?? DefaultTtl) && age >= -FutureSkew;
    }

    private static void Persist()
    {
        try
        {
            var directory = Path.GetDirectoryName(FilePath);
            if (!string.IsNullOrEmpty(directory))
                Directory.CreateDirectory(directory);
            // Простой построчный формат: оверлей — отдельный powershell.exe, и ему не нужен JSON-парсер.
            // Файл один на ПК (оверлей тоже один): в него попадают курсоры сеанса, который сейчас действует.
            // Протухшие строки не пишем вовсе — их и так скроет TTL оверлея, но файл не копит мусор.
            var now = DateTime.UtcNow;
            var lines = Snapshot()
                .Where(entry => entry.X is not null && entry.Y is not null && IsLive(entry.At, now))
                .Select(FormatLine);
            // Пишем атомарно: оверлей читает файл параллельно и не должен увидеть половину строки.
            var temporary = FilePath + ".tmp";
            File.WriteAllLines(temporary, lines);
            File.Move(temporary, FilePath, overwrite: true);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            // Подсказка для оверлея — не повод ломать прогон.
        }
    }

    private static long UnixMs(DateTime at)
    {
        var utc = at.Kind switch
        {
            DateTimeKind.Utc => at,
            DateTimeKind.Local => at.ToUniversalTime(),
            // Данные приходят из DateTime.UtcNow; Unspecified трактуем как UTC, чтобы не сдвигать TTL.
            _ => DateTime.SpecifyKind(at, DateTimeKind.Utc),
        };
        return new DateTimeOffset(utc).ToUnixTimeMilliseconds();
    }

    private static string Sanitize(string text) =>
        text.Replace('|', '/').Replace('\r', ' ').Replace('\n', ' ');

    private static bool IsHexColor(string value)
    {
        if (value.Length is not (7 or 9) || value[0] != '#')
            return false;
        foreach (var ch in value.AsSpan(1))
            if (!char.IsAsciiHexDigit(ch))
                return false;
        return true;
    }
}
