using System.Collections.Concurrent;
using System.Globalization;
using Microsoft.AspNetCore.StaticFiles;
using Microsoft.Playwright;

namespace ConexyAI.Service.Web;

// BROWSER_AUTOMATION: добавлено 2026-10-01 — маршрутизация запросов браузера вынесена из
// ConexyVisionService, чтобы её использовали ОБА потребителя: take_screenshot и browser_*.
// Логика и границы безопасности не изменились: рабочая область сервится со своего хоста, публичные
// http(s) идут через PublicUrlGuard, редиректы перепроверяются на каждом шаге, остальное блокируется.
public sealed class BrowserRouteHandler
{
    // H9: сколько байт одного файла рабочей области отдаётся браузеру и сколько перенаправлений он
    // может пройти за один запрос (каждый шаг проверяется заново).
    private const int MaxWorkspaceFileBytes = 20 * 1024 * 1024;
    private const int MaxRedirects = 5;

    private static readonly FileExtensionContentTypeProvider ContentTypes = new();

    private readonly BrowserRequestPolicy _policy;
    private readonly ILogger _logger;
    private readonly HttpClient _publicHttp;

    public BrowserRouteHandler(BrowserRequestPolicy policy, ILogger logger)
    {
        _policy = policy;
        _logger = logger;
        _publicHttp = new HttpClient(policy.CreatePinnedHandler(), disposeHandler: true)
        {
            Timeout = TimeSpan.FromSeconds(15),
        };
    }

    /// <summary>
    /// Every request of a page goes through here. Public http(s) is fetched by Playwright with redirects
    /// DISABLED and each hop re-checked — the browser's own redirect handling is not visible to routes
    /// ("the handler is only called for the first url"), so letting it follow redirects would reopen the
    /// SSRF hole this closes.
    /// </summary>
    public async Task HandleAsync(
        Guid chatId,
        IRoute route,
        ConcurrentDictionary<string, Task<BrowserRequestDecision>> verdicts,
        CancellationToken ct)
    {
        try
        {
            var url = route.Request.Url;
            var decision = await DecideCachedAsync(chatId, url, verdicts, ct);

            switch (decision.Action)
            {
                case BrowserRequestAction.ServeWorkspaceFile:
                    await ServeWorkspaceFileAsync(chatId, route, decision.FilePath!);
                    return;

                case BrowserRequestAction.Continue:
                    await route.ContinueAsync();
                    return;

                case BrowserRequestAction.FetchPublic:
                    await FetchPublicAsync(chatId, route, url, verdicts, ct);
                    return;

                case BrowserRequestAction.FetchPreview:
                {
                    var internalUri = _policy.MapPreview(chatId, new Uri(url));
                    if (internalUri is null)
                    {
                        await route.AbortAsync("connectionrefused");
                        return;
                    }

                    // Редиректы не следуем: браузер сам пройдёт по Location, и каждый шаг снова пойдёт через политику.
                    var response = await route.FetchAsync(new RouteFetchOptions { Url = internalUri.AbsoluteUri, MaxRedirects = 0, Timeout = 15000 });
                    await route.FulfillAsync(new RouteFulfillOptions { Response = response });
                    return;
                }

                default:
                    _logger.LogInformation("browser: blocked a request ({Reason}).", decision.Reason);
                    await route.AbortAsync("blockedbyclient");
                    return;
            }
        }
        catch (Exception ex)
        {
            // The page may already be closed; a failed sub-resource must not break the caller.
            _logger.LogDebug(ex, "browser: request handling failed; aborting it.");
            try { await route.AbortAsync("failed"); } catch { /* route already handled or page closed */ }
        }
    }

