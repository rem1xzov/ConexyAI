using System.Net;
using System.Net.Http.Json;
using System.Text.Json;

namespace ConexyAI.Desktop;

public sealed class AuthRejectedException(string message) : Exception(message);

public sealed record RunResult(Guid TaskId, string Status, string? Result);

public sealed record ChatItem(
    Guid Id, string? Title, string Kind, DateTime LastActivityAt, int MessageCount, string? LastMessage, bool IsPinned, string? Model);

public sealed record TranscriptMessage(string Role, string Content, DateTime CreatedAt);

public sealed record ClientInfo(string? DownloadUrl, string? Version, string? GoogleClientId = null, string? GoogleClientSecret = null, string? Sha256 = null);

/// <summary>
/// Тариф и расход: те же счётчики, что и на сайте. У Coder и Cowork разные пулы, причём ЕДИНИЦЫ
/// разные: AgentUsed/AgentLimit — токены, а CoworkUsed/CoworkLimit — ЗАПРОСЫ Cowork (с 2026-10-27).
/// «Использовано» в токенном пуле — уже с учётом скидки на кэш (взвешенная сумма), а *CachedTokens —
/// сырой объём, прочитанный из кэша.
/// </summary>
public sealed record UsageInfo(string Tier, long AgentUsed, long AgentLimit, DateTime AgentResetsAt,
    long CoworkUsed = 0, long CoworkLimit = 0, DateTime CoworkResetsAt = default,
    long AgentCachedTokens = 0, long CoworkCachedTokens = 0, int CacheHitDiscountPercent = 0)
{
    public bool Unlimited => AgentLimit >= long.MaxValue / 2;

    /// <summary>Оркестр агентов доступен только Max, Ultra и админам (так же, как на сервере).</summary>
    public bool TeamAllowed => Tier is "Max" or "ProMax" or "Ultra" or "Admin";

    /// <summary>Cowork — платный режим (как на сайте): все тарифы, кроме Free.</summary>
    public bool CoworkAllowed => Tier is "Go" or "Pro" or "Max" or "ProMax" or "Ultra" or "Admin";
}

/// <summary>HTTP-часть: обмен ключа на JWT (с кэшем до истечения) и запуск задач агента.</summary>
public sealed partial class ServerClient : IDisposable
{
    private static readonly JsonSerializerOptions Json = new(JsonSerializerDefaults.Web);

    private readonly string _key;
    private readonly HttpClient _http;
    private readonly IWebProxy? _proxy;
    private readonly SemaphoreSlim _tokenLock = new(1, 1);
    private string? _token;
    private DateTime _tokenExpiresUtc;

    public string BaseUrl { get; }

    /// <summary>Явный прокси клиента. Без него подключаемся к серверу напрямую.</summary>
    public IWebProxy? Proxy => _proxy;

    // Если options.Proxy оставить null, SignalR снова использует системную настройку.
    internal IWebProxy HubProxy => _proxy ?? new WebProxy();

    public ServerClient(string baseUrl, string key)
    {
        BaseUrl = baseUrl.TrimEnd('/');
        _key = key;
        // TIMEOUT_VISIBLE: 60 секунд пустого окна при зависшем запросе — слишком долго.
        var handler = new SocketsHttpHandler
        {
            ConnectTimeout = TimeSpan.FromSeconds(7),
            PooledConnectionIdleTimeout = TimeSpan.FromSeconds(30),
            PooledConnectionLifetime = TimeSpan.FromMinutes(3)
        };
        // HTTP_PROXY: корпоративная сеть без прокси не увидит conexyai.ru. Переменные окружения важнее файла.
        _proxy = NetProxy.FromUrl(ClientConfig.LoadHttpProxy());
        // null в настройках клиента означает «напрямую». У SocketsHttpHandler по умолчанию
        // это системный прокси Windows, который может отличаться от выбранного в Conexy.
        handler.UseProxy = _proxy is not null;
        handler.Proxy = _proxy;
        _http = new HttpClient(handler) { BaseAddress = new Uri(BaseUrl + "/"), Timeout = TimeSpan.FromSeconds(30) };
        Current = this;
    }

    /// <summary>TELEGRAM_PROXY: последний созданный клиент — чтобы модули без ссылки на сервер могли спросить прокси.</summary>
    public static ServerClient? Current { get; private set; }

