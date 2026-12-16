using System.Net;
using System.Net.Http.Headers;
using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;

namespace ConexyAI.Desktop.Mcp;

// MCP_OPENCODE: добавлено 2026-12-05 — удалённый MCP-сервер по Streamable HTTP напрямую, как у OpenCode:
// JSON-RPC 2.0 поверх POST, ответ JSON или SSE, сессия Mcp-Session-Id. Без npx/mcp-remote: Node.js не нужен,
// первый запуск не качает пакет, вход в браузер делает McpOAuthClient.

/// <summary>Клиент удалённого MCP-сервера (type: remote, url + headers в mcp.json).</summary>
public sealed class RemoteMcpClient : IMcpServerClient
{
    private const string ProtocolVersion = "2025-06-18";
    private static readonly TimeSpan CallTimeout = TimeSpan.FromMinutes(3);

    private readonly McpServerEntry _entry;
    private readonly HttpClient _http;
    private readonly bool _allowInteractiveAuth;
    private readonly SemaphoreSlim _initLock = new(1, 1);
    private string? _sessionId;
    private bool _initialized;
    private int _nextId;

    /// <param name="handler">Для тестов: подмена транспорта без сети.</param>
    /// <param name="allowInteractiveAuth">Открывать браузер при 401 (в тестах и CI — нет).</param>
    public RemoteMcpClient(string name, McpServerEntry entry, HttpMessageHandler? handler = null, bool allowInteractiveAuth = true)
    {
        Name = name;
        _entry = entry;
        _allowInteractiveAuth = allowInteractiveAuth;
        _http = new HttpClient(handler ?? CreateHandler(entry.Url)) { Timeout = Timeout.InfiniteTimeSpan };
    }

    public string Name { get; }
    public IReadOnlyList<(string Tool, string Description, JsonElement Schema)> Tools { get; private set; } = [];
    public string? Error { get; private set; }
    public string? AuthorizationUrl { get; private set; }
    public string? Diagnostics { get; private set; }

    /// <summary>AGENT_PROXY: тот же прокси, что у локальных MCP и чтения страниц; редиректы запрещены.</summary>
    internal static SocketsHttpHandler CreateHandler(string? endpoint = null)
    {
        var uri = Uri.TryCreate(endpoint, UriKind.Absolute, out var parsed) ? parsed : null;
        // Never send Figma's local MCP to the agent proxy. Notion uses the PC's
        // network, with the user's explicit proxy choice taking precedence.
        var notion = uri?.Host == "mcp.notion.com";
        var route = notion ? ClientConfig.LoadProxy() : StdioMcpClient.ProxyUrl;
        var proxy = uri?.IsLoopback == true ? null
            : notion && string.IsNullOrEmpty(route) ? HttpClient.DefaultProxy
            : NetProxy.FromUrl(route);
        return new SocketsHttpHandler
        {
            AllowAutoRedirect = false,
            UseProxy = proxy is not null,
            Proxy = proxy,
            UseCookies = false,
            ConnectTimeout = TimeSpan.FromSeconds(15),
            PooledConnectionLifetime = TimeSpan.FromMinutes(2),
        };
    }

    public async Task StartAsync(CancellationToken ct)
    {
        var startup = TimeSpan.FromSeconds(_entry.StartupSeconds > 0 ? _entry.StartupSeconds : 60);
        try
        {
            await ConnectAsync(startup, ct);
        }
        catch (McpOAuthRequiredException ex)
        {
            // 401: сначала пробуем сохранённый refresh-токен, затем — вход в браузере (только интерактивно).
            if (await TryRecoverAsync(ex.ResourceMetadataUrl, startup, ct))
                return;
            Error ??= $"нужен вход в браузере — выполните: conexy mcp auth {Name}";
            Diagnostics = Error;
        }
        catch (Exception ex) when (ex is not OperationCanceledException || !ct.IsCancellationRequested)
        {
            Error = ex is OperationCanceledException ? $"не ответил за {startup.TotalSeconds:0} с" : ex.Message;
            Diagnostics = Error;
            await DisposeAsync();
        }
    }

    private async Task ConnectAsync(TimeSpan startup, CancellationToken ct)
    {
        using var timeout = CancellationTokenSource.CreateLinkedTokenSource(ct);
        timeout.CancelAfter(startup);
        _initialized = false;
        await EnsureInitializedAsync(timeout.Token);
        Tools = await ListToolsAsync(timeout.Token);
    }

