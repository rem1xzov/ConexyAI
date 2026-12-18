using System.Text.Json;
using System.Text.RegularExpressions;
using ConexyAI.Contract;
using ConexyAI.Service.Device;

namespace ConexyAI.Service;

/// <summary>Where a Pod prompt looks for data owned by the user's connected Google account.</summary>
[Flags]
public enum PodGoogleIntent
{
    None = 0,
    Mail = 1,
    Calendar = 2,
    Docs = 4
}

/// <summary>
/// The read-only desktop Google tools a Pod is allowed to use. Sending, downloading and
/// attachment tools stay outside Pods: a Pod may read the owner's data to answer, never act on it.
/// </summary>
public static class PodDesktopGoogle
{
    public const string GmailSearch = "local__google__gmail_search";
    public const string GmailRead = "local__google__gmail_read";
    public const string CalendarEvents = "local__google__calendar_events";
    public const string DriveSearch = "local__google__drive_search";
    public const string DriveRead = "local__google__drive_read";

    public static readonly IReadOnlyList<string> ReadOnlyTools =
    [
        GmailSearch, GmailRead, CalendarEvents, DriveSearch, DriveRead
    ];

    private static readonly HashSet<string> Allowed = new(ReadOnlyTools, StringComparer.Ordinal);

    public static bool IsReadOnlyTool(string? name) => name is not null && Allowed.Contains(name);

    /// <summary>The tools actually offered by the currently active desktop device, filtered to read-only Google.</summary>
    public static IReadOnlyList<DeviceToolSpec> Available(IDeviceToolBridge? bridge, Guid owner)
    {
        var tools = bridge?.GetTools(owner);
        if (tools is null || tools.Count == 0) return Array.Empty<DeviceToolSpec>();
        var seen = new HashSet<string>(StringComparer.Ordinal);
        return tools
            .Where(t => t is not null && IsReadOnlyTool(t.Name) && seen.Add(t.Name!))
            .Select(t => t!)
            .ToList();
    }

    /// <summary>Connected sources represented by the available read-only tools.</summary>
    public static IReadOnlyList<string> Sources(IEnumerable<DeviceToolSpec>? tools)
    {
        var names = (tools ?? Array.Empty<DeviceToolSpec>())
            .Select(t => t.Name)
            .Where(n => n is not null)
            .ToHashSet(StringComparer.Ordinal);
        var sources = new List<string>();
        if (names.Contains(GmailSearch) || names.Contains(GmailRead)) sources.Add("gmail");
        if (names.Contains(CalendarEvents)) sources.Add("calendar");
        if (names.Contains(DriveSearch) || names.Contains(DriveRead)) sources.Add("docs");
        return sources;
    }

    /// <summary>OpenAI-style function tool built from the desktop-provided schema (sanitized upstream).</summary>
    public static object ToolSchema(DeviceToolSpec spec)
    {
        object parameters = spec.InputSchema is { ValueKind: JsonValueKind.Object } schema
            ? schema
            : new { type = "object", properties = new { } };
        return new
        {
            type = "function",
            function = new
            {
                name = spec.Name,
                description = string.IsNullOrWhiteSpace(spec.Description) ? "Read-only Google data." : spec.Description,
                parameters
            }
        };
    }
}

public static class PodGoogleIntentDetector
{
    // "почт" alone would match "почти", so the mail stems are explicit.
    private static readonly string[] MailStems =
        ["почту", "почты", "почте", "почта", "почтой", "почтов", "письм", "входящ", "mail", "gmail", "inbox", "email", "имейл", "емейл"];
    private static readonly string[] CalendarStems =
        ["календар", "встреч", "событ", "calendar", "meeting", "appointment"];
    private static readonly string[] DocsStems =
        ["документ", "docs", "drive", "google doc", "гугл док", "гугл-док", "таблиц", "презентац"];

    // Mentioning an email draft or asking how Gmail works is not a request to read someone's
    // inbox. This gate is for automatic reads; read-only sources can also be chosen explicitly.
    private static readonly string[] ReadMailStems =
        ["проверь", "проверить", "посмотр", "глян", "покаж", "показыв", "прочит", "читай",
         "найди", "поищи", "пришл", "приходил", "получил", "получен", "ново", "новы", "непрочит",
         "кто писал", "что в ", "что на ", "что у меня", "какие письма", "сколько писем",
         "check", "read", "show", "search", "find", "list", "latest", "what's in", "what is in",
         "did i get", "did i receive", "any new", "who emailed"];
    private static readonly string[] NoAutoMail =
        ["не провер", "не смотри", "не читай", "не открывай", "не заходи", "не используй", "не надо",
         "не нужно", "без доступа", "don't ", "do not ", "without checking", "without reading",
         "как подключ", "как настро", "как провер", "как мне провер", "how do i", "how to", "how can i"];