    /// <summary>TELEGRAM_PROXY: прокси сервера (только для админа); null — нет или не положено.</summary>
    public async Task<string?> GetAgentProxyAsync(CancellationToken ct)
    {
        try
        {
            using var request = new HttpRequestMessage(HttpMethod.Get, "api/device/proxy");
            request.Headers.Authorization = new("Bearer", await GetTokenAsync(ct));
            using var response = await _http.SendAsync(request, ct);
            if (response.StatusCode != HttpStatusCode.OK)
                return null;
            using var doc = JsonDocument.Parse(await response.Content.ReadAsStringAsync(ct));
            return doc.RootElement.TryGetProperty("url", out var url) ? url.GetString() : null;
        }
        catch (Exception ex) when (ex is HttpRequestException or JsonException or InvalidOperationException or TaskCanceledException)
        {
            return null;
        }
    }

    private async Task<HttpResponseMessage> RequestDeviceTokenAsync(CancellationToken ct)
    {
        // Только получение токена. Повторять POST запуска задания после таймаута нельзя.
        for (var attempt = 0; ; attempt++)
        {
            using var timeout = CancellationTokenSource.CreateLinkedTokenSource(ct);
            timeout.CancelAfter(TimeSpan.FromSeconds(8));
            try
            {
                var response = await _http.PostAsJsonAsync("api/device/token", new { key = _key }, timeout.Token);
                if (attempt > 0 || response.StatusCode is not
                    (HttpStatusCode.BadGateway or HttpStatusCode.ServiceUnavailable or HttpStatusCode.GatewayTimeout))
                    return response;
                response.Dispose();
            }
            catch (Exception ex) when (attempt == 0 && !ct.IsCancellationRequested &&
                                       ex is HttpRequestException or OperationCanceledException)
            {
                // На повторе исключение получит вызывающий код.
            }
            await Task.Delay(400, ct);
        }
    }

    public async Task<string> GetTokenAsync(CancellationToken ct = default)
    {
        await _tokenLock.WaitAsync(ct);
        try
        {
            if (_token is not null && DateTime.UtcNow < _tokenExpiresUtc - TimeSpan.FromMinutes(1))
                return _token;

            using var response = await RequestDeviceTokenAsync(ct);
            if (response.StatusCode == HttpStatusCode.Unauthorized)
                throw new AuthRejectedException("Ключ недействителен или отозван. Выпусти новый в настройках и выполни: conexy login");
            if (response.StatusCode == HttpStatusCode.TooManyRequests)
                throw new AuthRejectedException("Слишком много попыток входа. Подожди минуту.");
            response.EnsureSuccessStatusCode();

            var body = await response.Content.ReadFromJsonAsync<TokenBody>(Json, ct)
                       ?? throw new InvalidOperationException("Пустой ответ сервера.");
            _token = body.Token;
            _tokenExpiresUtc = body.ExpiresAtUtc;
            return _token;
        }
        finally
        {
            _tokenLock.Release();
        }
    }

    public async Task<string> GetHubTicketAsync(CancellationToken ct = default)
    {
        using var request = new HttpRequestMessage(HttpMethod.Post, "api/auth/hub-ticket");
        request.Headers.Authorization = new("Bearer", await GetTokenAsync(ct));
        using var response = await _http.SendAsync(request, ct);
        if (response.StatusCode is HttpStatusCode.Unauthorized or HttpStatusCode.Forbidden)
            throw new AuthRejectedException("Сессия недействительна. Выполните вход заново.");
        response.EnsureSuccessStatusCode();
        var body = await response.Content.ReadFromJsonAsync<TokenBody>(Json, ct)
                   ?? throw new InvalidOperationException("Пустой ответ сервера.");
        return body.Token;
    }

    /// <summary>
    /// VISUAL_DESKTOP: одноразовый код, которым визуальное окно (веб-версия в Edge/Chrome) входит в
    /// тот же аккаунт, что и консольный клиент. Код живёт две минуты, сгорает при первом использовании
    /// и не даёт долговременного доступа. null — сервер код не выдал: окно откроется без автовхода.
    /// </summary>
    public async Task<string?> CreateVisualHandoffAsync(CancellationToken ct = default)
    {
        try
        {
            using var request = new HttpRequestMessage(HttpMethod.Post, "api/auth/desktop-handoff");
            request.Headers.Authorization = new("Bearer", await GetTokenAsync(ct));
            using var response = await _http.SendAsync(request, ct);
            if (response.StatusCode != HttpStatusCode.OK)
                return null;

            using var doc = JsonDocument.Parse(await response.Content.ReadAsStringAsync(ct));
            return doc.RootElement.TryGetProperty("code", out var code) && code.ValueKind == JsonValueKind.String
                ? code.GetString()
                : null;
        }
        catch (Exception ex) when (ex is HttpRequestException or JsonException or InvalidOperationException or TaskCanceledException)
        {
            return null;
        }
    }

