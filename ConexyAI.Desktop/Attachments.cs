using System.Diagnostics;
using System.Runtime.InteropServices;
using System.Text;
using System.Text.RegularExpressions;

namespace ConexyAI.Desktop;

/// <summary>Файл, который уйдёт агенту вместе со следующим сообщением (как вложение на сайте).</summary>
public sealed record PendingAttachment(string FileName, string ContentType, byte[] Bytes, bool IsImage);

/// <summary>
/// Вложения для терминала: перетащенный в окно файл (путь), «/attach путь», «@путь» в тексте и
/// вставка из буфера обмена (картинка или файлы из проводника). Сервер читает их так же, как веб:
/// картинки уходят модели, документы разбираются в текст.
/// </summary>
public static partial class Attachments
{
    public const int MaxFiles = 10;
    private const long MaxFileBytes = 20L * 1024 * 1024;
    private const long MaxTotalBytes = 30L * 1024 * 1024; // запрос на сервере ограничен ~55 МБ вместе с base64

    // DESKTOP_SESSION_STATE: вложения и хеши вставок — состояние текущего сеанса (DesktopSessionState),
    // а не общий на процесс список: иначе демон/параллельный сеанс видел бы чужие вложения.
    public static List<PendingAttachment> Pending => DesktopSessionScope.Current.Pending;

    private static int ClipCounter
    {
        get => DesktopSessionScope.Current.ClipCounter;
        set => DesktopSessionScope.Current.ClipCounter = value;
    }

    // PASTE_DEDUP: одна и та же картинка приходит дважды (опрос буфера + Ctrl+V терминала). Помним
    // недавние хеши: дубликат в пределах пары секунд отбрасывается, а через время ту же картинку можно вставить снова.
    private static List<(string Hash, DateTime At)> RecentClipImages => DesktopSessionScope.Current.RecentClipImages;
    private static readonly TimeSpan ClipDedupWindow = TimeSpan.FromSeconds(3);

    private static readonly Dictionary<string, string> Types = new(StringComparer.OrdinalIgnoreCase)
    {
        [".png"] = "image/png", [".jpg"] = "image/jpeg", [".jpeg"] = "image/jpeg", [".gif"] = "image/gif",
        [".webp"] = "image/webp", [".bmp"] = "image/bmp",
        [".pdf"] = "application/pdf",
        [".docx"] = "application/vnd.openxmlformats-officedocument.wordprocessingml.document",
        [".xlsx"] = "application/vnd.openxmlformats-officedocument.spreadsheetml.sheet",
        [".pptx"] = "application/vnd.openxmlformats-officedocument.presentationml.presentation",
        [".json"] = "application/json", [".csv"] = "text/csv", [".html"] = "text/html", [".xml"] = "application/xml",
    };

    public static long TotalBytes => Pending.Sum(a => (long)a.Bytes.Length);

