using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;

namespace ConexyAI.Desktop;

/// <summary>
/// Настройки клиента: адрес сервера и ключ. Ключ на Windows шифруется DPAPI (привязка к учётной
/// записи пользователя), на других ОС лежит в файле с правами только для владельца.
/// Переменные окружения CONEXY_URL / CONEXY_KEY имеют приоритет над файлом.
/// </summary>
public sealed class ClientConfig
{
    public string? ServerUrl { get; set; }

    /// <summary>Ключ в защищённом виде (base64).</summary>
    public string? ProtectedKey { get; set; }

    public const string RemoteLevelSafe = "safe";
    public const string RemoteLevelFull = "full";

    /// <summary>
    /// REMOTE_APPROVAL_POLICY: что демон может выполнить по подтверждению с сайта. «safe» (по умолчанию) — без
    /// установки программ, отправки писем, команд с путями вне проекта и сторонних MCP;
    /// «full» — всё с подтверждения на сайте. Меняется только локально: `conexy remote safe|full`.
    /// </summary>
    public string? RemoteApprovalLevel { get; set; }

    /// <summary>PC_CONTROL: агент управляет мышью и клавиатурой без подтверждения каждого действия.</summary>
    public bool FullPcControl { get; set; }

    /// <summary>WRITE_RESTRICTED_SANDBOX: не запускать shell-команды и bg_start без изоляции записи.</summary>
    public bool ShellSandbox { get; set; }

    /// <summary>
    /// VISUAL_DESKTOP: что открывать при обычном запуске `conexy` (двойной клик по exe без
    /// аргументов) — консоль или визуальный десктоп. Пользователь выбирает командой
    /// `/visual default`; явные флаги --visual/--console главнее этой настройки.
    /// </summary>
    public bool VisualDefault { get; set; }

    /// <summary>ISLAND: показывать ли островок-компаньон (окно визуального десктопа) при старте демона.</summary>
    public bool IslandEnabled { get; set; } = true;

    /// <summary>EFFORT: low | high — сколько «думает» модель на каждом шаге агента (medium = high).</summary>
    public string? ReasoningEffort { get; set; }

    // LOCAL_WORKER: добавлено 2026-11-19 — локальная OpenAI-совместимая модель на этом ПК (Ollama,
    // LM Studio, llama.cpp server). Облачный ведущий может взять её субагентом через device-канал.
    /// <summary>База OpenAI-совместимого API локальной модели (по умолчанию Ollama).</summary>
    public string? LocalModelUrl { get; set; }

    /// <summary>Имя модели на локальном сервере.</summary>
    public string? LocalModelName { get; set; }

    /// <summary>Локальная модель выключена пользователем (`/local off`).</summary>
    public bool LocalModelDisabled { get; set; }

    public const string DefaultLocalModelUrl = "http://127.0.0.1:11434/v1";
    public const string DefaultLocalModelName = "qwen2.5-coder:7b";

    /// <summary>Действующие настройки локальной модели (env имеет приоритет над файлом).</summary>
    public sealed record LocalModelSettings(bool Enabled, string Url, string Model, string ApiKey);

    public static LocalModelSettings LoadLocalModel()
    {
        var url = Environment.GetEnvironmentVariable("CONEXY_LOCAL_URL");
        var model = Environment.GetEnvironmentVariable("CONEXY_LOCAL_MODEL");
        var apiKey = Environment.GetEnvironmentVariable("CONEXY_LOCAL_KEY") ?? string.Empty;
        var enabled = true;
        try
        {
            if (File.Exists(FilePath) && JsonSerializer.Deserialize<ClientConfig>(File.ReadAllText(FilePath)) is { } config)
            {
                url ??= config.LocalModelUrl;
                model ??= config.LocalModelName;
                enabled = !config.LocalModelDisabled;
            }
        }
        catch (Exception ex) when (ex is JsonException or IOException or UnauthorizedAccessException) { }

        return new LocalModelSettings(
            enabled,
            string.IsNullOrWhiteSpace(url) ? DefaultLocalModelUrl : url.Trim().TrimEnd('/'),
            string.IsNullOrWhiteSpace(model) ? DefaultLocalModelName : model.Trim(),
            apiKey);
    }

