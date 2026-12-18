using System.Text.Json;

namespace ConexyAI.Service.Phone;

/// <summary>The only Android agent capability. No code, intents, paths, URLs or dynamic layouts.</summary>
public static class PhoneToolCatalog
{
    public const string Preview = "phone_widget_preview";
    public const int TitleLimit = 60, BodyLimit = 240;
    public static bool IsPhoneTool(string? name) => name == Preview;
    public static string Label(string _) => "Показываю предпросмотр виджета…";
    public static TimeSpan TimeoutFor(string _) => TimeSpan.FromMinutes(5);

    public static IReadOnlyList<object> Schemas() => new object[]
    {
        new {
            type = "function",
            function = new {
                name = Preview,
                description = "По просьбе пользователя показывает на телефоне предварительный вид текстовой карточки. Добавление на главный экран подтверждает сам пользователь в Android.",
                parameters = new {
                    type = "object", additionalProperties = false,
                    properties = new {
                        title = new { type = "string", minLength = 1, maxLength = TitleLimit },
                        body = new { type = "string", minLength = 1, maxLength = BodyLimit },
                        style = new { type = "string", @enum = new[] { "paper", "night", "mint" } }
                    },
                    required = new[] { "title", "body" }
                }
            }
        }
    };

    // Cap raw input before parsing. Reject, rather than strip, unknown fields and duplicates.
    public static bool TryNormalizeArguments(string tool, string? json, out string normalized, out string? error)
    {
        normalized = "{}";
        error = "Для виджета нужны только title (1–60), body (1–240) и необязательный style (paper, night или mint).";
        if (!IsPhoneTool(tool) || json is null || json.Length > 4096) return false;
        try
        {
            using var doc = JsonDocument.Parse(json, new JsonDocumentOptions { MaxDepth = 2 });
            if (doc.RootElement.ValueKind != JsonValueKind.Object) return false;
            var fields = new Dictionary<string, string>(StringComparer.Ordinal);
            foreach (var p in doc.RootElement.EnumerateObject())
            {
                if (p.Name is not ("title" or "body" or "style") || p.Value.ValueKind != JsonValueKind.String)
                    return false;
                var text = p.Value.GetString()!;
                if (p.Name == "style" && text is not ("paper" or "night" or "mint")) return false;
                if (text.Length > (p.Name == "body" ? BodyLimit : TitleLimit) || string.IsNullOrWhiteSpace(text)
                    || text.Any(c => (char.IsControl(c) && !(p.Name == "body" && c == '\n'))
                        || c is '\u061c' or '\u200e' or '\u200f' or >= '\u2028' and <= '\u202e' or >= '\u2066' and <= '\u2069')
                    || !fields.TryAdd(p.Name, text)) return false;
            }
            if (!fields.ContainsKey("title") || !fields.ContainsKey("body")) return false;
            normalized = JsonSerializer.Serialize(fields);
            error = null;
            return true;
        }
        catch (JsonException) { return false; }
        catch (InvalidOperationException) { return false; } // invalid Unicode escape in GetString()
    }
}
