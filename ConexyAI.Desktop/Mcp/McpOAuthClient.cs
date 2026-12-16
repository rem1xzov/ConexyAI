using System.Net;
using System.Net.Sockets;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;
using System.Text.Json.Serialization;

namespace ConexyAI.Desktop.Mcp;

// MCP_OPENCODE: добавлено 2026-12-05 — OAuth удалённых MCP на десктопе, как у OpenCode: человеку нужен
// только URL. Сервер ответил 401 → discovery (RFC 9728/8414) → динамическая регистрация клиента (RFC 7591)
// → браузер с authorization code + PKCE → токены за DPAPI вне mcp.json. Раньше это делал мост mcp-remote
// (npx, Node.js, ссылка на вход выковыривалась из stderr).

/// <summary>Сервер ответил 401/403 и ждёт входа в браузере; несёт resource_metadata из WWW-Authenticate.</summary>
public sealed class McpOAuthRequiredException : Exception
{
    public McpOAuthRequiredException(string? resourceMetadataUrl, string message) : base(message) =>
        ResourceMetadataUrl = resourceMetadataUrl;

    public string? ResourceMetadataUrl { get; }
}

/// <summary>Токены одного сервера (хранятся только в зашифрованном виде).</summary>
internal sealed record McpOAuthStoredTokens(
    [property: JsonPropertyName("accessToken")] string? AccessToken,
    [property: JsonPropertyName("refreshToken")] string? RefreshToken,
    [property: JsonPropertyName("expiresAtUtc")] DateTimeOffset? ExpiresAtUtc,
    [property: JsonPropertyName("tokenEndpoint")] string TokenEndpoint,
    [property: JsonPropertyName("clientId")] string ClientId,
    [property: JsonPropertyName("resource")] string Resource,
    [property: JsonPropertyName("scope")] string? Scope);

/// <summary>mcp-oauth.json: ключ сервера → зашифрованный блоб токенов. Как google.json/mail.json — DPAPI.</summary>
internal sealed class McpOAuthStore
{
    [JsonPropertyName("servers")]
    public Dictionary<string, string> Servers { get; set; } = new(StringComparer.Ordinal);

    public static string DefaultPath => Path.Combine(ProjectStore.ConfigDir, "mcp-oauth.json");

    public static McpOAuthStore Load(string path)
    {
        try
        {
            if (File.Exists(path))
                return JsonSerializer.Deserialize<McpOAuthStore>(File.ReadAllText(path)) ?? new McpOAuthStore();
        }
        catch (Exception ex) when (ex is JsonException or IOException) { /* повреждённый файл — как пустой */ }
        return new McpOAuthStore();
    }

    public void Save(string path) =>
        ClientConfig.WriteOwnerOnly(path, JsonSerializer.Serialize(this, new JsonSerializerOptions { WriteIndented = true }));
}

public static class McpOAuthClient
{
    private static readonly TimeSpan RequestTimeout = TimeSpan.FromSeconds(20);
    private static readonly TimeSpan LoginTimeout = TimeSpan.FromMinutes(4);

    /// <summary>Нормализованный адрес сервера (хост с нестандартным портом + путь без «/») — ключ хранения, как на сервере.</summary>
    public static string ServerKey(string? url)
    {
        if (!Uri.TryCreate((url ?? string.Empty).Trim(), UriKind.Absolute, out var uri))
            return string.Empty;
        var host = uri.IdnHost.ToLowerInvariant();
        var port = uri.IsDefaultPort ? string.Empty : ":" + uri.Port.ToString(System.Globalization.CultureInfo.InvariantCulture);
        return host + port + uri.AbsolutePath.TrimEnd('/');
    }

    // ── PKCE и discovery (чистые функции — проверяются тестами без сети) ─────