    private async Task FetchPublicAsync(
        Guid chatId,
        IRoute route,
        string url,
        ConcurrentDictionary<string, Task<BrowserRequestDecision>> verdicts,
        CancellationToken ct)
    {
        var current = new Uri(url);
        var documentHost = current.Host;
        var pageContext = route.Request.Frame?.Page?.Context;
        var method = route.Request.Method;
        var initialPostData = route.Request.PostDataBuffer;
        using var timeout = CancellationTokenSource.CreateLinkedTokenSource(ct);
        timeout.CancelAfter(TimeSpan.FromSeconds(45));

        for (var hop = 0; ; hop++)
        {
            // BROWSER_DNS_PINNING: route.FetchAsync performs its own DNS lookup. Use the same
            // connect-time pinned transport as fetch_web_page so a rebinding answer cannot redirect
            // this socket to loopback, RFC1918 or cloud metadata.
            using var request = new HttpRequestMessage(new HttpMethod(method), current);
            var postData = method == route.Request.Method ? initialPostData : null;
            if (postData is { Length: > 0 })
                request.Content = new ByteArrayContent(postData);
            // BROWSER_REDIRECT_CREDENTIALS: a redirect to another host must not carry the first host's
            // cookies or Authorization header (the same rule PcTools applies to its redirect hops).
            var crossHost = !current.Host.Equals(documentHost, StringComparison.OrdinalIgnoreCase);
            foreach (var (name, value) in await route.Request.AllHeadersAsync())
            {
                // Hop-by-hop and framing headers belong to the connection being replaced, not to the
                // document: forwarding them either throws or corrupts the body length.
                if (IsHopByHop(name) || name.Equals("content-length", StringComparison.OrdinalIgnoreCase))
                    continue;
                if (crossHost && IsCredentialHeader(name))
                    continue;
                if (!request.Headers.TryAddWithoutValidation(name, value) && request.Content is not null)
                    request.Content.Headers.TryAddWithoutValidation(name, value);
            }
            using var response = await _publicHttp.SendAsync(request, HttpCompletionOption.ResponseHeadersRead, timeout.Token);
            var status = (int)response.StatusCode;
            if (status is not (301 or 302 or 303 or 307 or 308))
            {
                var headers = response.Headers.Concat(response.Content.Headers)
                    .Where(h => !IsHopByHop(h.Key)
                                && !h.Key.Equals("content-length", StringComparison.OrdinalIgnoreCase)
                                && !h.Key.Equals("set-cookie", StringComparison.OrdinalIgnoreCase)
                                // HttpClient already decompressed the body; a stale encoding header
                                // would make the browser decode it a second time.
                                && !h.Key.Equals("content-encoding", StringComparison.OrdinalIgnoreCase))
                    .GroupBy(h => h.Key, StringComparer.OrdinalIgnoreCase)
                    .ToDictionary(g => g.Key, g => string.Join(", ", g.SelectMany(h => h.Value)), StringComparer.OrdinalIgnoreCase);
                await ApplySetCookiesAsync(pageContext, response, current);
                await route.FulfillAsync(new RouteFulfillOptions
                {
                    Status = status,
                    Headers = headers,
                    BodyBytes = await response.Content.ReadAsByteArrayAsync(timeout.Token),
                });
                return;
            }

            if (hop >= MaxRedirects || response.Headers.Location is null)
            {
                await route.AbortAsync("blockedbyclient");
                return;
            }
            var next = new Uri(current, response.Headers.Location);
            var decision = await _policy.DecideAsync(chatId, next.AbsoluteUri, timeout.Token);
            if (decision.Action != BrowserRequestAction.FetchPublic)
            {
                _logger.LogInformation("browser: blocked a redirect ({Reason}).", decision.Reason);
                await route.AbortAsync("blockedbyclient");
                return;
            }
            current = next;
            if (status is 301 or 302 or 303)
                method = "GET";
        }
    }

    /// <summary>
    /// BROWSER_COOKIES: Set-Cookie нельзя склеить в словарь заголовков — значений несколько, а в Expires
    /// есть запятые, поэтому cookie ставятся в контекст напрямую, а заголовок из ответа убирается.
    /// </summary>
    private static async Task ApplySetCookiesAsync(IBrowserContext? context, HttpResponseMessage response, Uri url)
    {
        if (context is null || !response.Headers.TryGetValues("Set-Cookie", out var values))
            return;

        var cookies = values.Select(raw => TryParseCookie(raw, url)).OfType<Cookie>().ToList();
        if (cookies.Count == 0)
            return;
        try
        {
            await context.AddCookiesAsync(cookies);
        }
        catch (PlaywrightException)
        {
            // Page/context already gone: the body is still served, the browser just loses this cookie.
        }
    }