    /// <summary>`/local url <...>`, `/local model <...>`, `/local on|off` — меняет только переданные поля.</summary>
    public static void SaveLocalModel(string? url = null, string? model = null, bool? enabled = null)
    {
        ClientConfig config;
        try
        {
            config = File.Exists(FilePath)
                ? JsonSerializer.Deserialize<ClientConfig>(File.ReadAllText(FilePath)) ?? new ClientConfig()
                : new ClientConfig();
        }
        catch (JsonException)
        {
            config = new ClientConfig();
        }

        if (!string.IsNullOrWhiteSpace(url))
            config.LocalModelUrl = url.Trim().TrimEnd('/');
        if (!string.IsNullOrWhiteSpace(model))
            config.LocalModelName = model.Trim();
        if (enabled is { } value)
            config.LocalModelDisabled = !value;
        config.Save();
    }

    public static string LoadEffort()
    {
        if (Environment.GetEnvironmentVariable("CONEXY_EFFORT") is { Length: > 0 } fromEnv)
            return NormalizeEffort(fromEnv);
        try
        {
            if (File.Exists(FilePath)
                && JsonSerializer.Deserialize<ClientConfig>(File.ReadAllText(FilePath))?.ReasoningEffort is { Length: > 0 } stored)
                return NormalizeEffort(stored);
        }
        catch (Exception ex) when (ex is JsonException or IOException or UnauthorizedAccessException) { }
        return "high";
    }

    public static void SaveEffort(string? value)
    {
        ClientConfig config;
        try
        {
            config = File.Exists(FilePath)
                ? JsonSerializer.Deserialize<ClientConfig>(File.ReadAllText(FilePath)) ?? new ClientConfig()
                : new ClientConfig();
        }
        catch (JsonException)
        {
            config = new ClientConfig();
        }
        config.ReasoningEffort = NormalizeEffort(value);
        config.Save();
    }

    public static string NormalizeEffort(string? value) => value?.Trim().ToLowerInvariant() switch
    {
        "low" => "low",
        // Апстрим поддерживает low/high; medium не отправляем, иначе сервер превратит его в null.
        "medium" or "med" => "high",
        _ => "high",
    };

    /// <summary>TELEGRAM_PROXY: свой прокси для Telegram (socks5://… или http://…), в защищённом виде. "off" — напрямую.</summary>
    public string? ProtectedProxy { get; set; }

    /// <summary>
    /// HTTP_PROXY: прокси для запросов к серверу и SignalR (корпоративные сети). Хранится зашифрованно;
    /// переменные CONEXY_HTTP_PROXY / HTTPS_PROXY / HTTP_PROXY имеют приоритет.
    /// </summary>
    public string? ProtectedHttpProxy { get; set; }

    /// <summary>HTTP-прокси из переменных окружения или из файла (null — напрямую).</summary>
    public static string? LoadHttpProxy()
    {
        foreach (var name in new[] { "CONEXY_HTTP_PROXY", "HTTPS_PROXY", "https_proxy", "HTTP_PROXY", "http_proxy" })
        {
            if (Environment.GetEnvironmentVariable(name) is { Length: > 0 } fromEnv)
                return fromEnv.Trim();
        }
        return ReadHttpProxyFromFile();
    }

    private static string? ReadHttpProxyFromFile()
    {
        try
        {
            if (!File.Exists(FilePath)
                || JsonSerializer.Deserialize<ClientConfig>(File.ReadAllText(FilePath))?.ProtectedHttpProxy is not { Length: > 0 } stored)
                return null;
            var raw = Convert.FromBase64String(stored);
            if (OperatingSystem.IsWindows())
                raw = ProtectedData.Unprotect(raw, null, DataProtectionScope.CurrentUser);
            return Encoding.UTF8.GetString(raw);
        }
        catch (Exception ex) when (ex is JsonException or IOException or UnauthorizedAccessException or CryptographicException or FormatException)
        {
            return null;
        }
    }