    /// <summary>Добавляет файл с диска. Возвращает null при успехе или текст ошибки.</summary>
    public static string? AddFile(string path)
    {
        path = path.Trim().Trim('"');
        if (path.StartsWith("~"))
            path = Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.UserProfile), path[1..].TrimStart('\\', '/'));
        if (!File.Exists(path))
            return $"Файл не найден: {path}";
        if (Pending.Count >= MaxFiles)
            return $"Можно прикрепить не больше {MaxFiles} файлов.";

        FileInfo info;
        try
        {
            info = new FileInfo(path);
            if (info.Length > MaxFileBytes)
                return $"Файл «{info.Name}» больше {MaxFileBytes / 1024 / 1024} МБ.";
            if (TotalBytes + info.Length > MaxTotalBytes)
                return "Суммарный размер вложений больше 30 МБ.";
            // Тот же файл мог прийти дважды (наш Ctrl+V и вставка пути самим терминалом) — не дублируем.
            if (Pending.Any(p => p.FileName == info.Name && p.Bytes.Length == info.Length))
                return null;
        }
        catch (Exception ex) when (IsFileAccessError(ex))
        {
            return FileReadError(Path.GetFileName(path), ex);
        }

        byte[] bytes;
        try
        {
            // ATTACHMENT_READ: файл мог быть открыт в другой программе (Word/PDF-вьюер) или лежать на
            // сетевой шаре, которая отвалилась. Раньше это исключение валило весь клиент — теперь
            // возвращаем понятную ошибку, а сессия продолжает работать.
            bytes = File.ReadAllBytes(path);
        }
        catch (Exception ex) when (IsFileAccessError(ex))
        {
            return FileReadError(info.Name, ex);
        }

        var ext = info.Extension;
        var type = Types.TryGetValue(ext, out var t) ? t : "text/plain";
        Pending.Add(new PendingAttachment(info.Name, type, bytes, type.StartsWith("image/")));
        return null;
    }

    /// <summary>Ошибки доступа к файлу, которые нельзя ронять исключением в интерактивной сессии.</summary>
    private static bool IsFileAccessError(Exception ex) =>
        ex is IOException or UnauthorizedAccessException or NotSupportedException
            or ArgumentException or PathTooLongException or System.Security.SecurityException;

    /// <summary>Человеческое объяснение, почему файл не прочитался (без сырых стеков и кодов Win32).</summary>
    private static string FileReadError(string name, Exception ex) => ex switch
    {
        UnauthorizedAccessException => $"Нет доступа к файлу «{name}». Проверьте права и повторите.",
        FileNotFoundException or DirectoryNotFoundException => $"Файл «{name}» не найден.",
        PathTooLongException => $"Путь к файлу «{name}» слишком длинный.",
        IOException => $"Не удалось прочитать файл «{name}»: он занят другой программой " +
                      "(или сеть/диск отвалились). Закройте файл и повторите.",
        _ => $"Не удалось прочитать файл «{name}».",
    };

    public static void Clear() => Pending.Clear();

    /// <summary>
    /// DESKTOP_SESSION_STATE: --attach и файлы, брошенные на ярлык, прикрепляются до подключения, когда
    /// сеанса ещё нет (они легли в консольное состояние). Переносим их в состояние первого сеанса.
    /// </summary>
    internal static void AdoptConsolePending()
    {
        var target = DesktopSessionScope.Current;
        var source = DesktopSessionScope.DefaultState;
        if (ReferenceEquals(target, source) || source.Pending.Count == 0)
            return;
        foreach (var attachment in source.Pending.Take(Math.Max(0, MaxFiles - target.Pending.Count)))
            target.Pending.Add(attachment);
        source.Pending.Clear();
    }

    public static bool Remove(int number)
    {
        if (number < 1 || number > Pending.Count)
            return false;
        Pending.RemoveAt(number - 1);
        return true;
    }

    /// <summary>Убирает последнее вложение (Ctrl+Z в строке ввода) и возвращает его имя.</summary>
    public static string? RemoveLast()
    {
        if (Pending.Count == 0)
            return null;
        var last = Pending[^1];
        Pending.RemoveAt(Pending.Count - 1);
        return last.FileName;
    }

    /// <summary>Строка-«чипсы» над полем ввода.</summary>
    public static string Describe()
    {
        if (Pending.Count == 0)
            return string.Empty;
        var parts = Pending.Select((a, i) =>
            $"[{i + 1}] {(a.IsImage ? "img" : "file")} {(a.FileName.Length > 28 ? a.FileName[..27] + "…" : a.FileName)} ({Size(a.Bytes.Length)})");
        return string.Join("  ", parts);
    }

    private static string Size(long bytes) =>
        bytes >= 1024 * 1024 ? $"{bytes / 1024d / 1024d:0.#} МБ" : $"{Math.Max(1, bytes / 1024)} КБ";

    // ── Пути в тексте сообщения ─────────────────────────────────────────────

    /// <summary>
    /// Вытаскивает из строки пути существующих файлов: «"C:\a b.png"» (так вставляет перетаскивание),
    /// «@путь» и строку, целиком состоящую из пути. Найденное прикрепляется и убирается из текста.
    /// </summary>
    public static string ExtractFiles(string line, string root, List<string> errors)
    {
        // DRAG_DROP: терминалы оборачивают вставку в маркеры «bracketed paste», а часть приложений при перетаскивании
        // отдаёт file:///C:/… вместо пути — приводим всё к обычным путям.
        var text = line.Replace("\x1b[200~", " ").Replace("\x1b[201~", " ").Replace("[200~", " ").Replace("[201~", " ");
        text = FileUri().Replace(text, m =>
        {
            try { return "\"" + new Uri(m.Value).LocalPath + "\""; }
            catch (UriFormatException) { return m.Value; }
        });

        string? Resolve(string p)
        {
            p = p.Trim().Trim('"');
            try
            {
                return Path.IsPathRooted(p) ? p : Path.GetFullPath(Path.Combine(root, p));
            }
            catch (Exception ex) when (IsFileAccessError(ex))
            {
                // Кривой путь из перетаскивания (недопустимые символы, слишком длинный) — просто не
                // считаем это вложением, текст остаётся как есть и уходит модели.
                return null;
            }
        }

        // Относительные имена в кавычках — обычный текст задачи («открой "app.js"»), а не вложение:
        // автоматически прикрепляем только абсолютные пути (так вставляет перетаскивание) или помеченные @.
        bool TryAttach(string raw, bool anyPath = false)
        {
            if (!anyPath && !Path.IsPathRooted(raw.Trim().Trim('"')))
                return false;
            var full = Resolve(raw);
            if (full is null || !File.Exists(full))
                return false;
            if (AddFile(full) is { } err)
                errors.Add(err);
            return true;
        }

        text = QuotedPath().Replace(text, m => TryAttach(m.Groups[1].Value) ? string.Empty : m.Value);
        text = AtPath().Replace(text, m => TryAttach(m.Groups[1].Value.Trim('"'), anyPath: true) ? string.Empty : m.Value);
        // Терминал вставляет несколько скопированных файлов через пробел без кавычек.
        text = BarePath().Replace(text, m => TryAttach(m.Groups[1].Value) ? string.Empty : m.Value);

        var whole = text.Trim();
        if (whole.Length > 0 && whole.IndexOfAny(Path.GetInvalidPathChars()) < 0 && TryAttach(whole))
            text = string.Empty;

        return text.Trim();
    }

    // ── Буфер обмена (Windows) ──────────────────────────────────────────────

    /// <summary>
    /// Что было в буфере: картинка или файлы прикрепляются, текст возвращается для вставки в строку.
    /// Возвращает (текст для вставки, сообщение для пользователя).
    /// </summary>
    public static (string? Text, string? Message) PasteFromClipboard()
    {
        if (!OperatingSystem.IsWindows())
            return (null, "Вставка из буфера обмена поддерживается только в Windows.");

        const string script = """
            [Console]::OutputEncoding = [Text.Encoding]::UTF8
            Add-Type -AssemblyName System.Windows.Forms
            Add-Type -AssemblyName System.Drawing
            if ([Windows.Forms.Clipboard]::ContainsFileDropList()) {
                foreach ($f in [Windows.Forms.Clipboard]::GetFileDropList()) { 'FILE:' + $f }
            } elseif ([Windows.Forms.Clipboard]::ContainsImage()) {
                $img = [Windows.Forms.Clipboard]::GetImage()
                $p = Join-Path $env:TEMP ('conexy-clip-' + [guid]::NewGuid().ToString('N') + '.png')
                $img.Save($p, [Drawing.Imaging.ImageFormat]::Png)
                'IMAGE:' + $p
            } elseif ([Windows.Forms.Clipboard]::ContainsText()) {
                'TEXT:' + [Windows.Forms.Clipboard]::GetText()
            }
            """;

        string output;
        try
        {
            var psi = new ProcessStartInfo("powershell.exe")
            {
                RedirectStandardOutput = true,
                RedirectStandardError = true,
                UseShellExecute = false,
                CreateNoWindow = true,
                StandardOutputEncoding = Encoding.UTF8,
            };
            psi.ArgumentList.Add("-NoProfile");
            psi.ArgumentList.Add("-Sta");
            psi.ArgumentList.Add("-NonInteractive");
            psi.ArgumentList.Add("-EncodedCommand");
            psi.ArgumentList.Add(Convert.ToBase64String(Encoding.Unicode.GetBytes(script)));
            using var process = Process.Start(psi)!;
            output = process.StandardOutput.ReadToEnd();
            if (!process.WaitForExit(15000))
            {
                process.Kill(true);
                return (null, "Буфер обмена не ответил.");
            }
        }
        catch (Exception ex) when (ex is IOException or System.ComponentModel.Win32Exception or InvalidOperationException)
        {
            return (null, "Не удалось прочитать буфер обмена: " + ex.Message);
        }

        var added = new List<string>();
        string? errors = null;
        string? text = null;
        foreach (var raw in output.Replace("\r\n", "\n").Split('\n'))
        {
            if (raw.StartsWith("FILE:"))
            {
                if (AddFile(raw[5..]) is { } err)
                    errors = err;
                else
                    added.Add(Path.GetFileName(raw[5..]));
            }
            else if (raw.StartsWith("IMAGE:"))
            {
                var temp = raw[6..].Trim();
                try
                {
                    var bytes = File.ReadAllBytes(temp);
                    var hash = Convert.ToHexString(System.Security.Cryptography.SHA256.HashData(bytes));
                    var now = DateTime.UtcNow;
                    RecentClipImages.RemoveAll(r => now - r.At > ClipDedupWindow);
                    if (RecentClipImages.Any(r => r.Hash == hash))
                        continue;
                    RecentClipImages.Add((hash, now));
                    var name = $"clipboard-{++ClipCounter}.png";
                    if (Pending.Count >= MaxFiles || TotalBytes + bytes.Length > MaxTotalBytes)
                        errors = "Вложений слишком много или они слишком большие.";
                    else
                    {
                        Pending.Add(new PendingAttachment(name, "image/png", bytes, true));
                        added.Add(name);
                    }
                }
                catch (Exception ex) when (IsFileAccessError(ex))
                {
                    // Временный файл картинки уже убран или недоступен — не роняем вставку.
                    errors = "Не удалось прочитать картинку из буфера обмена.";
                }
                finally
                {
                    try { File.Delete(temp); } catch (Exception ex) when (ex is IOException or UnauthorizedAccessException) { }
                }
            }
            else if (raw.StartsWith("TEXT:"))
            {
                text = raw[5..] + "\n" + string.Join('\n', output.Replace("\r\n", "\n").Split('\n').SkipWhile(l => !l.StartsWith("TEXT:")).Skip(1));
                break;
            }
        }

        if (text is not null)
            return (text.Replace("\r", string.Empty).Replace('\n', ' ').TrimEnd(), null);
        if (added.Count > 0)
            return (null, "Прикреплено: " + string.Join(", ", added));
        return (null, errors ?? "В буфере обмена нет картинки, файлов или текста.");
    }

    // ── Автоматическое прикрепление из буфера ───────────────────────────────
    // Windows Terminal перехватывает Ctrl+V сам: текст он вставляет как клавиши, а картинку или
    // файлы из Проводника не присылает вообще, поэтому обработчик Ctrl+V в приложении до них
    // не доходит. Пока пользователь в строке ввода, следим за номером изменения буфера (дешёвый
    // вызов без чтения содержимого) и приклеиваем картинки/файлы сами.

    private const uint CfBitmap = 2;
    private const uint CfDib = 8;
    private const uint CfHDrop = 15;

    [DllImport("user32.dll")]
    private static extern uint GetClipboardSequenceNumber();

    [DllImport("user32.dll")]
    private static extern bool IsClipboardFormatAvailable(uint format);

    private static uint ClipboardSequence
    {
        get => DesktopSessionScope.Current.ClipboardSequence;
        set => DesktopSessionScope.Current.ClipboardSequence = value;
    }

    /// <summary>Запоминает текущее состояние буфера: уже скопированное до ввода не приклеиваем.</summary>
    public static void WatchClipboardFromNow()
    {
        if (OperatingSystem.IsWindows())
            ClipboardSequence = GetClipboardSequenceNumber();
    }

    /// <summary>
    /// Проверяет, не скопировали ли картинку или файлы, и прикрепляет их. Текст не трогаем —
    /// его вставляет сам терминал по Ctrl+V.
    /// </summary>
    public static bool PollClipboard(out string message)
    {
        message = string.Empty;
        if (!OperatingSystem.IsWindows())
            return false;

        var sequence = GetClipboardSequenceNumber();
        if (sequence == ClipboardSequence)
            return false;
        ClipboardSequence = sequence;

        // Только картинка или список файлов: обычный текст — не наше дело.
        if (!IsClipboardFormatAvailable(CfDib) && !IsClipboardFormatAvailable(CfBitmap) &&
            !IsClipboardFormatAvailable(CfHDrop))
            return false;

        var before = Pending.Count;
        var (text, note) = PasteFromClipboard();
        // Вставка той же картинки через Ctrl+V меняет номер буфера — запоминаем новый, чтобы не ловить её снова.
        ClipboardSequence = GetClipboardSequenceNumber();
        if (text is not null || Pending.Count == before)
        {
            // Дубликат: файл уже прикреплён раньше — сообщаем, но второй раз не добавляем.
            message = Pending.Count > 0 ? "Уже прикреплено: " + Describe() : (note ?? string.Empty);
            return Pending.Count > before;
        }

        message = note ?? "Прикреплено: " + string.Join(", ", Pending.Skip(before).Select(a => a.FileName));
        return true;
    }

    [GeneratedRegex("file:///[^\\s\"]+")]
    private static partial Regex FileUri();

    [GeneratedRegex("\"([^\"]+\\.[A-Za-z0-9]{1,8})\"")]
    private static partial Regex QuotedPath();

    [GeneratedRegex("(?:^|\\s)@(\"[^\"]+\"|\\S+)")]
    private static partial Regex AtPath();

    [GeneratedRegex("(?<![\\w\"])([A-Za-z]:\\\\[^\\s\"]+\\.[A-Za-z0-9]{1,8})")]
    private static partial Regex BarePath();
}
