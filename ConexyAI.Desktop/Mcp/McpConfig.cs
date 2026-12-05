using System.Text.Json;
using System.Text.Json.Serialization;
using System.Text.RegularExpressions;

namespace ConexyAI.Desktop.Mcp;

// MCP_OPENCODE: добавлено 2026-12-05 — формат конфигов как у OpenCode: type local/remote, url+headers
// для удалённых серверов (нативный Streamable HTTP, без моста mcp-remote), command массивом, {env:NAME}.
// Старый формат Claude Desktop (command строкой + args/env) продолжает читаться и писаться.

[JsonConverter(typeof(McpServerEntryConverter))]
public sealed partial class McpServerEntry
{
    /// <summary>Команда локального (stdio) сервера. Для удалённого пустая — см. <see cref="Url"/>.</summary>
    public string Command { get; set; } = string.Empty;

    public List<string>? Args { get; set; }

    public Dictionary<string, string>? Env { get; set; }

    /// <summary>Адрес удалённого MCP-сервера (Streamable HTTP). Есть адрес — сервер удалённый.</summary>
    public string? Url { get; set; }

    /// <summary>
    /// Заголовки удалённого сервера (например Authorization: Bearer ${secret:TOKEN}).
    /// Имена HTTP-заголовков регистронезависимы (RFC 9110) — словарь тоже, иначе «authorization:»
    /// в mcp.json не распознавался как статический ключ и запрос уходил с двумя Authorization.
    /// </summary>
    public Dictionary<string, string>? Headers { get; set; }

    /// <summary>В mcp.json задан свой Authorization — тогда OAuth-токен не подмешивается.</summary>
    [JsonIgnore]
    public bool HasStaticAuthorization => Headers?.ContainsKey("Authorization") == true;

    public bool Disabled { get; set; }

    /// <summary>Удалённый сервер подключается по HTTP напрямую, без npx/mcp-remote.</summary>
    [JsonIgnore]
    public bool IsRemote => !string.IsNullOrWhiteSpace(Url);

    /// <summary>
    /// Секреты в зашифрованном виде (DPAPI). В args, env и headers на них ссылаются как <c>${secret:ИМЯ}</c> —
    /// так токен не лежит в mcp.json открытым текстом. Другие клиенты (Claude Desktop) это поле просто пропустят.
    /// </summary>
    public Dictionary<string, string>? ProtectedSecrets { get; set; }

    /// <summary>
    /// Сколько секунд ждать запуска (0 — 60). У удалённых серверов первый вход в браузере может занять
    /// больше минуты — человек должен успеть.
    /// </summary>
    public int StartupSeconds { get; set; }

    /// <summary>Из каталога (/mcp catalog) — для статуса в списке.</summary>
    public string? CatalogId { get; set; }

    public void SetSecret(string name, string value) =>
        (ProtectedSecrets ??= new())[name] = SecretBox.Protect(value);

    /// <summary>Подставляет расшифрованные секреты вместо ${secret:ИМЯ} и переменные окружения вместо {env:ИМЯ} (как в OpenCode).</summary>
    public string Expand(string value)
    {
        value = EnvPattern().Replace(value, m => Environment.GetEnvironmentVariable(m.Groups[1].Value) ?? string.Empty);
        if (!value.Contains("${secret:", StringComparison.Ordinal))
            return value;
        foreach (var (name, protectedValue) in ProtectedSecrets ?? [])
        {
            var token = "${secret:" + name + "}";
            if (value.Contains(token, StringComparison.Ordinal))
                value = value.Replace(token, SecretBox.Unprotect(protectedValue)
                    ?? throw new InvalidOperationException($"секрет {name} не расшифрован — добавьте сервер заново (/mcp add)"));
        }
        return value;
    }

    [GeneratedRegex(@"\{env:([A-Za-z_][A-Za-z0-9_]*)\}")]
    private static partial Regex EnvPattern();
}