    /// <summary>
    /// SEC_MCP_OAUTH: адреса из discovery/метаданных сервера — только https; http допустим лишь на loopback
    /// (свой локальный сервер для разработки). Иначе код и токены ушли бы открытым текстом на чужой хост.
    /// </summary>
    internal static bool IsAllowedEndpoint(string? endpoint) =>
        Uri.TryCreate((endpoint ?? string.Empty).Trim(), UriKind.Absolute, out var uri)
        && (uri.Scheme == "https" || (uri.Scheme == "http" && uri.IsLoopback));

    internal static string CreateVerifier() => Base64Url(RandomNumberGenerator.GetBytes(32));

    internal static string CreateChallenge(string verifier) =>
        Base64Url(SHA256.HashData(Encoding.ASCII.GetBytes(verifier ?? string.Empty)));

    internal static string CreateState() => Base64Url(RandomNumberGenerator.GetBytes(32));

    private static string Base64Url(byte[] bytes) =>
        Convert.ToBase64String(bytes).TrimEnd('=').Replace('+', '-').Replace('/', '_');

    /// <summary>RFC 9728: path-aware вариант первым, затем корневой; адрес из WWW-Authenticate — раньше всех.</summary>
    internal static IReadOnlyList<string> ResourceMetadataCandidates(Uri resource, string? fromHeader)
    {
        var list = new List<string>();
        if (!string.IsNullOrWhiteSpace(fromHeader) && Uri.TryCreate(fromHeader.Trim(), UriKind.Absolute, out var fromUri))
            list.Add(fromUri.ToString().TrimEnd('/'));
        var origin = resource.GetLeftPart(UriPartial.Authority);
        var path = resource.AbsolutePath.TrimEnd('/');
        if (path.Length > 1) list.Add(origin + "/.well-known/oauth-protected-resource" + path);
        list.Add(origin + "/.well-known/oauth-protected-resource");
        return list.Distinct(StringComparer.Ordinal).ToList();
    }

    /// <summary>RFC 8414 + OIDC discovery: well-known с путём issuer и без.</summary>
    internal static IReadOnlyList<string> AuthorizationServerCandidates(Uri issuer)
    {
        var origin = issuer.GetLeftPart(UriPartial.Authority);
        var path = issuer.AbsolutePath.TrimEnd('/');
        var list = new List<string>();
        if (path.Length > 1) list.Add(origin + "/.well-known/oauth-authorization-server" + path);
        list.Add(origin + "/.well-known/oauth-authorization-server");
        if (path.Length > 1)
        {
            list.Add(origin + "/.well-known/openid-configuration" + path);
            list.Add(issuer.GetLeftPart(UriPartial.Path).TrimEnd('/') + "/.well-known/openid-configuration");
        }
        list.Add(origin + "/.well-known/openid-configuration");
        return list.Distinct(StringComparer.Ordinal).ToList();
    }

    /// <summary>resource_metadata из WWW-Authenticate (RFC 9728), как в серверном McpHttpClient.</summary>
    internal static string? ParseResourceMetadataUrl(string? header)
    {
        if (string.IsNullOrWhiteSpace(header)) return null;
        foreach (var part in header.Split(','))
        {
            var index = part.IndexOf("resource_metadata", StringComparison.OrdinalIgnoreCase);
            if (index < 0) continue;
            var rest = part[(index + "resource_metadata".Length)..].TrimStart();
            if (!rest.StartsWith('=')) continue;
            rest = rest[1..].TrimStart();
            string value;
            if (rest.StartsWith('"'))
            {
                var end = rest.IndexOf('"', 1);
                if (end <= 1) continue;
                value = rest[1..end];
            }
            else
            {
                var end = rest.IndexOfAny([' ', ';', ',']);
                value = end < 0 ? rest : rest[..end];
            }
            if (Uri.TryCreate(value.Trim(), UriKind.Absolute, out var uri) && uri.Scheme is "http" or "https")
                return uri.ToString();
        }
        return null;
    }

    // ── Хранение и refresh ────────────────────────────────────────────────────

    /// <summary>Есть ли сохранённая авторизация этого сервера (для статуса и повторного входа).</summary>
    public static bool HasAuthorization(string url) =>
        McpOAuthStore.Load(McpOAuthStore.DefaultPath).Servers.ContainsKey(ServerKey(url));