    /// <summary>Ставит задачу в очередь. Сообщение об ошибке сервера (лимиты, занятость) — в исключении.</summary>
    public async Task<Guid> StartRunAsync(
        string prompt, Guid chatId, bool orchestra, IReadOnlyList<PendingAttachment> attachments, CancellationToken ct,
        string model = "conexy-coder", IReadOnlyList<Mcp.LocalToolSpec>? deviceTools = null, string effort = "high")
    {
        using var request = new HttpRequestMessage(HttpMethod.Post, "api/conexy/run")
        {
            Content = JsonContent.Create(new
            {
                model,
                deviceTools = deviceTools is { Count: > 0 }
                    ? deviceTools.Select(t => new { name = t.Name, description = t.Description, inputSchema = t.InputSchema }).ToArray()
                    : null,
                prompt = prompt.Replace("\0", string.Empty),
                chatId = chatId.ToString(),
                chatKind = "projects",
                useDevice = true,
                reasoningEffort = NormalizeEffort(effort),
                orchestra,
                attachments = attachments.Count == 0
                    ? null
                    : attachments.Select(a => new
                    {
                        fileName = a.FileName,
                        contentBase64 = Convert.ToBase64String(a.Bytes),
                        contentType = a.ContentType,
                    }).ToArray(),
            }, options: Json),
        };
        request.Headers.Authorization = new("Bearer", await GetTokenAsync(ct));

        // Упаковываем JSON заранее: прокси получает Content-Length вместо потоковой передачи
        // даже для короткого запроса. Запуск нельзя автоматически повторять после отправки.
        await request.Content.LoadIntoBufferAsync(ct);
        using var response = await _http.SendAsync(request, ct);
        var text = await response.Content.ReadAsStringAsync(ct);
        if (response.StatusCode == HttpStatusCode.TooManyRequests && text.Contains("LIMIT_EXCEEDED"))
            throw new InvalidOperationException("Лимит тарифа исчерпан. Подробности и пополнение — на сайте.");
        if (text.Contains("DEVICE_MODE_UNSUPPORTED"))
            throw new InvalidOperationException("Сервер ещё не поддерживает Cowork в десктопе. Переключитесь: /agent coder");
        if (response.StatusCode == HttpStatusCode.Conflict && text.Contains("TURN_IN_FLIGHT"))
            throw new InvalidOperationException("Предыдущий ход в этом чате ещё идёт.");
        if (!response.IsSuccessStatusCode)
            throw new InvalidOperationException($"Сервер отклонил запрос ({(int)response.StatusCode}): {text}");

        var run = JsonSerializer.Deserialize<RunBody>(text, Json) ?? throw new InvalidOperationException("Пустой ответ сервера.");
        return run.Id;
    }

    private static string NormalizeEffort(string? effort) => effort?.Trim().ToLowerInvariant() switch
    {
        "low" => "low",
        "medium" or "med" => "medium",
        _ => "high",
    };

    public async Task<RunResult?> GetRunAsync(Guid taskId, CancellationToken ct)
    {
        using var request = new HttpRequestMessage(HttpMethod.Get, $"api/conexy/{taskId}");
        request.Headers.Authorization = new("Bearer", await GetTokenAsync(ct));
        using var response = await _http.SendAsync(request, ct);
        if (!response.IsSuccessStatusCode)
            return null;

        var body = await response.Content.ReadFromJsonAsync<RunBody>(Json, ct);
        return body is null ? null : new RunResult(body.Id, body.Status ?? string.Empty, body.Result);
    }

    /// <summary>Все чаты аккаунта — тот же список, что в сайте (сервер — единый источник).</summary>
    public async Task<List<ChatItem>> GetChatsAsync(CancellationToken ct)
    {
        using var request = new HttpRequestMessage(HttpMethod.Get, "api/conexy/chats?limit=200");
        request.Headers.Authorization = new("Bearer", await GetTokenAsync(ct));
        using var response = await _http.SendAsync(request, ct);
        response.EnsureSuccessStatusCode();
        var body = await response.Content.ReadFromJsonAsync<ChatListBody>(Json, ct);
        return body?.Chats ?? [];
    }

    public async Task<List<TranscriptMessage>> GetTranscriptAsync(Guid chatId, CancellationToken ct)
    {
        using var request = new HttpRequestMessage(HttpMethod.Get, $"api/conexy/chats/{chatId}/messages");
        request.Headers.Authorization = new("Bearer", await GetTokenAsync(ct));
        using var response = await _http.SendAsync(request, ct);
        if (!response.IsSuccessStatusCode)
            return [];
        var body = await response.Content.ReadFromJsonAsync<TranscriptBody>(Json, ct);
        return body?.Messages ?? [];
    }