    public static void SaveHttpProxy(string? value)
    {
        ClientConfig config;
        try
        {
            config = File.Exists(FilePath)
                ? JsonSerializer.Deserialize<ClientConfig>(File.ReadAllText(FilePath)) ?? new ClientConfig()
                : new ClientConfig();
        }
        catch (JsonException)
        {
            config = new ClientConfig();
        }

        if (string.IsNullOrWhiteSpace(value))
            config.ProtectedHttpProxy = null;
        else
        {
            var raw = Encoding.UTF8.GetBytes(value.Trim());
            if (OperatingSystem.IsWindows())
                raw = ProtectedData.Protect(raw, null, DataProtectionScope.CurrentUser);
            config.ProtectedHttpProxy = Convert.ToBase64String(raw);
        }
        config.Save();
    }

    public static string? LoadProxy()
    {
        try
        {
            if (!File.Exists(FilePath) || JsonSerializer.Deserialize<ClientConfig>(File.ReadAllText(FilePath))?.ProtectedProxy is not { Length: > 0 } stored)
                return null;
            var raw = Convert.FromBase64String(stored);
            if (OperatingSystem.IsWindows())
                raw = ProtectedData.Unprotect(raw, null, DataProtectionScope.CurrentUser);
            return Encoding.UTF8.GetString(raw);
        }
        catch (Exception ex) when (ex is JsonException or IOException or UnauthorizedAccessException or CryptographicException or FormatException)
        {
            return null;
        }
    }

    public static void SaveProxy(string? value)
    {
        ClientConfig config;
        try
        {
            config = File.Exists(FilePath)
                ? JsonSerializer.Deserialize<ClientConfig>(File.ReadAllText(FilePath)) ?? new ClientConfig()
                : new ClientConfig();
        }
        catch (JsonException)
        {
            config = new ClientConfig();
        }
        if (string.IsNullOrWhiteSpace(value))
            config.ProtectedProxy = null;
        else
        {
            var raw = Encoding.UTF8.GetBytes(value.Trim());
            if (OperatingSystem.IsWindows())
                raw = ProtectedData.Protect(raw, null, DataProtectionScope.CurrentUser);
            config.ProtectedProxy = Convert.ToBase64String(raw);
        }
        config.Save();
    }

    /// <summary>PC_CONTROL: читается при каждом действии — /control в окне сразу действует и на фоновый демон.</summary>
    public static bool LoadFullPcControl()
    {
        try
        {
            return File.Exists(FilePath)
                && JsonSerializer.Deserialize<ClientConfig>(File.ReadAllText(FilePath))?.FullPcControl == true;
        }
        catch (Exception ex) when (ex is JsonException or IOException or UnauthorizedAccessException)
        {
            return false;
        }
    }

    public static void SaveFullPcControl(bool enabled)
    {
        ClientConfig config;
        try
        {
            config = File.Exists(FilePath)
                ? JsonSerializer.Deserialize<ClientConfig>(File.ReadAllText(FilePath)) ?? new ClientConfig()
                : new ClientConfig();
        }
        catch (JsonException)
        {
            config = new ClientConfig();
        }
        config.FullPcControl = enabled;
        config.Save();
    }

    /// <summary>WRITE_RESTRICTED_SANDBOX: читается на каждый вызов, как FullPcControl.</summary>
    public static bool LoadShellSandbox()
    {
        try
        {
            using var config = JsonDocument.Parse(File.ReadAllText(FilePath));
            if (config.RootElement.ValueKind != JsonValueKind.Object)
                return true;
            if (!config.RootElement.TryGetProperty(nameof(ShellSandbox), out var value))
                return false;
            return value.ValueKind != JsonValueKind.False;
        }
        catch (FileNotFoundException) { return false; }
        catch (DirectoryNotFoundException) { return false; }
        catch (Exception ex) when (ex is JsonException or IOException or UnauthorizedAccessException)
        {
            // An unreadable preference is not authorization for an unrestricted run.
            return true;
        }
    }

    public static void SaveShellSandbox(bool enabled)
    {
        var path = FilePath;
        JsonObject config;
        try
        {
            config = JsonNode.Parse(File.ReadAllText(path)) as JsonObject
                ?? throw new JsonException("Настройки Desktop должны быть JSON-объектом.");
        }
        catch (FileNotFoundException) { config = new(); }
        catch (DirectoryNotFoundException) { config = new(); }

        config[nameof(ShellSandbox)] = enabled;
        SaveConfig(path, config.ToJsonString(new JsonSerializerOptions { WriteIndented = true }));
    }