    private async Task<bool> TryRecoverAsync(string? resourceMetadataUrl, TimeSpan startup, CancellationToken ct)
    {
        try
        {
            var refreshed = await McpOAuthClient.GetAccessTokenAsync(_entry.Url!, forceRefresh: true, ct);
            if (refreshed is not null)
            {
                await ConnectAsync(startup, ct);
                return true;
            }
            if (_allowInteractiveAuth && !Console.IsInputRedirected)
            {
                var (ok, loginError) = await McpOAuthClient.LoginAsync(Name, _entry.Url!, resourceMetadataUrl, ct);
                if (ok)
                {
                    await ConnectAsync(startup, ct);
                    return true;
                }
                Error = $"вход не завершён: {loginError}";
                Diagnostics = Error;
            }
        }
        catch (Exception ex) when (ex is not OperationCanceledException || !ct.IsCancellationRequested)
        {
            Error = ex.Message;
            Diagnostics = Error;
        }
        return false;
    }

    private async Task EnsureInitializedAsync(CancellationToken ct)
    {
        if (_initialized) return;
        await _initLock.WaitAsync(ct);
        try
        {
            if (_initialized) return;
            var parameters = new JsonObject
            {
                ["protocolVersion"] = ProtocolVersion,
                ["capabilities"] = new JsonObject(),
                ["clientInfo"] = new JsonObject { ["name"] = "conexy", ["version"] = Ui.Version },
            };
            await SendAsync("initialize", parameters.ToJsonString(), ct, TimeSpan.FromSeconds(30), captureSession: true);
            try { await SendAsync("notifications/initialized", "{}", ct, TimeSpan.FromSeconds(30), expectResult: false); }
            catch (Exception) { /* сервер может ответить 202 без тела — это нормально */ }
            _initialized = true;
        }
        finally
        {
            _initLock.Release();
        }
    }

    private async Task<IReadOnlyList<(string, string, JsonElement)>> ListToolsAsync(CancellationToken ct)
    {
        var result = await SendAsync("tools/list", "{}", ct, TimeSpan.FromSeconds(30));
        var tools = new List<(string, string, JsonElement)>();
        if (result?["tools"] is JsonArray array)
        {
            foreach (var t in array)
            {
                var toolName = t?["name"]?.GetValue<string>();
                if (string.IsNullOrWhiteSpace(toolName)) continue;
                var schema = t!["inputSchema"] is JsonObject s
                    ? JsonDocument.Parse(s.ToJsonString()).RootElement.Clone()
                    : JsonDocument.Parse("""{"type":"object","properties":{}}""").RootElement.Clone();
                tools.Add((toolName, t["description"]?.GetValue<string>() ?? string.Empty, schema));
            }
        }
        return tools;
    }

    /// <summary>Вызов инструмента; текстовые части результата склеиваются, как у stdio-клиента.</summary>
    public async Task<(string Text, bool IsError)> CallAsync(string tool, string argumentsJson, CancellationToken ct)
    {
        try
        {
            var args = JsonNode.Parse(string.IsNullOrWhiteSpace(argumentsJson) ? "{}" : argumentsJson) as JsonObject ?? new JsonObject();
            var result = await SendAsync("tools/call",
                new JsonObject { ["name"] = tool, ["arguments"] = args }.ToJsonString(), ct, CallTimeout);

            var sb = new StringBuilder();
            if (result?["content"] is JsonArray parts)
            {
                foreach (var part in parts)
                {
                    switch (part?["type"]?.GetValue<string>())
                    {
                        case "text":
                            sb.AppendLine(part["text"]?.GetValue<string>());
                            break;
                        case "resource":
                            sb.AppendLine(part["resource"]?["text"]?.GetValue<string>() ?? part["resource"]?["uri"]?.GetValue<string>());
                            break;
                        case { } other:
                            sb.AppendLine($"[{other}]");
                            break;
                    }
                }
            }
            else if (result is not null)
            {
                sb.Append(result.ToJsonString());
            }
            return (sb.ToString().Trim(), result?["isError"]?.GetValue<bool>() == true);
        }
        catch (McpOAuthRequiredException)
        {
            return ($"MCP «{Name}» требует авторизации — доступ больше не действует. Выполните: conexy mcp auth {Name}", true);
        }
    }

