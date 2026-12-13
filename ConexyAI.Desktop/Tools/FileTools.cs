using System.Text;

namespace ConexyAI.Desktop.Tools;

/// <summary>file_read / file_write / file_patch / workspace_list_files.</summary>
public sealed class FileTools
{
    // TOKEN_ECONOMY: 200k символов — это ~50k токенов за одно чтение, и они пересылаются на каждом шаге.
    // Теперь чтение постраничное: 400 строк / 24k символов за раз, дальше — offset/limit.
    internal const int MaxReadChars = 50_000;   // HARNESS: 50 KiB на один вызов read
    internal const int DefaultReadLines = 2_000; // HARNESS: default = max
    internal const int MaxReadLines = 2_000;
    internal const long MaxReadBytes = 5_000_000;
    internal const int MaxListEntries = 500;

    internal static readonly HashSet<string> IgnoredDirs = new(StringComparer.OrdinalIgnoreCase)
    {
        ".git", "node_modules", "bin", "obj", ".vs", ".idea", "dist", "__pycache__", ".venv", "target",
    };

    private static readonly UTF8Encoding Utf8NoBom = new(false);

    private readonly PathGuard _guard;
    private readonly ICommandApprover? _approver;

    public FileTools(PathGuard guard, ICommandApprover? approver = null)
    {
        _guard = guard;
        _approver = approver;
    }

    public ToolResult Read(ToolArgs args)
    {
        var path = _guard.Resolve(args.Required("path", "file_read"));
        if (Directory.Exists(path))
            throw new ToolException($"'{args.Str("path")}' — папка, а не файл. Используй workspace_list_files.");
        if (!File.Exists(path))
            throw new ToolException($"Файл '{args.Str("path")}' не найден.");
        if (new FileInfo(path).Length > MaxReadBytes)
            throw new ToolException("Файл слишком большой для чтения целиком. Используй grep или str_replace_editor view с view_range.");

        var text = File.ReadAllText(path);
        if (text.Contains('\0'))
            throw new ToolException("Похоже на двоичный файл — читать как текст нельзя.");

        var lines = text.Split('\n');
        var offset = Math.Max(0, args.Int("offset") ?? 0);
        var limit = Math.Clamp(args.Int("limit") ?? DefaultReadLines, 1, MaxReadLines);

        // Файл влезает целиком — отдаём как есть.
        if (offset == 0 && lines.Length <= limit && text.Length <= MaxReadChars)
            return ToolResult.Ok(text);

        if (offset >= lines.Length && lines.Length > 1)
            throw new ToolException($"offset {offset} за концом файла ({lines.Length} строк). Укажи offset от 0 до {lines.Length - 1}.");

        var end = Math.Min(lines.Length, offset + limit);
        var body = string.Join('\n', lines.Skip(offset).Take(end - offset));
        var cutByChars = body.Length > MaxReadChars;
        if (cutByChars)
            body = body[..MaxReadChars];

        var note = new StringBuilder();
        note.Append("\n[... строки ").Append(offset + 1).Append('–').Append(end)
            .Append(" из ").Append(lines.Length);
        if (cutByChars)
            note.Append(", обрезано по размеру");
        if (end < lines.Length)
            note.Append("; дальше: offset=").Append(end).Append(", limit=").Append(limit);
        note.Append(" ...]");
        return ToolResult.Ok(body + note);
    }

    public async Task<ToolResult> WriteAsync(ToolArgs args, CancellationToken ct)
    {
        var path = await WriteGate.ResolveWriteAsync(_guard, args, "file_write", _approver, ct);
        // WRITE_INTEGRITY: раньше отсутствующий content молча означал пустой файл — так и терялось
        // содержимое, если tool-call пришёл обрезанным или с другим именем поля.
        var content = args.Str("content")
            ?? throw new ToolException(
                "file_write требует content. Если нужно изменить часть файла — используй edit или apply_patch.");

        // CHUNKED_WRITE: большой файл пишется частями. Один вызов на 26 КБ не влезает в лимит вывода модели
        // (MaxTokens), аргумент обрезается, и агент повторяет его по кругу. append — штатный способ.
        if (args.Bool("append") == true)
        {
            Directory.CreateDirectory(Path.GetDirectoryName(path)!);
            File.AppendAllText(path, content, Utf8NoBom);
            return ToolResult.Ok($"Appended {content.Length} chars to '{args.Str("path")}'.");
        }

        if (File.Exists(path))
        {
            // SHRINK_GUARD: полная замена непустого файла на заметно меньший текст (или на пустой) —
            // самая частая форма случайной потери работы. Это не запрет, а требование явного намерения:
            // точечная правка сохраняет остальное файла, а намеренная замена передаёт overwrite=true.
            var existing = File.ReadAllText(path);
            if (args.Bool("overwrite") != true && existing.Length > 0)
            {
                if (content.Length == 0)
                    throw new ToolException(
                        $"'{args.Str("path")}' не пуст: пустой content стёр бы всё содержимое. " +
                        "Для изменения части файла — edit/apply_patch; удаление — командой в терминале (она спросит подтверждение). " +
                        "Если замена на пустой файл действительно нужна, передай overwrite=true.");

                if (existing.Length > 2_000 && content.Length * 4 < existing.Length)
                    throw new ToolException(
                        $"Новый content для '{args.Str("path")}' — {content.Length} символов против {existing.Length}: " +
                        "четверть файла или меньше. Похоже на обрезанный ответ или на намерение переписать файл почти целиком. " +
                        "Исправь нужный фрагмент через edit/apply_patch; если полная замена — передай overwrite=true.");
            }
        }

        Directory.CreateDirectory(Path.GetDirectoryName(path)!);
        // ATOMIC_WRITE: временный файл + замена. Оборванная запись не оставит половину файла на диске.
        WriteAtomic(path, content);
        return ToolResult.Ok($"File '{args.Str("path")}' written.");
    }

