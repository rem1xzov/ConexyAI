using System.Text;

namespace ConexyAI.Desktop.Tools;

/// <summary>str_replace_editor: view | create | str_replace | insert | undo.</summary>
public sealed class EditorTool
{
    private static readonly UTF8Encoding Utf8NoBom = new(false);

    private readonly PathGuard _guard;
    private readonly FileTools _files;
    private readonly ICommandApprover? _approver;
    // Последняя версия файла до правки — для undo (в памяти, на время сессии).
    private readonly Dictionary<string, string?> _undo = new();

    public EditorTool(PathGuard guard, FileTools files, ICommandApprover? approver = null)
    {
        _guard = guard;
        _files = files;
        _approver = approver;
    }

    public async Task<ToolResult> RunAsync(ToolArgs args, CancellationToken ct)
    {
        var command = args.Required("command", "str_replace_editor");
        var rawPath = args.Required("path", "str_replace_editor");

        return command switch
        {
            "view" => View(rawPath, args),
            "create" => await CreateAsync(rawPath, args, ct),
            "str_replace" => await StrReplaceAsync(rawPath, args, ct),
            "insert" => await InsertAsync(rawPath, args, ct),
            "undo" => Undo(rawPath),
            _ => throw new ToolException($"Неизвестная команда '{command}'. Допустимо: view, create, str_replace, insert, undo."),
        };
    }

    private ToolResult View(string rawPath, ToolArgs args)
    {
        var path = _guard.Resolve(rawPath);
        if (Directory.Exists(path))
            return _files.List(ToolArgs.Parse($"{{\"path\":{System.Text.Json.JsonSerializer.Serialize(rawPath)}}}"));
        if (!File.Exists(path))
            throw new ToolException($"Файл '{rawPath}' не найден.");

        var lines = File.ReadAllText(path).Replace("\r\n", "\n").Split('\n');
        int from = 1, to = lines.Length;
        if (args.IntArray("view_range") is { Length: 2 } range)
        {
            from = Math.Max(1, range[0]);
            to = range[1] < 0 ? lines.Length : Math.Min(lines.Length, range[1]);
            if (from > to)
                throw new ToolException($"Неверный view_range: файл содержит {lines.Length} строк.");
        }

        var sb = new StringBuilder();
        for (var i = from; i <= to; i++)
            sb.Append(i.ToString().PadLeft(6)).Append('\t').AppendLine(lines[i - 1]);

        var text = sb.ToString();
        return ToolResult.Ok(text.Length > FileTools.MaxReadChars ? text[..FileTools.MaxReadChars] + "\n[... обрезано, используй view_range ...]" : text);
    }

    private async Task<ToolResult> CreateAsync(string rawPath, ToolArgs args, CancellationToken ct)
    {
        var path = await WriteGate.ResolveWriteAsync(_guard, args, "str_replace_editor", _approver, ct);
        if (File.Exists(path))
            throw new ToolException($"Файл '{rawPath}' уже существует. Для правки используй str_replace.");

        Directory.CreateDirectory(Path.GetDirectoryName(path)!);
        File.WriteAllText(path, args.Str("file_text") ?? string.Empty, Utf8NoBom);
        _undo[path] = null;
        return ToolResult.Ok($"File '{rawPath}' created.");
    }

    private async Task<ToolResult> StrReplaceAsync(string rawPath, ToolArgs args, CancellationToken ct)
    {
        var path = await WriteGate.ResolveWriteAsync(_guard, args, "str_replace_editor", _approver, ct);
        if (!File.Exists(path))
            throw new ToolException($"Файл '{rawPath}' не найден.");

        var oldStr = args.Required("old_str", "str_replace");
        var original = File.ReadAllText(path);
        var updated = FileTools.ReplaceUnique(original, oldStr, args.Str("new_str") ?? string.Empty, rawPath);
        _undo[path] = original;
        FileTools.WriteText(path, updated);
        return ToolResult.Ok($"Replaced in '{rawPath}'.");
    }

    private async Task<ToolResult> InsertAsync(string rawPath, ToolArgs args, CancellationToken ct)
    {
        var path = await WriteGate.ResolveWriteAsync(_guard, args, "str_replace_editor", _approver, ct);
        if (!File.Exists(path))
            throw new ToolException($"Файл '{rawPath}' не найден.");

        var original = File.ReadAllText(path);
        var eol = original.Contains("\r\n") ? "\r\n" : "\n";
        var lines = original.Replace("\r\n", "\n").Split('\n').ToList();
        var line = args.Int("insert_line") ?? throw new ToolException("insert requires 'insert_line'.");
        if (line < 0 || line > lines.Count)
            throw new ToolException($"insert_line {line} вне диапазона 0..{lines.Count}.");

        lines.InsertRange(line, (args.Str("new_str") ?? string.Empty).Replace("\r\n", "\n").Split('\n'));
        _undo[path] = original;
        FileTools.WriteText(path, string.Join(eol, lines));
        return ToolResult.Ok($"Inserted into '{rawPath}' after line {line}.");
    }

    private ToolResult Undo(string rawPath)
    {
        var path = _guard.ResolveForWrite(rawPath);
        if (!_undo.TryGetValue(path, out var previous))
            throw new ToolException($"Нет сохранённой версии '{rawPath}' для отката.");

        if (previous is null)
            File.Delete(path);
        else
            FileTools.WriteText(path, previous);
        _undo.Remove(path);
        return ToolResult.Ok($"Reverted '{rawPath}'.");
    }
}