    /// <summary>Действующий access-токен; при forceRefresh или истечении — обновление refresh-токеном.</summary>
    public static async Task<string?> GetAccessTokenAsync(string url, bool forceRefresh, CancellationToken ct)
    {
        var key = ServerKey(url);
        if (key.Length == 0) return null;
        var store = McpOAuthStore.Load(McpOAuthStore.DefaultPath);
        if (!store.Servers.TryGetValue(key, out var blob)) return null;
        var tokens = ParseTokens(SecretBox.Unprotect(blob));
        if (tokens is null) return null;

        var usable = !forceRefresh
                     && tokens.AccessToken is { Length: > 0 }
                     && (tokens.ExpiresAtUtc is null || tokens.ExpiresAtUtc > DateTimeOffset.UtcNow.AddSeconds(60));
        if (usable) return tokens.AccessToken;
        if (tokens.RefreshToken is not { Length: > 0 } refresh) return null;

        var form = new Dictionary<string, string>
        {
            ["grant_type"] = "refresh_token",
            ["refresh_token"] = refresh,
            ["client_id"] = tokens.ClientId,
        };
        if (tokens.Resource.Length > 0) form["resource"] = tokens.Resource;
        var refreshed = await PostTokenRequestAsync(tokens.TokenEndpoint, form, ct);
        if (refreshed is null) return null;

        // Refresh-токен может ротироваться: сервер присылает новый — сохраняем его, иначе оставляем старый.
        var updated = tokens with
        {
            AccessToken = refreshed.Value.Access,
            RefreshToken = refreshed.Value.Refresh ?? tokens.RefreshToken,
            ExpiresAtUtc = refreshed.Value.ExpiresAtUtc,
            Scope = refreshed.Value.Scope ?? tokens.Scope,
        };
        SaveTokens(key, updated);
        return updated.AccessToken;
    }

    /// <summary>Забывает токены сервера (conexy mcp logout / /mcp logout).</summary>
    public static bool Logout(string url)
    {
        var key = ServerKey(url);
        var store = McpOAuthStore.Load(McpOAuthStore.DefaultPath);
        if (!store.Servers.Remove(key)) return false;
        store.Save(McpOAuthStore.DefaultPath);
        return true;
    }

    private static McpOAuthStoredTokens? ParseTokens(string? json)
    {
        if (string.IsNullOrEmpty(json)) return null;
        try { return JsonSerializer.Deserialize<McpOAuthStoredTokens>(json); }
        catch (JsonException) { return null; }
    }

    private static void SaveTokens(string key, McpOAuthStoredTokens tokens)
    {
        var store = McpOAuthStore.Load(McpOAuthStore.DefaultPath);
        store.Servers[key] = SecretBox.Protect(JsonSerializer.Serialize(tokens));
        store.Save(McpOAuthStore.DefaultPath);
    }

    // ── Вход в браузере (loopback + PKCE + динамическая регистрация) ─────────