    /// <summary>Пишет через временный файл рядом с целевым, затем заменяет его — запись либо есть целиком, либо нет.</summary>
    private static void WriteAtomic(string path, string content)
    {
        var temp = path + ".conexy-" + Guid.NewGuid().ToString("N")[..8];
        var bom = File.Exists(path) && HasUtf8Bom(path);
        try
        {
            File.WriteAllText(temp, content, bom ? new UTF8Encoding(true) : Utf8NoBom);
            File.Move(temp, path, overwrite: true);
        }
        finally
        {
            try { if (File.Exists(temp)) File.Delete(temp); }
            catch (IOException) { }
            catch (UnauthorizedAccessException) { }
        }
    }

    public async Task<ToolResult> PatchAsync(ToolArgs args, CancellationToken ct)
    {
        var path = await WriteGate.ResolveWriteAsync(_guard, args, "file_patch", _approver, ct);
        var search = args.Required("search_block", "file_patch");
        var replace = args.Str("replace_block") ?? string.Empty;
        if (!File.Exists(path))
            throw new ToolException($"Файл '{args.Str("path")}' не найден.");

        var original = File.ReadAllText(path);
        var updated = ReplaceUnique(original, search, replace, args.Str("path")!);
        WriteText(path, updated);
        return ToolResult.Ok($"Patched '{args.Str("path")}'.");
    }

    /// <summary>Пишет UTF-8, сохраняя BOM, если он был у файла (иначе правка даёт лишний diff в первой строке).</summary>
    internal static void WriteText(string path, string content) =>
        File.WriteAllText(path, content, HasUtf8Bom(path) ? new UTF8Encoding(true) : Utf8NoBom);

    private static bool HasUtf8Bom(string path)
    {
        if (!File.Exists(path))
            return false;
        Span<byte> head = stackalloc byte[3];
        using var stream = File.OpenRead(path);
        return stream.Read(head) == 3 && head[0] == 0xEF && head[1] == 0xBB && head[2] == 0xBF;
    }

    /// <summary>Приводит переводы строк вставки к стилю файла, чтобы не получить смесь CRLF и LF.</summary>
    private static string MatchLineEndings(string text, string replace)
    {
        var lf = replace.Replace("\r\n", "\n");
        return text.Contains("\r\n") ? lf.Replace("\n", "\r\n") : lf;
    }

    /// <summary>Заменяет ровно одно вхождение; допускает расхождение в окончаниях строк (CRLF/LF).</summary>
    internal static string ReplaceUnique(string text, string search, string replace, string label)
    {
        var count = CountOccurrences(text, search);
        if (count == 1)
            return ReplaceFirst(text, search, MatchLineEndings(text, replace));
        if (count > 1)
            throw new ToolException($"Блок найден {count} раз в '{label}' — добавь контекста, чтобы он был уникальным.");

        // Файл с CRLF, а модель прислала LF (или наоборот).
        if (text.Contains("\r\n") && !search.Contains("\r\n"))
        {
            var crlfSearch = search.Replace("\n", "\r\n");
            var crlfCount = CountOccurrences(text, crlfSearch);
            if (crlfCount == 1)
                return ReplaceFirst(text, crlfSearch, MatchLineEndings(text, replace));
            if (crlfCount > 1)
                throw new ToolException($"Блок найден {crlfCount} раз в '{label}' — добавь контекста, чтобы он был уникальным.");
        }

        throw new ToolException($"Блок не найден в '{label}'. Перечитай файл (file_read) и повтори с точным текстом.");
    }

    public ToolResult List(ToolArgs args)
    {
        var dir = string.IsNullOrWhiteSpace(args.Str("path")) ? _guard.Root : _guard.Resolve(args.Str("path"));
        if (!Directory.Exists(dir))
            throw new ToolException($"Папка '{args.Str("path")}' не найдена.");

        var files = new List<string>();
        Walk(dir, files);
        if (files.Count == 0)
            return ToolResult.Ok("Workspace is empty.");

        files.Sort(StringComparer.Ordinal);
        var text = string.Join("\n", files);
        return ToolResult.Ok(files.Count >= MaxListEntries ? text + "\n… (список обрезан)" : text);
    }

    private void Walk(string dir, List<string> files)
    {
        if (files.Count >= MaxListEntries)
            return;

        foreach (var entry in Directory.EnumerateFileSystemEntries(dir))
        {
            if (files.Count >= MaxListEntries)
                return;

            var name = Path.GetFileName(entry);
            if (Directory.Exists(entry))
            {
                if (IgnoredDirs.Contains(name) || new DirectoryInfo(entry).LinkTarget is not null)
                    continue;
                Walk(entry, files);
            }
            else
            {
                files.Add(_guard.Relative(entry));
            }
        }
    }

    private static int CountOccurrences(string text, string value)
    {
        if (value.Length == 0)
            return 0;
        int count = 0, index = 0;
        while ((index = text.IndexOf(value, index, StringComparison.Ordinal)) >= 0)
        {
            count++;
            index += value.Length;
        }
        return count;
    }

    private static string ReplaceFirst(string text, string search, string replace)
    {
        var index = text.IndexOf(search, StringComparison.Ordinal);
        return string.Concat(text.AsSpan(0, index), replace, text.AsSpan(index + search.Length));
    }
}