    /// <summary>
    /// SHARE_TO_ADMIN: добавлено 2026-11-19 — отчёт админам по текущему чату (баг/жалоба). Комментарий и
    /// скриншот необязательны; лимиты сервера — комментарий ≤ 2000 символов, PNG ≤ 8 МБ. Возвращает
    /// человекочитаемый статус отчёта (id и состояние), ошибки — по-русски.
    /// </summary>
    public async Task<string> ShareChatWithAdminAsync(Guid chatId, string? comment, byte[]? png, CancellationToken ct)
    {
        using var request = new HttpRequestMessage(HttpMethod.Post, $"api/conexy/chats/{chatId}/share-to-admin")
        {
            Content = JsonContent.Create(new
            {
                comment = string.IsNullOrWhiteSpace(comment) ? null : comment.Trim(),
                screenshotFileName = png is null ? null : $"screenshot-{DateTime.Now:yyyyMMdd-HHmmss}.png",
                screenshotContentType = "image/png",
                screenshotBase64 = png is null ? null : Convert.ToBase64String(png),
            }, options: Json),
        };
        request.Headers.Authorization = new("Bearer", await GetTokenAsync(ct));

        using var response = await _http.SendAsync(request, ct);
        if (response.StatusCode is HttpStatusCode.Forbidden or HttpStatusCode.NotFound)
            throw new InvalidOperationException("Сервер не разрешил отправить этот чат: возможно, он ещё не создан — отправьте сообщение.");
        if (response.StatusCode == HttpStatusCode.BadRequest)
            throw new InvalidOperationException("Сервер отклонил отчёт: " + await ErrorMessageAsync(response, ct));
        if (!response.IsSuccessStatusCode)
            throw new InvalidOperationException($"Не удалось отправить отчёт ({(int)response.StatusCode}): {await ErrorMessageAsync(response, ct)}");

        var body = await response.Content.ReadFromJsonAsync<ShareBody>(Json, ct);
        var id = body?.Id;
        var status = string.IsNullOrWhiteSpace(body?.Status) ? "open" : body.Status;
        return string.IsNullOrEmpty(id) ? $"статус: {status}" : $"отчёт {id} · статус: {status}";
    }

    /// <summary>SHARE_TO_ADMIN: добавлено 2026-11-19 — отозвать отчёт, если сервер это поддерживает.</summary>
    public async Task<bool> WithdrawShareWithAdminAsync(Guid chatId, CancellationToken ct)
    {
        using var request = new HttpRequestMessage(HttpMethod.Delete, $"api/conexy/chats/{chatId}/share-to-admin");
        request.Headers.Authorization = new("Bearer", await GetTokenAsync(ct));
        using var response = await _http.SendAsync(request, ct);
        return response.IsSuccessStatusCode;
    }

    public async Task<ClientInfo?> GetClientInfoAsync(CancellationToken ct)
    {
        using var response = await _http.GetAsync("api/device/client", ct);
        if (!response.IsSuccessStatusCode)
            return null;
        var body = await response.Content.ReadFromJsonAsync<ClientBody>(Json, ct);
        return body is null ? null : new ClientInfo(body.DownloadUrl, body.Version, body.GoogleClientId, body.GoogleClientSecret);
    }

    // AGENT_SKILLS: добавлено 2026-10-18 — скиллы хранятся на сервере, одни и те же для сайта и десктопа.
    public sealed record SkillInfo(Guid Id, string Name, string Description, bool Enabled, int Chars, DateTime UpdatedAt);

    public async Task<List<SkillInfo>> GetSkillsAsync(CancellationToken ct)
    {
        using var request = new HttpRequestMessage(HttpMethod.Get, "api/skills");
        request.Headers.Authorization = new("Bearer", await GetTokenAsync(ct));
        using var response = await _http.SendAsync(request, ct);
        response.EnsureSuccessStatusCode();
        return await response.Content.ReadFromJsonAsync<List<SkillInfo>>(Json, ct) ?? [];
    }

    /// <summary>Загружает SKILL.md. Возвращает скилл или текст ошибки сервера.</summary>
    public async Task<(SkillInfo? Skill, string? Error)> UploadSkillAsync(string fileName, byte[] content, CancellationToken ct)
    {
        using var form = new MultipartFormDataContent();
        var file = new ByteArrayContent(content);
        file.Headers.ContentType = new System.Net.Http.Headers.MediaTypeHeaderValue("text/markdown");
        form.Add(file, "file", fileName);
        using var request = new HttpRequestMessage(HttpMethod.Post, "api/skills") { Content = form };
        request.Headers.Authorization = new("Bearer", await GetTokenAsync(ct));
        using var response = await _http.SendAsync(request, ct);
        if (response.IsSuccessStatusCode)
            return (await response.Content.ReadFromJsonAsync<SkillInfo>(Json, ct), null);
        return (null, await ErrorMessageAsync(response, ct));
    }