/// <summary>Читает command строкой (Claude Desktop) и массивом (OpenCode), env/environment, disabled/enabled.</summary>
public sealed class McpServerEntryConverter : JsonConverter<McpServerEntry>
{
    public override McpServerEntry Read(ref Utf8JsonReader reader, Type typeToConvert, JsonSerializerOptions options)
    {
        using var doc = JsonDocument.ParseValue(ref reader);
        var root = doc.RootElement;
        var entry = new McpServerEntry();

        if (root.TryGetProperty("command", out var command))
        {
            if (command.ValueKind == JsonValueKind.String)
                entry.Command = command.GetString() ?? string.Empty;
            else if (command.ValueKind == JsonValueKind.Array)
            {
                var parts = Strings(command);
                if (parts.Count > 0)
                {
                    entry.Command = parts[0];
                    entry.Args = parts.Skip(1).ToList();
                }
            }
        }
        if (root.TryGetProperty("args", out var args) && args.ValueKind == JsonValueKind.Array)
            entry.Args = Strings(args);
        foreach (var name in new[] { "env", "environment" })
            if (root.TryGetProperty(name, out var env) && env.ValueKind == JsonValueKind.Object)
                entry.Env = StringDict(env);
        if (root.TryGetProperty("url", out var url) && url.ValueKind == JsonValueKind.String)
            entry.Url = url.GetString();
        if (root.TryGetProperty("headers", out var headers) && headers.ValueKind == JsonValueKind.Object)
            entry.Headers = HeaderDict(headers);
        if (root.TryGetProperty("disabled", out var disabled) && disabled.ValueKind is JsonValueKind.True or JsonValueKind.False)
            entry.Disabled = disabled.GetBoolean();
        else if (root.TryGetProperty("enabled", out var enabled) && enabled.ValueKind is JsonValueKind.True or JsonValueKind.False)
            entry.Disabled = !enabled.GetBoolean();
        if (root.TryGetProperty("conexySecrets", out var secrets) && secrets.ValueKind == JsonValueKind.Object)
            entry.ProtectedSecrets = StringDict(secrets);
        if (root.TryGetProperty("conexyStartupSeconds", out var startup) && startup.ValueKind == JsonValueKind.Number)
            entry.StartupSeconds = startup.GetInt32();
        if (root.TryGetProperty("conexyCatalog", out var catalog) && catalog.ValueKind == JsonValueKind.String)
            entry.CatalogId = catalog.GetString();
        return entry;
    }

    public override void Write(Utf8JsonWriter writer, McpServerEntry value, JsonSerializerOptions options)
    {
        writer.WriteStartObject();
        if (value.IsRemote)
        {
            writer.WriteString("type", "remote");
            writer.WriteString("url", value.Url);
            if (value.Headers is { Count: > 0 })
                WriteDict(writer, "headers", value.Headers);
        }
        else
        {
            writer.WriteString("command", value.Command);
            if (value.Args is { Count: > 0 } args)
            {
                writer.WriteStartArray("args");
                foreach (var a in args) writer.WriteStringValue(a);
                writer.WriteEndArray();
            }
        }
        if (value.Env is { Count: > 0 })
            WriteDict(writer, "env", value.Env);
        if (value.Disabled)
            writer.WriteBoolean("disabled", true);
        if (value.ProtectedSecrets is { Count: > 0 })
            WriteDict(writer, "conexySecrets", value.ProtectedSecrets);
        if (value.StartupSeconds > 0)
            writer.WriteNumber("conexyStartupSeconds", value.StartupSeconds);
        if (value.CatalogId is { Length: > 0 })
            writer.WriteString("conexyCatalog", value.CatalogId);
        writer.WriteEndObject();
    }

    private static List<string> Strings(JsonElement array) =>
        array.EnumerateArray().Where(x => x.ValueKind == JsonValueKind.String).Select(x => x.GetString()!).ToList();

    private static Dictionary<string, string> StringDict(JsonElement obj) =>
        obj.EnumerateObject().Where(p => p.Value.ValueKind == JsonValueKind.String)
            .ToDictionary(p => p.Name, p => p.Value.GetString()!, StringComparer.Ordinal);