    public static PodGoogleIntent Detect(string? text)
    {
        if (string.IsNullOrWhiteSpace(text)) return PodGoogleIntent.None;
        var lower = text.ToLowerInvariant();
        var intent = PodGoogleIntent.None;
        if (MailStems.Any(lower.Contains) && !NoAutoMail.Any(lower.Contains) &&
            (ReadMailStems.Any(lower.Contains) || lower.Trim() is "почта" or "gmail" or "inbox"))
            intent |= PodGoogleIntent.Mail;
        if (CalendarStems.Any(lower.Contains)) intent |= PodGoogleIntent.Calendar;
        if (DocsStems.Any(lower.Contains)) intent |= PodGoogleIntent.Docs;
        return intent;
    }

    public static IReadOnlyList<string> Sources(PodGoogleIntent intent)
    {
        var sources = new List<string>();
        if (intent.HasFlag(PodGoogleIntent.Mail)) sources.Add("gmail");
        if (intent.HasFlag(PodGoogleIntent.Calendar)) sources.Add("calendar");
        if (intent.HasFlag(PodGoogleIntent.Docs)) sources.Add("docs");
        return sources;
    }

    public static string Label(string source) => source switch
    {
        "gmail" => "Gmail (inbox)",
        "calendar" => "Google Calendar",
        "docs" => "Google Drive",
        _ => source
    };

    /// <summary>
    /// Auto-fetch arguments for the immediate "look at my mail/calendar/docs" request. An empty
    /// Gmail query is the desktop connector's "latest inbox messages" mode.
    /// </summary>
    public static (string Tool, string ArgumentsJson)? AutoFetch(string source, string prompt) => source switch
    {
        "gmail" => (PodDesktopGoogle.GmailSearch, JsonSerializer.Serialize(new { query = "", max_results = 10 })),
        "calendar" => (PodDesktopGoogle.CalendarEvents, JsonSerializer.Serialize(new { days_ahead = 7, days_back = 0 })),
        "docs" => (PodDesktopGoogle.DriveSearch, JsonSerializer.Serialize(new { query = DriveQuery(prompt), max_results = 10 })),
        _ => null
    };

    private static readonly HashSet<string> DocsStopWords = new(StringComparer.Ordinal)
    {
        "посмотри", "проверь", "найди", "покажи", "открой", "прочитай", "что", "там", "какие", "какой",
        "мои", "мой", "мою", "моих", "моём", "моем", "мне", "пожалуйста", "документ", "документы",
        "документах", "документа", "гугл", "google", "drive", "docs", "файл", "файлы", "файлах", "есть"
    };

    private static string DriveQuery(string prompt)
    {
        var words = Regex.Matches(prompt.ToLowerInvariant(), @"[\p{L}\p{N}_-]{3,}")
            .Select(m => m.Value)
            .Where(w => !DocsStopWords.Contains(w))
            .Distinct()
            .Take(6)
            .ToList();
        return words.Count == 0 ? "документ" : string.Join(' ', words);
    }
}

/// <summary>Schemas for the Pod's own tool that starts Coder/Cowork through the agent pipeline.</summary>
public static class PodAgentTool
{
    public const string Name = "run_agent";

    public static object Schema() => new
    {
        type = "function",
        function = new
        {
            name = Name,
            description =
                "Run a Conexy agent on the server and wait for its result. Use agent='coder' for coding, " +
                "files, sandbox and project work; use agent='cowork' for research, documents and analysis. " +
                "Call it when the owner explicitly asks for an agent or when the task clearly needs one. " +
                "You may call it more than once, including different agents. Never claim an agent finished " +
                "unless this tool returns a completed result.",
            parameters = new
            {
                type = "object",
                properties = new
                {
                    agent = new
                    {
                        type = "string",
                        @enum = new[] { "coder", "cowork" },
                        description = "coder — coding/files/sandbox; cowork — research/documents."
                    },
                    task = new
                    {
                        type = "string",
                        description = "Self-contained task for the agent, including all context it needs."
                    }
                },
                required = new[] { "agent", "task" },
                additionalProperties = false
            }
        }
    };
}