    public async Task<bool> DeleteSkillAsync(Guid id, CancellationToken ct)
    {
        using var request = new HttpRequestMessage(HttpMethod.Delete, $"api/skills/{id}");
        request.Headers.Authorization = new("Bearer", await GetTokenAsync(ct));
        using var response = await _http.SendAsync(request, ct);
        return response.IsSuccessStatusCode;
    }

    public async Task<bool> SetSkillEnabledAsync(Guid id, bool enabled, CancellationToken ct)
    {
        using var request = new HttpRequestMessage(HttpMethod.Patch, $"api/skills/{id}") { Content = JsonContent.Create(new { enabled }) };
        request.Headers.Authorization = new("Bearer", await GetTokenAsync(ct));
        using var response = await _http.SendAsync(request, ct);
        return response.IsSuccessStatusCode;
    }

    private static async Task<string> ErrorMessageAsync(HttpResponseMessage response, CancellationToken ct)
    {
        try
        {
            var body = await response.Content.ReadFromJsonAsync<System.Text.Json.JsonElement>(Json, ct);
            if (body.ValueKind == System.Text.Json.JsonValueKind.Object && body.TryGetProperty("message", out var m) && m.GetString() is { Length: > 0 } text)
                return text;
        }
        catch (Exception ex) when (ex is System.Text.Json.JsonException or NotSupportedException) { }
        return $"сервер ответил {(int)response.StatusCode}";
    }

    public async Task<UsageInfo?> GetUsageAsync(CancellationToken ct)
    {
        using var request = new HttpRequestMessage(HttpMethod.Get, "api/subscription/usage");
        request.Headers.Authorization = new("Bearer", await GetTokenAsync(ct));
        using var response = await _http.SendAsync(request, ct);
        if (!response.IsSuccessStatusCode)
            return null;
        var body = await response.Content.ReadFromJsonAsync<UsageBody>(Json, ct);
        return body is null ? null : new UsageInfo(body.Tier ?? "Free", body.AgentUsed, body.AgentLimit, body.AgentResetsAt,
            body.CoworkUsed, body.CoworkLimit, body.CoworkResetsAt, body.AgentCachedTokens, body.CoworkCachedTokens, body.CacheHitDiscountPercent);
    }

    private string? _gitHubToken;
    private bool _gitHubTokenLoaded;

    /// <summary>GitHub-токен, сохранённый на сайте (null — не задан). Кэшируется на время сессии.</summary>
    public async Task<string?> GetGitHubTokenAsync(CancellationToken ct)
    {
        if (_gitHubTokenLoaded)
            return _gitHubToken;

        using var request = new HttpRequestMessage(HttpMethod.Get, "api/device/github-credential");
        request.Headers.Authorization = new("Bearer", await GetTokenAsync(ct));
        using var response = await _http.SendAsync(request, ct);
        if (response.StatusCode == HttpStatusCode.NoContent)
        {
            _gitHubTokenLoaded = true;
            return null;
        }
        response.EnsureSuccessStatusCode();

        var body = await response.Content.ReadFromJsonAsync<GitHubBody>(Json, ct);
        _gitHubToken = body?.Token;
        _gitHubTokenLoaded = true;
        return _gitHubToken;
    }

    public void Dispose()
    {
        _http.Dispose();
        _tokenLock.Dispose();
    }

    private sealed record TokenBody(string Token, DateTime ExpiresAtUtc);

    private sealed record GitHubBody(string? Token);

    private sealed record ChatListBody(List<ChatItem> Chats);

    private sealed record TranscriptBody(List<TranscriptMessage> Messages);

    // SHARE_TO_ADMIN: добавлено 2026-11-19 — ответ POST share-to-admin: id/createdAt/status.
    private sealed record ShareBody(string? Id, DateTime? CreatedAt, string? Status);

    private sealed record ClientBody(string? DownloadUrl, string? Version, string? GoogleClientId, string? GoogleClientSecret);

    private sealed record UsageBody(string? Tier, long AgentUsed, long AgentLimit, DateTime AgentResetsAt,
        long CoworkUsed, long CoworkLimit, DateTime CoworkResetsAt, long AgentCachedTokens, long CoworkCachedTokens, int CacheHitDiscountPercent);

    private sealed record RunBody(Guid Id, string? Status, string? Result);
}