    /// <summary>ISLAND: островок включён по умолчанию; явный off сохраняется между запусками.</summary>
    public static bool LoadIslandEnabled()
    {
        try
        {
            if (!File.Exists(FilePath))
                return true;
            // Старый config без поля: десериализатор оставляет true из инициализатора свойства.
            return JsonSerializer.Deserialize<ClientConfig>(File.ReadAllText(FilePath))?.IslandEnabled ?? true;
        }
        catch (Exception ex) when (ex is JsonException or IOException or UnauthorizedAccessException)
        {
            return true;
        }
    }

    public static void SaveIslandEnabled(bool enabled)
    {
        ClientConfig config;
        try
        {
            config = File.Exists(FilePath)
                ? JsonSerializer.Deserialize<ClientConfig>(File.ReadAllText(FilePath)) ?? new ClientConfig()
                : new ClientConfig();
        }
        catch (JsonException)
        {
            config = new ClientConfig();
        }
        config.IslandEnabled = enabled;
        config.Save();
    }

    public static bool LoadVisualDefault()
    {
        try
        {
            return File.Exists(FilePath)
                && JsonSerializer.Deserialize<ClientConfig>(File.ReadAllText(FilePath))?.VisualDefault == true;
        }
        catch (Exception ex) when (ex is JsonException or IOException or UnauthorizedAccessException)
        {
            return false;
        }
    }

    public static void SaveVisualDefault(bool enabled)
    {
        ClientConfig config;
        try
        {
            config = File.Exists(FilePath)
                ? JsonSerializer.Deserialize<ClientConfig>(File.ReadAllText(FilePath)) ?? new ClientConfig()
                : new ClientConfig();
        }
        catch (JsonException)
        {
            config = new ClientConfig();
        }
        config.VisualDefault = enabled;
        config.Save();
    }

    /// <summary>Уровень удалённых подтверждений из файла (читается на каждый запрос: демону не нужен перезапуск).</summary>
    public static string LoadRemoteApprovalLevel()
    {
        try
        {
            if (File.Exists(FilePath)
                && JsonSerializer.Deserialize<ClientConfig>(File.ReadAllText(FilePath))?.RemoteApprovalLevel is { } level
                && level.Equals(RemoteLevelFull, StringComparison.OrdinalIgnoreCase))
                return RemoteLevelFull;
        }
        catch (Exception ex) when (ex is JsonException or IOException or UnauthorizedAccessException) { }
        return RemoteLevelSafe;
    }

    /// <summary>Сохраняет уровень прямо в файл (без Load(): CONEXY_URL из окружения не должен попасть в config.json).</summary>
    public static void SaveRemoteApprovalLevel(string level)
    {
        ClientConfig config;
        try
        {
            config = File.Exists(FilePath)
                ? JsonSerializer.Deserialize<ClientConfig>(File.ReadAllText(FilePath)) ?? new ClientConfig()
                : new ClientConfig();
        }
        catch (JsonException)
        {
            config = new ClientConfig();
        }
        config.RemoteApprovalLevel = level;
        config.Save();
    }

    /// <summary>
    /// SERVER_URL_HTTPS: ключ и команды агента идут по этому адресу — только https; http допустим лишь для
    /// localhost/127.0.0.1/::1 (локальная разработка).
    /// </summary>
    public static bool IsAllowedServerUrl(string? url) =>
        Uri.TryCreate(url, UriKind.Absolute, out var uri)
        && (uri.Scheme == Uri.UriSchemeHttps || uri.Scheme == Uri.UriSchemeHttp && uri.IsLoopback);

    private static bool _urlWarned;

    private static string FilePath => Path.Combine(ProjectStore.ConfigDir, "config.json");