    private async Task<JsonNode?> SendAsync(
        string method, string paramsJson, CancellationToken ct, TimeSpan timeout, bool expectResult = true, bool captureSession = false)
    {
        var id = Interlocked.Increment(ref _nextId);
        var body = new JsonObject
        {
            ["jsonrpc"] = "2.0",
            ["id"] = id,
            ["method"] = method,
            ["params"] = JsonNode.Parse(string.IsNullOrWhiteSpace(paramsJson) ? "{}" : paramsJson) ?? new JsonObject(),
        }.ToJsonString();

        var attempt = 0;
        var reinitialized = false;
        while (true)
        {
            using var message = new HttpRequestMessage(HttpMethod.Post, _entry.Url)
            {
                Content = new StringContent(body, Encoding.UTF8, "application/json"),
            };
            message.Headers.Accept.Add(new MediaTypeWithQualityHeaderValue("application/json"));
            message.Headers.Accept.Add(new MediaTypeWithQualityHeaderValue("text/event-stream"));
            if (!string.IsNullOrEmpty(_sessionId))
                message.Headers.TryAddWithoutValidation("Mcp-Session-Id", _sessionId);
            foreach (var (key, value) in _entry.Headers ?? [])
                message.Headers.TryAddWithoutValidation(key, _entry.Expand(value));

            // Статический Authorization из конфига важнее; OAuth-токен — только без него.
            // Имена заголовков регистронезависимы: словарь Headers — OrdinalIgnoreCase (см. McpConfig).
            var oauthToken = _entry.HasStaticAuthorization ? null : await McpOAuthClient.GetAccessTokenAsync(_entry.Url!, forceRefresh: attempt > 0, ct);
            if (!string.IsNullOrEmpty(oauthToken))
                message.Headers.TryAddWithoutValidation("Authorization", "Bearer " + oauthToken);

            using var timeoutCts = CancellationTokenSource.CreateLinkedTokenSource(ct);
            timeoutCts.CancelAfter(timeout);
            using var response = await _http.SendAsync(message, HttpCompletionOption.ResponseHeadersRead, timeoutCts.Token);

            if (captureSession && response.Headers.TryGetValues("Mcp-Session-Id", out var sessionValues))
                _sessionId = sessionValues.FirstOrDefault();

            // Сессия истекла (сервер перезапустился) — один раз переподключаемся.
            if (response.StatusCode == HttpStatusCode.NotFound && _initialized && !reinitialized && method != "initialize")
            {
                reinitialized = true;
                _initialized = false;
                _sessionId = null;
                await EnsureInitializedAsync(ct);
                continue;
            }

            if (response.StatusCode is HttpStatusCode.Unauthorized or HttpStatusCode.Forbidden)
            {
                if (attempt == 0 && !string.IsNullOrEmpty(oauthToken))
                {
                    attempt++; // токен мог истечь — повторяем с refresh
                    continue;
                }
                var wwwAuthenticate = string.Join(", ", response.Headers.WwwAuthenticate.Select(h =>
                    string.IsNullOrWhiteSpace(h.Parameter) ? h.Scheme : h.Scheme + " " + h.Parameter));
                throw new McpOAuthRequiredException(
                    McpOAuthClient.ParseResourceMetadataUrl(wwwAuthenticate),
                    $"MCP «{Name}» требует авторизации (HTTP {(int)response.StatusCode}).");
            }

            if (!response.IsSuccessStatusCode)
                throw new InvalidOperationException($"HTTP {(int)response.StatusCode}");
            if (!expectResult)
                return null;

            var raw = await response.Content.ReadAsStringAsync(timeoutCts.Token);
            if (string.IsNullOrWhiteSpace(raw))
                return null;
            var contentType = response.Content.Headers.ContentType?.MediaType ?? string.Empty;
            return ParseResponse(raw, contentType, id);
        }
    }

    /// <summary>Ответ — JSON или SSE-поток; берём сообщение с нашим id.</summary>
    private static JsonNode? ParseResponse(string body, string contentType, int id)
    {
        var messages = new List<JsonNode?>();
        if (contentType.Contains("text/event-stream", StringComparison.OrdinalIgnoreCase) ||
            body.TrimStart().StartsWith("event:", StringComparison.Ordinal) ||
            body.Contains("\ndata:", StringComparison.Ordinal))
        {
            foreach (var block in body.Split("\n\n"))
            {
                foreach (var line in block.Split('\n'))
                {
                    if (!line.StartsWith("data:", StringComparison.Ordinal)) continue;
                    var payload = line[5..].Trim();
                    if (payload.Length == 0 || payload == "[DONE]") continue;
                    try { messages.Add(JsonNode.Parse(payload)); }
                    catch (JsonException) { /* keep-alive или неполный кадр */ }
                }
            }
        }
        if (messages.Count == 0)
        {
            try { messages.Add(JsonNode.Parse(body)); }
            catch (JsonException) { return null; }
        }

        foreach (var message in messages)
        {
            if (message?["id"] is JsonValue idNode && idNode.TryGetValue<int>(out var messageId) && messageId == id)
            {
                if (message["error"] is { } error)
                    throw new InvalidOperationException(error["message"]?.GetValue<string>() ?? error.ToJsonString());
                return message["result"];
            }
        }
        return null;
    }

    public async ValueTask DisposeAsync()
    {
        // Спецификация MCP: DELETE с Mcp-Session-Id завершает сессию на сервере (best-effort).
        if (_sessionId is { Length: > 0 } session && _entry.Url is { Length: > 0 })
        {
            try
            {
                using var message = new HttpRequestMessage(HttpMethod.Delete, _entry.Url);
                message.Headers.TryAddWithoutValidation("Mcp-Session-Id", session);
                using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(5));
                await _http.SendAsync(message, timeout.Token);
            }
            catch (Exception) { /* сервер мог уже закрыть сессию */ }
        }
        _http.Dispose();
    }
}