    /// <summary>
    /// Полный вход: открывает браузер и ждёт возврата на loopback. Вызывается из интерактивного терминала
    /// (при 401 во время запуска сервера или командой mcp auth). Токены сохраняются зашифрованно.
    /// </summary>
    public static async Task<(bool Ok, string? Error)> LoginAsync(
        string serverName, string url, string? resourceMetadataUrl, CancellationToken ct)
    {
        if (!Uri.TryCreate(url.Trim(), UriKind.Absolute, out var resource) || resource.Scheme is not ("http" or "https"))
            return (false, "URL MCP-сервера должен быть абсолютным (https://…).");

        using var http = new HttpClient(RemoteMcpClient.CreateHandler(url)) { Timeout = RequestTimeout };

        // 1. Discovery: метаданные ресурса → сервер авторизации → его метаданные.
        var resourceMetadata = await FetchFirstJsonAsync(http, ResourceMetadataCandidates(resource, resourceMetadataUrl), ct);
        var issuerUrl = GetFirstArrayItem(resourceMetadata, "authorization_servers");
        var issuer = Uri.TryCreate(issuerUrl, UriKind.Absolute, out var issuerUri)
            ? issuerUri
            : new Uri(resource.GetLeftPart(UriPartial.Authority));
        var metadata = await FetchFirstJsonAsync(http, AuthorizationServerCandidates(issuer), ct);
        var authorizationEndpoint = GetString(metadata, "authorization_endpoint");
        var tokenEndpoint = GetString(metadata, "token_endpoint");
        if (authorizationEndpoint is null || tokenEndpoint is null)
            return (false, "Не удалось найти метаданные сервера авторизации (/.well-known/oauth-authorization-server или openid-configuration). " +
                           "Если сервер работает по API-ключу, добавьте заголовок: conexy mcp add <имя> --url <url> --header \"Authorization=Bearer <ключ>\".");
        // SEC_MCP_OAUTH: код и токены уходят на эти адреса — только https (или loopback для своего сервера).
        if (!IsAllowedEndpoint(authorizationEndpoint) || !IsAllowedEndpoint(tokenEndpoint))
            return (false, "Сервер авторизации предложил адрес без https — вход отменён. Проверьте URL MCP-сервера.");
        var registrationEndpoint = GetString(metadata, "registration_endpoint");
        if (registrationEndpoint is not null && !IsAllowedEndpoint(registrationEndpoint))
            return (false, "Сервер авторизации предложил регистрацию клиента без https — вход отменён. Проверьте URL MCP-сервера.");
        if (registrationEndpoint is null)
            return (false, "Сервер авторизации не поддерживает динамическую регистрацию клиента (RFC 7591). " +
                           "Подключите сервер по API-ключу: conexy mcp add <имя> --url <url> --header \"Authorization=Bearer <ключ>\".");
        var scope = GetSpaceJoined(resourceMetadata, "scopes_supported") ?? GetSpaceJoined(metadata, "scopes_supported");
        var resourceId = GetString(resourceMetadata, "resource") ?? resource.GetLeftPart(UriPartial.Path);

        // 2. Loopback-порт известен ДО регистрации: redirect_uri должен совпадать байт в байт.
        using var listener = new TcpListener(IPAddress.Loopback, 0);
        listener.Start();
        var port = ((IPEndPoint)listener.LocalEndpoint).Port;
        var redirect = $"http://127.0.0.1:{port}/callback";

        // 3. Динамическая регистрация клиента (RFC 7591), публичный клиент без секрета.
        string? clientId;
        try
        {
            var payload = new JsonObject
            {
                ["client_name"] = "ConexyAI Desktop",
                ["redirect_uris"] = new JsonArray(redirect),
                ["grant_types"] = new JsonArray("authorization_code", "refresh_token"),
                ["response_types"] = new JsonArray("code"),
                ["token_endpoint_auth_method"] = "none",
            };
            using var response = await http.PostAsync(registrationEndpoint,
                new StringContent(payload.ToJsonString(), Encoding.UTF8, "application/json"), ct);
            if (!response.IsSuccessStatusCode)
                return (false, $"Сервер авторизации отклонил регистрацию клиента (HTTP {(int)response.StatusCode}).");
            var registration = JsonNode.Parse(await response.Content.ReadAsStringAsync(ct));
            clientId = registration?["client_id"]?.GetValue<string>();
            if (string.IsNullOrWhiteSpace(clientId))
                return (false, "Сервер авторизации не вернул client_id при регистрации клиента.");
        }
        catch (Exception ex) when (ex is HttpRequestException or JsonException or OperationCanceledException)
        {
            return (false, "Не удалось зарегистрировать клиента у сервера авторизации: " + ex.Message);
        }

        // 4. Ссылка входа: PKCE S256 + одноразовый state + ресурс (RFC 8707).
        var verifier = CreateVerifier();
        var state = CreateState();
        var query = new Dictionary<string, string?>
        {
            ["response_type"] = "code",
            ["client_id"] = clientId,
            ["redirect_uri"] = redirect,
            ["code_challenge"] = CreateChallenge(verifier),
            ["code_challenge_method"] = "S256",
            ["state"] = state,
            ["resource"] = resourceId,
        };
        if (!string.IsNullOrWhiteSpace(scope)) query["scope"] = scope;
        var authorizeUrl = authorizationEndpoint + (authorizationEndpoint.Contains('?') ? "&" : "?")
                           + string.Join("&", query.Where(p => p.Value is not null)
                               .Select(p => Uri.EscapeDataString(p.Key) + "=" + Uri.EscapeDataString(p.Value!)));

        Ui.Info($"  MCP «{serverName}»: открываю браузер для входа. Если не открылся — перейдите по ссылке:");
        Console.WriteLine("  " + authorizeUrl);
        try { System.Diagnostics.Process.Start(new System.Diagnostics.ProcessStartInfo(authorizeUrl) { UseShellExecute = true }); }
        catch (Exception) { /* ссылка напечатана выше */ }

        // 5. Ждём возврат браузера на loopback (как вход Google — TcpListener, без прав администратора).
        string? code = null, error = null;
        using var timeout = CancellationTokenSource.CreateLinkedTokenSource(ct);
        timeout.CancelAfter(LoginTimeout);
        try
        {
            while (code is null && error is null)
            {
                using var client = await listener.AcceptTcpClientAsync(timeout.Token);
                await using var stream = client.GetStream();
                var buffer = new byte[8192];
                var read = await stream.ReadAsync(buffer, timeout.Token);
                var requestLine = Encoding.ASCII.GetString(buffer, 0, read).Split("\r\n")[0];
                var target = requestLine.Split(' ').ElementAtOrDefault(1) ?? "/";
                var queryString = System.Web.HttpUtility.ParseQueryString(target.Contains('?') ? target[(target.IndexOf('?') + 1)..] : string.Empty);

                var ok = false;
                if (queryString["state"] == state && queryString["code"] is { Length: > 0 } c)
                {
                    code = c;
                    ok = true;
                }
                else if (queryString["error"] is { Length: > 0 } e)
                    error = e == "access_denied" ? "Вход отменён в браузере." : e;
                else
                {
                    // favicon и прочие запросы браузера — игнорируем
                    await stream.WriteAsync(Encoding.ASCII.GetBytes("HTTP/1.1 404 Not Found\r\nContent-Length: 0\r\nConnection: close\r\n\r\n"), timeout.Token);
                    continue;
                }

                var page = ok
                    ? "<h2>Вход подтверждён</h2><p>Подтверждение получено. Вернитесь в ConexyAI для проверки подключения.</p>"
                    : "<h2>Вход не выполнен</h2><p>Вернитесь в ConexyAI.</p>";
                var html = Encoding.UTF8.GetBytes($"<!doctype html><meta charset=utf-8><body style=\"font-family:sans-serif;padding:40px\">{page}</body>");
                await stream.WriteAsync(Encoding.ASCII.GetBytes($"HTTP/1.1 200 OK\r\nContent-Type: text/html; charset=utf-8\r\nContent-Length: {html.Length}\r\nConnection: close\r\n\r\n"), timeout.Token);
                await stream.WriteAsync(html, timeout.Token);
            }
        }
        catch (OperationCanceledException)
        {
            return (false, $"Время на вход истекло ({LoginTimeout.TotalMinutes:0} мин). Повторите: conexy mcp auth {serverName}");
        }
        if (error is not null)
            return (false, error);

        // 6. Обмен кода на токены.
        var form = new Dictionary<string, string>
        {
            ["grant_type"] = "authorization_code",
            ["code"] = code!,
            ["redirect_uri"] = redirect,
            ["client_id"] = clientId!,
            ["code_verifier"] = verifier,
        };
        if (resourceId.Length > 0) form["resource"] = resourceId;
        var tokens = await PostTokenRequestAsync(tokenEndpoint, form, ct);
        if (tokens is null)
            return (false, "Сервер авторизации не принял код доступа. Повторите вход.");

        SaveTokens(ServerKey(url), new McpOAuthStoredTokens(
            tokens.Value.Access, tokens.Value.Refresh, tokens.Value.ExpiresAtUtc, tokenEndpoint, clientId!, resourceId, tokens.Value.Scope ?? scope));
        return (true, null);
    }