    public static ClientConfig Load()
    {
        var config = new ClientConfig();
        if (File.Exists(FilePath))
        {
            try
            {
                config = JsonSerializer.Deserialize<ClientConfig>(File.ReadAllText(FilePath)) ?? config;
            }
            catch (JsonException)
            {
                // Битый файл — как будто входа не было; login перезапишет.
            }
        }

        // SERVER_URL_HTTPS: старый конфиг с http-адресом — как будто входа не было (клиент спросит адрес заново).
        var saved = config.ServerUrl;
        if (saved is not null && !IsAllowedServerUrl(saved))
        {
            WarnOnce($"ВНИМАНИЕ: сохранённый адрес сервера {saved} не https — не используется. Выполните conexy login с https-адресом.");
            config.ServerUrl = saved = null;
        }

        if (Environment.GetEnvironmentVariable("CONEXY_URL") is { Length: > 0 } url)
        {
            if (!IsAllowedServerUrl(url))
                WarnOnce($"ВНИМАНИЕ: CONEXY_URL={url} проигнорирован — допустим только https (http — лишь для localhost).");
            else
            {
                WarnIfHostChanged(saved, url, "CONEXY_URL");
                config.ServerUrl = url;
            }
        }
        return config;
    }

    /// <summary>Громкое предупреждение: ключ уйдёт на другой хост, чем тот, что сохранён при входе.</summary>
    public static void WarnIfHostChanged(string? saved, string url, string source)
    {
        if (saved is null || !Uri.TryCreate(saved, UriKind.Absolute, out var a) || !Uri.TryCreate(url, UriKind.Absolute, out var b))
            return;
        if (!a.Host.Equals(b.Host, StringComparison.OrdinalIgnoreCase))
            WarnOnce($"ВНИМАНИЕ: {source} указывает на {b.Host}, а сохранён сервер {a.Host}. Ключ и доступ к этому ПК получит {b.Host}. Если вы этого не делали — прервите запуск (Ctrl+C).");
    }

    private static void WarnOnce(string message)
    {
        if (_urlWarned)
            return;
        _urlWarned = true;
        try { Console.Error.WriteLine(message); }
        catch (IOException) { }
    }

    public string? GetKey()
    {
        if (Environment.GetEnvironmentVariable("CONEXY_KEY") is { Length: > 0 } fromEnv)
            return fromEnv;
        if (string.IsNullOrEmpty(ProtectedKey))
            return null;

        try
        {
            var raw = Convert.FromBase64String(ProtectedKey);
            if (OperatingSystem.IsWindows())
                raw = ProtectedData.Unprotect(raw, null, DataProtectionScope.CurrentUser);
            return Encoding.UTF8.GetString(raw);
        }
        catch (Exception ex) when (ex is CryptographicException or FormatException)
        {
            return null;
        }
    }

    public void SetKey(string key)
    {
        var raw = Encoding.UTF8.GetBytes(key);
        if (OperatingSystem.IsWindows())
            raw = ProtectedData.Protect(raw, null, DataProtectionScope.CurrentUser);
        ProtectedKey = Convert.ToBase64String(raw);
    }

    public void Save() => SaveConfig(FilePath, JsonSerializer.Serialize(this, new JsonSerializerOptions { WriteIndented = true }));

    private static void SaveConfig(string path, string content)
    {
        Directory.CreateDirectory(Path.GetDirectoryName(path)!);
        var temporary = path + "." + Guid.NewGuid().ToString("N") + ".tmp";
        try
        {
            // Same-directory rename: readers see the old or the complete new config, never part of a write.
            WriteOwnerOnly(temporary, content);
            File.Move(temporary, path, overwrite: true);
        }
        finally
        {
            try { File.Delete(temporary); }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException) { }
        }
    }

    /// <summary>UNIX_0600: запись файла с секретами — на Linux/macOS только чтение/запись владельцем (0600).</summary>
    public static void WriteOwnerOnly(string path, string content)
    {
        Directory.CreateDirectory(Path.GetDirectoryName(path)!);
        if (OperatingSystem.IsWindows())
        {
            File.WriteAllText(path, content);
            return;
        }
        if (File.Exists(path))
            File.SetUnixFileMode(path, UnixFileMode.UserRead | UnixFileMode.UserWrite);
        using (var stream = new FileStream(path, new FileStreamOptions
               {
                   Mode = FileMode.Create, Access = FileAccess.Write,
                   UnixCreateMode = UnixFileMode.UserRead | UnixFileMode.UserWrite,
               }))
        using (var writer = new StreamWriter(stream))
            writer.Write(content);
        File.SetUnixFileMode(path, UnixFileMode.UserRead | UnixFileMode.UserWrite);
    }

    public static void Delete()
    {
        if (File.Exists(FilePath))
            File.Delete(FilePath);
    }
}