    private static Cookie? TryParseCookie(string raw, Uri url)
    {
        var segments = raw.Split(';');
        var pair = segments[0];
        var equals = pair.IndexOf('=');
        if (equals <= 0)
            return null;
        var name = pair[..equals].Trim();
        if (name.Length == 0)
            return null;

        var cookie = new Cookie { Name = name, Value = pair[(equals + 1)..].Trim(), Path = "/" };
        var hasDomain = false;
        foreach (var segment in segments.Skip(1))
        {
            var part = segment.Trim();
            var separator = part.IndexOf('=');
            var key = (separator < 0 ? part : part[..separator]).Trim();
            var value = separator < 0 ? string.Empty : part[(separator + 1)..].Trim();
            switch (key.ToLowerInvariant())
            {
                case "domain":
                    if (value.Length > 0)
                    {
                        cookie.Domain = value.TrimStart('.');
                        hasDomain = true;
                    }
                    break;
                case "path":
                    if (value.StartsWith('/'))
                        cookie.Path = value;
                    break;
                case "expires":
                    if (DateTimeOffset.TryParse(value, CultureInfo.InvariantCulture,
                            DateTimeStyles.AssumeUniversal | DateTimeStyles.AdjustToUniversal, out var expires))
                        cookie.Expires = expires.ToUnixTimeSeconds();
                    break;
                case "max-age":
                    if (long.TryParse(value, NumberStyles.Integer, CultureInfo.InvariantCulture, out var seconds))
                        cookie.Expires = DateTimeOffset.UtcNow.AddSeconds(seconds).ToUnixTimeSeconds();
                    break;
                case "httponly":
                    cookie.HttpOnly = true;
                    break;
                case "secure":
                    cookie.Secure = true;
                    break;
                case "samesite":
                    cookie.SameSite = value.ToLowerInvariant() switch
                    {
                        "strict" => SameSiteAttribute.Strict,
                        "none" => SameSiteAttribute.None,
                        _ => SameSiteAttribute.Lax,
                    };
                    break;
            }
        }

        // Host-only cookie (no Domain attribute): bind it to this exact origin via Url.
        if (!hasDomain)
            cookie.Url = url.GetLeftPart(UriPartial.Authority);
        return cookie;
    }

    private static bool IsCredentialHeader(string name) =>
        name.Equals("cookie", StringComparison.OrdinalIgnoreCase)
        || name.Equals("authorization", StringComparison.OrdinalIgnoreCase)
        || name.Equals("proxy-authorization", StringComparison.OrdinalIgnoreCase);

    private static bool IsHopByHop(string name) =>
        name.Equals("connection", StringComparison.OrdinalIgnoreCase)
        || name.Equals("keep-alive", StringComparison.OrdinalIgnoreCase)
        || name.Equals("proxy-connection", StringComparison.OrdinalIgnoreCase)
        || name.Equals("transfer-encoding", StringComparison.OrdinalIgnoreCase)
        || name.Equals("upgrade", StringComparison.OrdinalIgnoreCase)
        || name.Equals("te", StringComparison.OrdinalIgnoreCase)
        || name.Equals("trailer", StringComparison.OrdinalIgnoreCase)
        || name.Equals("host", StringComparison.OrdinalIgnoreCase);

    private async Task ServeWorkspaceFileAsync(Guid chatId, IRoute route, string fullPath)
    {
        var info = new FileInfo(fullPath);
        if (!info.Exists || info.Length > MaxWorkspaceFileBytes)
        {
            await route.FulfillAsync(new RouteFulfillOptions { Status = 404, ContentType = "text/plain", Body = "Not found" });
            return;
        }

        if (!ContentTypes.TryGetContentType(fullPath, out var contentType))
            contentType = "application/octet-stream";

        await route.FulfillAsync(new RouteFulfillOptions
        {
            Status = 200,
            ContentType = contentType,
            BodyBytes = await _policy.ReadWorkspaceFileAsync(chatId, fullPath, CancellationToken.None),
        });
    }

    private Task<BrowserRequestDecision> DecideCachedAsync(
        Guid chatId,
        string url,
        ConcurrentDictionary<string, Task<BrowserRequestDecision>> verdicts,
        CancellationToken ct)
    {
        // Public verdicts are deliberately not cached by origin: the pinned transport rechecks
        // every connection, and a cached public answer must not outlive a DNS change.
        return _policy.DecideAsync(chatId, url, ct);
    }
}