    /// <summary>HTTP-заголовки: имена регистронезависимы (RFC 9110), поэтому словарь — OrdinalIgnoreCase.</summary>
    private static Dictionary<string, string> HeaderDict(JsonElement obj) =>
        obj.EnumerateObject().Where(p => p.Value.ValueKind == JsonValueKind.String)
            .ToDictionary(p => p.Name, p => p.Value.GetString()!, StringComparer.OrdinalIgnoreCase);

    private static void WriteDict(Utf8JsonWriter writer, string name, Dictionary<string, string> dict)
    {
        writer.WriteStartObject(name);
        foreach (var (k, v) in dict) writer.WriteString(k, v);
        writer.WriteEndObject();
    }
}

/// <summary>
/// MCP-серверы: %APPDATA%\ConexyAI\mcp.json плюс проектный mcp.json (или .mcp.json) в корне проекта —
/// проектная запись перекрывает глобальную с тем же именем, как project config у OpenCode.
/// Формат совместим с Claude Desktop/Cursor ({"mcpServers": {"имя": {"command": "...", "args": [...]}}})
/// и OpenCode ({"mcpServers": {"имя": {"type": "remote", "url": "..."}}}).
/// </summary>
public sealed class McpConfig
{
    [JsonPropertyName("mcpServers")]
    public Dictionary<string, McpServerEntry> Servers { get; set; } = new(StringComparer.OrdinalIgnoreCase);

    /// <summary>CONEXY_MCP_CONFIG_FILE — свой файл конфига (тесты, изолированные профили).</summary>
    public static string FilePath =>
        Environment.GetEnvironmentVariable("CONEXY_MCP_CONFIG_FILE") is { Length: > 0 } custom
            ? custom
            : Path.Combine(ProjectStore.ConfigDir, "mcp.json");

    private static readonly JsonSerializerOptions Options = new() { WriteIndented = true, ReadCommentHandling = JsonCommentHandling.Skip, AllowTrailingCommas = true };

    /// <summary>Проектный конфиг: mcp.json или .mcp.json в корне проекта (первый найденный).</summary>
    public static string? ProjectFilePath(string? projectDir)
    {
        if (string.IsNullOrWhiteSpace(projectDir))
            return null;
        foreach (var name in new[] { "mcp.json", ".mcp.json" })
        {
            var path = Path.Combine(projectDir, name);
            if (File.Exists(path))
                return path;
        }
        return null;
    }

    public static McpConfig Load(string? projectDir = null)
    {
        var config = LoadFile(FilePath);
        if (ProjectFilePath(projectDir) is { } projectPath)
        {
            foreach (var (name, entry) in LoadFile(projectPath).Servers)
                config.Servers[name] = entry;
        }
        return config;
    }

    /// <summary>Читает один файл конфига (без проектного наложения).</summary>
    public static McpConfig LoadFile(string path)
    {
        try
        {
            if (File.Exists(path))
            {
                var config = JsonSerializer.Deserialize<McpConfig>(File.ReadAllText(path), Options) ?? new McpConfig();
                config.Servers = new Dictionary<string, McpServerEntry>(config.Servers, StringComparer.OrdinalIgnoreCase);
                return config;
            }
        }
        catch (Exception ex) when (ex is JsonException or IOException)
        {
            Ui.Error($"mcp.json не прочитан: {ex.Message}");
        }
        return new McpConfig();
    }

    public void Save() => SaveTo(FilePath);

    public void SaveTo(string path)
    {
        // UNIX_0600: в mcp.json токены серверов (на Linux/macOS — лишь base64), читать их может только владелец.
        ClientConfig.WriteOwnerOnly(path, JsonSerializer.Serialize(this, Options));
    }

    /// <summary>Имя сервера в имени инструмента: латиница в нижнем регистре, цифры и «_».</summary>
    public static string Slug(string name)
    {
        var chars = name.ToLowerInvariant().Select(c => c is >= 'a' and <= 'z' or >= '0' and <= '9' ? c : '_').ToArray();
        var slug = new string(chars).Trim('_');
        while (slug.Contains("__"))
            slug = slug.Replace("__", "_");
        return slug.Length == 0 ? "server" : slug.Length > 24 ? slug[..24] : slug;
    }
}