    private static async Task<(string Access, string? Refresh, DateTimeOffset? ExpiresAtUtc, string? Scope)?> PostTokenRequestAsync(
        string tokenEndpoint, Dictionary<string, string> form, CancellationToken ct)
    {
        // SEC_MCP_OAUTH: refresh-токен и код уходят на адрес из метаданных — только https (или loopback).
        if (!IsAllowedEndpoint(tokenEndpoint)) return null;
        try
        {
            using var http = new HttpClient(RemoteMcpClient.CreateHandler(tokenEndpoint)) { Timeout = RequestTimeout };
            using var response = await http.PostAsync(tokenEndpoint, new FormUrlEncodedContent(form), ct);
            if (!response.IsSuccessStatusCode) return null;
            var token = JsonNode.Parse(await response.Content.ReadAsStringAsync(ct));
            var access = token?["access_token"]?.GetValue<string>();
            if (string.IsNullOrWhiteSpace(access)) return null;
            var expiresIn = token?["expires_in"]?.GetValue<int>();
            return (access,
                token?["refresh_token"]?.GetValue<string>(),
                expiresIn is > 0 ? DateTimeOffset.UtcNow.AddSeconds(expiresIn.Value) : null,
                token?["scope"]?.GetValue<string>());
        }
        catch (Exception ex) when (ex is HttpRequestException or JsonException or OperationCanceledException)
        {
            return null;
        }
    }

