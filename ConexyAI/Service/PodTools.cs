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

    public static PodGoogleIntent SourceForTool(string? name) => name switch
    {
        GmailSearch or GmailRead => PodGoogleIntent.Mail,
        CalendarEvents => PodGoogleIntent.Calendar,
        DriveSearch or DriveRead => PodGoogleIntent.Docs,
        _ => PodGoogleIntent.None
    };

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
    // This is a conservative shortcut for first-party chat, not a classifier over model
    // output/history. Accept a direct read or data question followed by its source. A source
    // word elsewhere (a subject, a filename, a feature request, etc.) is not authorization.
    private static Regex Rule(string pattern) => new(pattern,
        RegexOptions.CultureInvariant | RegexOptions.IgnoreCase | RegexOptions.NonBacktracking);

    private static readonly Regex DoNotInfer = Rule(
        @"\b(?:не|без|нельзя|никогда|запрещаю|необязательно|without|never|not|don['’]t|shouldn['’]t|instead of|" +
        @"как (?:подключ|настро|провер)\w*|how to|how (?:do|can|should) i|setup|settings?|configuration|integration|" +
        @"настройк\w*|подключени\w*|интеграци\w*|инструкци\w*|макет\w*|реализаци\w*|на ошибки|грамматик\w*|" +
        @"mockup|component|implementation|tutorial|sdk|api)\b");
    private static readonly Regex Lead = Rule(
        @"^(?:(?:пожалуйста|please|можешь(?: ли ты)?|можете(?: ли вы)?|(?:can|could|would) you)[ ,]+){0,3}");
    private static readonly Regex Read = Rule(
        @"^(?:провер(?:ь(?:те)?|ить)|посмотр(?:и(?:те)?|еть)|глянь(?:те)?|покаж(?:и(?:те)?|и мне)|показать|" +
        @"прочит(?:ай(?:те)?|ать)|читай(?:те)?|поищи(?:те)?|най(?:ди(?:те)?|ти)|откр(?:ой(?:те)?|ыть)|" +
        @"поискать|check|read|show(?: me)?|open|list|search|find|summari[sz]e|look (?:at|in|through))\b[ ,]+");
    private static readonly Regex Question = Rule(
        @"^(?:(?:что (?:нового )?(?:у меня )?(?:на|в)|что (?:сегодня|завтра) (?:на|в)|" +
        @"(?:есть|нет|были|пришли|приходили)(?: ли)?(?: у меня)?|какие(?: у меня)?|сколько(?: у меня)?|" +
        @"когда (?:у меня|моя)|what(?:['’]s| is) (?:in|on)|what (?:is|are) my|do i have(?: any)?|" +
        @"did i (?:get|receive)(?: any)?|are there(?: any)?|any)\s+)");
    private static readonly Regex Mail = Rule(
        @"^(?:(?:мо[юияйе]|моем|моей|мне|новы[ех]|новое|свежи[ех]|последни[ех]|непрочитанн(?:ые|ых)|" +
        @"в|на|у|my|the|any|new|latest|recent|unread)\s+){0,5}" +
        @"(?:почт[ауеы]|входящи[ех]|письм[ао]|писем|gmail|e-?mails?|inbox|mailbox|mail)\b");
    private static readonly Regex Calendar = Rule(
        @"^(?:(?:в|на|in|on|my|the|мо[ийеюя]|моем|моей|ближайшие|следующая|следующую|upcoming|next)\s+){0,5}" +
        @"(?:(?:google\s+|гугл[- ])?(?:calendar|календар[ьеяю])|встреч(?:а|и|у)|meetings?|appointments?)\b");
    private static readonly Regex Documents = Rule(
        @"^(?:(?:на|в|in|on|my|the|мой|моем|моих|мою)\s+){0,4}" +
        @"(?:(?:google|гугл)[- ](?:docs?|drive|documents?|диск[аеу]?|док(?:умент)?[ыах]*)|" +
        @"(?:мои|мой|моих|мой подключенный|my|connected)\s+(?:документ(?:ы|ах)?|documents?)|" +
        @"(?:файл(?:ы)?|документ(?:ы)?|files?|documents?)\s+(?:в|на|in|on)\s+(?:google|гугл)[- ](?:drive|docs|диск[ае]?))\b");
    private static readonly Regex More = Rule(@"^\s*(?:и|and)\s+");
    private static readonly Regex NamedOrPersonal = Rule(@"\b(?:gmail|google|гугл|my|мо[еийюя]|моем|моей|моих)\b");
    private static readonly Regex DataTail = Rule(
        @"^(?:[?!. ]*$|\s+(?:(?:на|за)\s+)?(?:сегодня|завтра|вчера|недел[юи]|последни[ейх]|утро|вечер|today|tomorrow|yesterday|this week|please|пожалуйста)\b)");
    private static readonly Regex NoReadAction = Rule(
        @"\b(?:не\s+(?:надо\s+|нужно\s+)?(?:смотр|чит|прове|откр|использ|заход|трога|ищи|поищ)\w*|" +
        @"(?:без|without)\s+(?:доступа|чтения|проверки|opening|reading|checking|using)|" +
        @"(?:do not|don['’]t|never)\s+(?:open|read|check|use|search|access|fetch|look))\b");

    // A broad hint can *remove* delegation but can never *grant* connector access. This keeps
    // an indirect/ambiguous request from taking a second, persistent path to Google.
    private static readonly Regex PrivateSourceHint = Rule(
        @"\b(?:gmail|google[- ](?:docs?|drive|calendar)|гугл[- ](?:диск\w*|док\w*|календар\w*)|" +
        @"календар[ьеяю]|calendar|inbox|e-?mails?|mailbox|почт[ауеы]|входящи[ех]|письм[ао]|писем|" +
        @"(?:my|мо[ийеяю]|моих|моем)\s+(?:документ\w*|встреч\w*|meetings?|documents?|mail))\b");

    public static bool MayInvolveGoogle(string? text) => !string.IsNullOrWhiteSpace(text) && PrivateSourceHint.IsMatch(text);

    public static bool RefusesRead(string? text) => !string.IsNullOrWhiteSpace(text) && NoReadAction.IsMatch(text);

    public static PodGoogleIntent Detect(string? text)
    {
        if (string.IsNullOrWhiteSpace(text)) return PodGoogleIntent.None;
        var phrase = text.Trim().Replace('ё', 'е');
        // A mixed prohibition/permission is ambiguous: prefer an explicit source selection
        // or a new, unambiguous request rather than guessing which account to open.
        if (DoNotInfer.IsMatch(phrase)) return PodGoogleIntent.None;
        phrase = phrase[Lead.Match(phrase).Length..];
        var head = Read.Match(phrase);
        if (head.Success) phrase = phrase[head.Length..];
        var question = Question.Match(phrase);
        if (question.Success) phrase = phrase[question.Length..];
        if (!head.Success && !question.Success) return PodGoogleIntent.None;
        var intent = PodGoogleIntent.None;
        for (var n = 0; n < 3; n++)
        {
            var match = Mail.Match(phrase);
            var source = PodGoogleIntent.Mail;
            if (!match.Success) { match = Calendar.Match(phrase); source = PodGoogleIntent.Calendar; }
            if (!match.Success) { match = Documents.Match(phrase); source = PodGoogleIntent.Docs; }
            if (!match.Success) break;
            var tail = phrase[match.Length..];
            var next = More.Match(tail);
            // Do not turn "check email grammar" or "what meetings are useful for designers"
            // into access to a personal account. Unqualified source names allow a bare command
            // or conventional time range; broader queries need an explicit account reference.
            if (!next.Success && !DataTail.IsMatch(tail) && !NamedOrPersonal.IsMatch(match.Value)) break;
            intent |= source;
            phrase = tail;
            if (!next.Success) break;
            phrase = phrase[next.Length..];
        }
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
                "The server passes the complete current owner request, not Pod history or a model-written handoff. " +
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
                    }
                },
                required = new[] { "agent" },
                additionalProperties = false
            }
        }
    };
}
