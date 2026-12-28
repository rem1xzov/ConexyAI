using System.Diagnostics;
using System.Text;
using System.Text.Json;
using System.Text.RegularExpressions;
using ConexyAI.Configuration;
using ConexyAI.Contract;
using ConexyAI.Hub;
using ConexyAI.Model;
using ConexyAI.Repository;
using ConexyAI.Service.Device;
using ConexyAI.Service.Office;
using ConexyAI.Service.Prompts;
using ConexyAI.Service.Web;
using Microsoft.AspNetCore.SignalR;
using Microsoft.Extensions.Options;

namespace ConexyAI.Service;

public partial class ConexyAgentRunner
{
    private List<object>? _extendedTools;
    private const string Expand = "expand_tools";
    private const string CompactCode = """
        Ты ConexyAI Coder. Выполни задачу в проекте, соблюдай явные ограничения и правила проекта.
        Работай сразу инструментами без промежуточного пересказа, не дублируй код в ответе. Отвечай на языке запроса.
        В одном вызове модели группируй независимые чтения, затем независимые правки. Читай только нужные файлы и примеры. Проверь публичный контракт, импорты и граничные случаи. Для поиска используй grep и glob.
        В edit передавай минимальную уникальную замену без лишних строк контекста, для новых файлов используй write. Не читай и не редактируй файлы через shell или скрипты. Редактор сохраняет CRLF и LF автоматически. Сохраняй стиль, отступы и переводы строк. Не меняй чужие правки. Исправляй только причину. Не расширяй API и не добавляй зависимости, документацию или рефакторинг вне задачи. Если готовый тест покрывает регрессию, используй его без дублирования. Для сложной работы веди краткий план. После проверки не переписывай файлы целиком ради мелких исправлений. Проверяй связанные случаи вместе. Не дублируй готовые тесты временными скриптами.
        После правок выполни run_tests или подходящую проверку. Используй get_diagnostics для типов и сборки. Если нет тестов, проверь поведение напрямую. Не повторяй успешную проверку без новых изменений. При ошибке исправь первопричину и перепроверь. После двух одинаковых отказов смени подход.
        После успешных проверок завершай сразу, без косметических правок. Если не нужен подробный ответ, в 1–3 предложениях сообщи результат, фактические проверки, оставшиеся ограничения. Не объявляй непроверенное успешным.
        """;

    internal static bool FocusedCode(ConexyJob j) =>
        j.ModelType == ConexyModelType.ConexyCoder && !j.UseDevice && !j.UsePhone && !j.Orchestra &&
        j.GoalId == null && !j.PodDelegation && j.Attachments is not { Count: > 0 } &&
        j.McpServers is not { Count: > 0 } && j.GitHubRepo == null &&
        !Regex.IsMatch(j.Prompt, @"https?://|github|сайт|браузер|презентац|документ|\bигр[ауые]|дизайн|frontend|web.?app|\bui\b|скриншот|\.pdf|\.docx|\.xlsx|\.pptx|деплой", RegexOptions.IgnoreCase) &&
        Regex.IsMatch(j.Prompt, @"\.(?:[cm]?js|tsx?|jsx|cs|py|rb|go|rs|java|cpp|php|kt|sql)\b|\b(?:cli|api|код|рефакторинг|тесты|функци[яию]|метод|баг|bug|refactor|backend|unit tests?)\b", RegexOptions.IgnoreCase);

    internal static string ReduceCodePrompt(string system)
    {
        if (!system.Contains(WorkerSystemPrompt, StringComparison.Ordinal)) return system;
        var safety = WorkerCharter[WorkerCharter.IndexOf("## Безопасность", StringComparison.Ordinal)..];
        return system.Replace(WorkerSystemPrompt, CompactCode + "\n" + safety, StringComparison.Ordinal);
    }

    // Only the top-level description changes. Argument schemas and validation stay identical.
    internal static object ShortSchema(object schema, string name)
    {
        var description = name switch
        {
            "read" => "Read project text. Use returned cursor for more.",
            "write" => "Create a file or deliberately replace its entire content.",
            "edit" => "Pass file_path, old_string and new_string. Replace one unique literal fragment from a previous read. Preserve whitespace.",
            "apply_patch" => "Apply git unified diff with numbered @@ -start,count +start,count @@ hunks.",
            "grep" => "Search project file contents. Prefer identifiers.",
            "glob" => "Find project paths by glob.",
            "workspace_list_files" => "List workspace files.",
            "run_tests" => "Run project tests. Omit command for autodetection.",
            "get_diagnostics" => "Check compilation, types or lint.",
            "todo_write" => "Replace the plan. Use only for complex work.",
            _ => null
        };
        if (description == null) return schema;
        var node = System.Text.Json.JsonSerializer.SerializeToNode(schema)!;
        node["function"]!["description"] = description;
        return node;
    }

    internal static bool CoreCodeTool(string name) => name is
        "read" or "edit" or "write" or "glob" or "grep" or "bash" or "run_tests" or
        "get_diagnostics" or "todo_write" or "code_intelligence" or "ask_user";

    private void FocusTools()
    {
        var core = new List<object>();
        var deferred = new List<string>();
        foreach (var schema in _tools)
        {
            var name = ToolName(schema);
            if (!CoreCodeTool(name))
                deferred.Add(name);
            else core.Add(ShortSchema(schema, name));
        }
        if (deferred.Count == 0) { _tools = core; return; }
        _extendedTools = _tools;
        core.Add(Function(Expand, "Load additional tools on demand: " + string.Join(", ", deferred),
            new { type = "object", properties = new { }, additionalProperties = false }));
        _tools = core;
    }
}