    private static async Task<JsonElement?> FetchFirstJsonAsync(HttpClient http, IEnumerable<string> candidates, CancellationToken ct)
    {
        foreach (var candidate in candidates)
        {
            // SEC_MCP_OAUTH: метаданные по http с публичного хоста не читаем — их мог подменить тот же канал.
            if (!IsAllowedEndpoint(candidate))
                continue;
            try
            {
                using var response = await http.GetAsync(candidate, HttpCompletionOption.ResponseHeadersRead, ct);
                if (!response.IsSuccessStatusCode) continue;
                var body = await response.Content.ReadAsStringAsync(ct);
                if (string.IsNullOrWhiteSpace(body)) continue;
                using var document = JsonDocument.Parse(body);
                if (document.RootElement.ValueKind == JsonValueKind.Object)
                    return document.RootElement.Clone();
            }
            catch (Exception ex) when (ex is HttpRequestException or JsonException or OperationCanceledException)
            {
                if (ct.IsCancellationRequested) throw;
            }
        }
        return null;
    }

    private static string? GetString(JsonElement? element, string property) =>
        element is { ValueKind: JsonValueKind.Object } value && value.TryGetProperty(property, out var found) && found.ValueKind == JsonValueKind.String
            ? found.GetString()
            : null;

    private static string? GetFirstArrayItem(JsonElement? element, string property)
    {
        if (element is not { ValueKind: JsonValueKind.Object } value || !value.TryGetProperty(property, out var found) || found.ValueKind != JsonValueKind.Array)
            return null;
        foreach (var item in found.EnumerateArray())
            if (item.ValueKind == JsonValueKind.String && !string.IsNullOrWhiteSpace(item.GetString()))
                return item.GetString();
        return null;
    }

    private static string? GetSpaceJoined(JsonElement? element, string property)
    {
        if (element is not { ValueKind: JsonValueKind.Object } value || !value.TryGetProperty(property, out var found) || found.ValueKind != JsonValueKind.Array)
            return null;
        var items = found.EnumerateArray().Where(x => x.ValueKind == JsonValueKind.String).Select(x => x.GetString()!).Where(x => x.Length > 0).ToList();
        return items.Count == 0 ? null : string.Join(' ', items);
    }
}
