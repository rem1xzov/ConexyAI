using System.Globalization;
using System.Security.Cryptography;
using ConexyAI.Configuration;
using ConexyAI.Contract;
using ConexyAI.Entity;
using ConexyAI.Extensions;
using ConexyAI.Repository;
using ConexyAI.Service;
using ConexyAI.Service.Auth;
// EMAIL_VERIFICATION: добавлено 2026-09-24
using ConexyAI.Service.Email;
using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Mvc;
using Microsoft.AspNetCore.RateLimiting;
using Microsoft.AspNetCore.WebUtilities;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Options;

namespace ConexyAI.Controller;

[ApiController]
[Route("api/auth")]
public class AuthController : ControllerBase
{
    private const string StateCookieName = "__Host-conexy_github_oauth";
    private const string LocalStateCookieName = "conexy_local_github_oauth";
    private const string GitHubSignupPath = "/api/auth/github/signup";
    private const string GitHubSignupCookieName = "__Host-conexy_github_signup";
    private const string LocalGitHubSignupCookieName = "conexy_local_github_signup";
    private const string DomainSsoCookieName = "__Host-conexy_domain_sso";
    // GITHUB_OAUTH: добавлено 2026-09-19
    // SEC_COOKIE_PREFIX: префикс __Host- запрещает браузеру принимать эту cookie с Domain=, без Secure или
    // с Path ≠ /. Иначе сервис пользователя на {id}.preview.conexyai.ru (его Set-Cookie проксируется как есть)
    // мог поставить conexy_auth с Domain=conexyai.ru и подсунуть жертве свою сессию (fixation).
    private const string AuthCookieName = "__Host-conexy_auth";
    // Старое имя больше НЕ читается (его как раз и подделывают), только стирается при выходе/сбросе.
    private const string LegacyAuthCookieName = "conexy_auth";

    // MOBILE_HANDOFF: вход из Android-приложения. Google запрещает OAuth внутри WebView, поэтому
    // логин идёт в системном браузере, а сессия возвращается приложению одноразовым кодом:
    // браузер → conexy.app://auth?code=… → приложение меняет код на JWT.
    private const string MobileRedirectUri = "conexy.app://auth";
    private const string MobileOutdatedMessage =
        "Эта версия приложения ConexyAI устарела. Обновите приложение до последней версии и войдите снова.";
    // HANDOFF_PERSIST: добавлено 2026-11-29 — коды обоих потоков (mobile handoff и DOMAIN_SSO)
    // выдаёт и гасит IHandoffCodeService поверх БД. Раньше это были статические словари в этом
    // контроллере: рестарт API или вторая реплика теряли код, и вход обрывался. Срок жизни кода
    // остался прежним — 2 минуты (HandoffCodeService.Ttl).

    // DOMAIN_SSO: cookies remain host-only. A destination browser starts the transfer, and a
    // valid source session produces a two-minute code bound to that browser, destination host,
    // and source token version. The destination redeems it once and keeps the original version.
    private readonly ITokenService _tokenService;
    private readonly IWebHostEnvironment _environment;
    // GITHUB_OAUTH: добавлено 2026-09-19
    private readonly IGitHubOAuthService _gitHubOAuthService;
    private readonly GitHubOAuthOptions _gitHubOAuthOptions;
    private readonly IUserRepository _userRepository;
    private readonly ILogger<AuthController> _logger;
    // EMAIL_AUTH: добавлено 2026-09-19
    private readonly IEmailAuthService _emailAuthService;
    // TOKEN_REVOCATION: добавлено 2026-09-24 (ревью M19)
    private readonly ITokenRevocationValidator _revocation;
    // EMAIL_VERIFICATION: добавлено 2026-09-24
    private readonly IEmailVerificationService _emailVerification;
    // HANDOFF_PERSIST: добавлено 2026-11-29 — durable одноразовые коды вместо статических словарей.
    private readonly IHandoffCodeService _handoffCodes;

    public AuthController(
        ITokenService tokenService,
        IWebHostEnvironment environment,
        IGitHubOAuthService gitHubOAuthService,
        IOptions<GitHubOAuthOptions> gitHubOAuthOptions,
        IUserRepository userRepository,
        ILogger<AuthController> logger,
        IEmailAuthService emailAuthService,
        ITokenRevocationValidator revocation,
        IEmailVerificationService emailVerification,
        IHandoffCodeService handoffCodes)
    {
        _tokenService = tokenService;
        _environment = environment;
        _gitHubOAuthService = gitHubOAuthService;
        _gitHubOAuthOptions = gitHubOAuthOptions.Value;
        _userRepository = userRepository;
        _logger = logger;
        _emailAuthService = emailAuthService;
        _revocation = revocation;
        _emailVerification = emailVerification;
        _handoffCodes = handoffCodes;
    }

    /// <summary>
    /// Issues a signed JWT for local development/testing only. In production the
    /// token must come from the real identity provider, so this endpoint is
    /// hidden (404) outside the Development environment.
    /// </summary>
    [HttpPost("dev-token")]
    public async Task<ActionResult<TokenResponse>> CreateDevToken(
        [FromQuery] Guid? userId = null,
        CancellationToken ct = default)
    {
        if (!_environment.IsDevelopment())
        {
            return NotFound();
        }

        var effectiveUserId = userId ?? Guid.NewGuid();

        // GITHUB_OAUTH: добавлено 2026-09-19 — ensure the dev user exists so the new
        // FK constraints on user-scoped tables stay satisfiable during local testing.
        await _userRepository.EnsureExistsAsync(effectiveUserId, ct);

        // TOKEN_REVOCATION: 2026-09-24 — токен несёт текущие TokenVersion/IsAdmin из БД.
        var user = await _userRepository.GetByIdAsync(effectiveUserId, ct);
        return Ok(_tokenService.CreateToken(user!));
    }

    // GITHUB_OAUTH: добавлено 2026-09-19
    /// <summary>Starts the GitHub OAuth flow: sets a CSRF <c>state</c> cookie and redirects to GitHub.</summary>
    [HttpGet("github/login")]
    [EnableRateLimiting(AuthRateLimitPolicies.GitHubOAuth)]
    public IActionResult GitHubLogin() => StartGitHubLogin();

    // MOBILE_HANDOFF: точка входа для приложения.
    // SEC_MOBILE_PKCE: приложение обязано прислать code_challenge (S256). Код из deep link без verifier
    // бесполезен, поэтому чужое приложение, перехватившее conexy.app://, или сайт, открывший этот URL
    // в браузере жертвы, сессию не получат. Уже залогиненному пользователю код больше не
    // выдаётся молча: сначала страница подтверждения, сам код — только по POST с неё.
    /// <summary>Starts the login flow for the Android app and returns the session via a one-time code.</summary>
    [HttpGet("mobile")]
    [EnableRateLimiting(AuthRateLimitPolicies.GitHubOAuth)]
    public async Task<IActionResult> MobileLogin(
        [FromQuery] string? redirect,
        [FromQuery(Name = "code_challenge")] string? codeChallenge,
        [FromQuery(Name = "code_challenge_method")] string? codeChallengeMethod,
        CancellationToken ct)
    {
        // MOBILE_REDIRECT: только наш собственный scheme — иначе это открытый редирект с токеном.
        if (!string.Equals(redirect, MobileRedirectUri, StringComparison.Ordinal))
            return BadRequest(new { error = "unsupported_redirect" });

        // Старые APK (1.0.x) challenge не шлют — они получают понятную просьбу обновиться.
        if (!IsValidCodeChallenge(codeChallenge)
            || (codeChallengeMethod is not null && !string.Equals(codeChallengeMethod, "S256", StringComparison.Ordinal)))
            return MobileMessagePage(StatusCodes.Status400BadRequest, MobileOutdatedMessage);

        if (Request.Cookies[AuthCookieName] is { Length: > 0 } cookie
            && await ValidateCookieTokenAsync(cookie, ct) is { } session)
        {
            return await MobileConfirmPageAsync(session, codeChallenge!, ct);
        }

        return StartGitHubLogin(codeChallenge);
    }

    // SEC_MOBILE_PKCE: подтверждение «Войти в приложение как …». Cookie сессии SameSite=Lax на кросс-сайтовый
    // POST не уходит, а Origin/Sec-Fetch-Site дополнительно отсекают чужие формы.
    /// <summary>Issues the one-time code after the signed-in user confirmed the app login.</summary>
    [HttpPost("mobile/confirm")]
    [EnableRateLimiting(AuthRateLimitPolicies.GitHubOAuth)]
    public async Task<IActionResult> MobileConfirm(
        [FromForm(Name = "code_challenge")] string? codeChallenge, CancellationToken ct)
    {
        if (!IsSameOriginRequest())
            return MobileMessagePage(StatusCodes.Status403Forbidden, "Запрос отклонён. Вернитесь в приложение и нажмите «Войти» ещё раз.");

        if (!IsValidCodeChallenge(codeChallenge))
            return MobileMessagePage(StatusCodes.Status400BadRequest, MobileOutdatedMessage);

        if (Request.Cookies[AuthCookieName] is not { Length: > 0 } cookie
            || await ValidateCookieTokenAsync(cookie, ct) is not { } session)
            return MobileMessagePage(StatusCodes.Status401Unauthorized, "Сессия на сайте не найдена. Вернитесь в приложение и нажмите «Войти» ещё раз.");

        _logger.LogInformation("Mobile login: the user {UserId} confirmed reusing the browser session.", session.Principal.FindFirst("sub")?.Value);

        // HANDOFF_PERSIST: код привязан к пользователю (FK в БД), как и токен из сессии.
        if (!session.Principal.TryGetUserId(out var userId))
            return MobileMessagePage(StatusCodes.Status401Unauthorized, "Сессия на сайте не найдена. Вернитесь в приложение и нажмите «Войти» ещё раз.");

        return await MobileReturnAsync(session.Response, codeChallenge!, userId, ct);
    }

    // MOBILE_HANDOFF: обмен одноразового кода на сессию. Код живёт две минуты и удаляется при
    // первом использовании, поэтому перехват deep link не даёт долговременного доступа.
    // SEC_MOBILE_PKCE: и без code_verifier, который знает только начавшее вход приложение, код ничего не стоит.
    // Код сжигается и при неверном verifier — перебирать нечего.
    // VISUAL_DESKTOP: у кода визуального десктопа Challenge пустой — этот код выпущен сервером уже
    // аутентифицированному клиенту и доставлен в его собственное локальное окно, поэтому PKCE к нему
    // не применяется и code_verifier не требуется (проверка ниже срабатывает только для мобильных кодов).
    // HANDOFF_PERSIST: код гасится атомарно в БД до проверки verifier, поэтому одновременные обмены
    // (или реплики) дают ровно одного победителя, а неудачная попытка тоже сжигает код.
    /// <summary>Exchanges the one-time handoff code from the app link (plus the PKCE verifier) for a JWT.</summary>
    [HttpPost("handoff")]
    [EnableRateLimiting(AuthRateLimitPolicies.GitHubOAuth)]
    public async Task<IActionResult> ExchangeHandoff(
        [FromBody] MobileHandoffRequest? request, CancellationToken ct)
    {
        if (request?.Code is not { Length: > 0 } code)
            return BadRequest(new { error = "code_expired" });

        var entry = await _handoffCodes.ConsumeAsync(code, HandoffCodeKind.Mobile, ct);
        if (entry is null || entry.Token is not { } token)
            return BadRequest(new { error = "code_expired" });

        if (entry.PkceChallenge.Length > 0 && !VerifyPkce(request.CodeVerifier, entry.PkceChallenge))
            return BadRequest(new { error = "invalid_code_verifier", message = MobileOutdatedMessage });

        return Ok(token);
    }

    // VISUAL_DESKTOP: «визуальный рабочий стол» — консольный клиент открывает веб-приложение в своём
    // отдельном окне Chromium (app-mode) и должен войти в него без второго ручного логина. Код
    // выпускается по уже аутентифицированному JWT вызывающего клиента и доставляется в его же
    // локальное окно (не через публичный deep link, как мобильный handoff), поэтому PKCE здесь не
    // нужен: перехватить код можно только вместе с самой сессией клиента. Код живёт две минуты и
    // сжигается при первом обмене, как и мобильный.
    // DESKTOP_HANDOFF_SCOPE: добавлено 2026-11-29 (security review, HIGH). Раньше вызывающий клиент
    // мог быть десктопной сессией (`src=device`, токен из обмена device-ключа), а эндпоинт выдавал
    // ОБЫЧНЫЙ JWT — один утёкший ключ десктопа превращался в полную сессию пользователя (настройки,
    // MCP-токены, админка), минуя границу device-scope. Теперь область токена наследуется: из
    // десктопной сессии код обменивается только на device-токен, привязанный к тому же ключу.
    // Легальный сценарий не ломается: окно авторизуется и работает (чат, агент, ПК), но остаётся
    // десктопной сессией — как и сам клиент, который этот код запросил.
    /// <summary>Issues a one-time handoff code for the desktop client's visual app window.</summary>
    [HttpPost("desktop-handoff")]
    [Authorize]
    [EnableRateLimiting(AuthRateLimitPolicies.DeviceToken)]
    public async Task<IActionResult> DesktopHandoff(CancellationToken ct)
    {
        if (!User.TryGetUserId(out var userId))
            return Unauthorized();

        var user = await _userRepository.GetByIdAsync(userId, ct);
        if (user is null)
            return Unauthorized();

        TokenResponse token;
        if (User.FindFirst(ITokenService.DeviceSourceClaim)?.Value == ITokenService.DeviceSourceValue)
        {
            // device-токены без dkid отсекает конвейер аутентификации; здесь — защита от будущих
            // изменений, при которых такой токен всё же дойдёт до контроллера.
            if (!Guid.TryParse(User.FindFirst(ITokenService.DeviceKeyIdClaim)?.Value, out var deviceKeyId))
            {
                return StatusCode(StatusCodes.Status403Forbidden, new
                {
                    error = "DEVICE_SCOPE_FORBIDDEN",
                    message = "Десктопная сессия не привязана к ключу — окно нужно открыть заново после обновления клиента."
                });
            }

            token = _tokenService.CreateDeviceToken(user, deviceKeyId);
        }
        else
        {
            token = _tokenService.CreateToken(user);
        }

        // Тот же одноразовый код, что у мобильного handoff (16 случайных байт hex), но с пустым
        // Challenge — признаком того, что PKCE-verifier при обмене не требуется. Код лежит в БД,
        // поэтому переживает рестарт API и виден второй реплике.
        var code = await _handoffCodes.IssueMobileAsync(userId, token, string.Empty, ct);

        // Код — это сессия: ответ не должен осесть ни в одном кеше.
        Response.Headers.CacheControl = "no-store";
        return Ok(new { code });
    }

    /// <summary>Exchanges a full session for a two-minute token usable only by the SignalR hub.</summary>
    [HttpPost("hub-ticket")]
    [Authorize]
    [EnableRateLimiting(AuthRateLimitPolicies.DeviceToken)]
    public async Task<IActionResult> HubTicket(CancellationToken ct)
    {
        if (!User.TryGetUserId(out var userId))
            return Unauthorized();
        var user = await _userRepository.GetByIdAsync(userId, ct);
        if (user is null)
            return Unauthorized();

        Guid? deviceKeyId = Guid.TryParse(User.FindFirst(ITokenService.DeviceKeyIdClaim)?.Value, out var keyId)
            ? keyId
            : null;
        Response.Headers.CacheControl = "no-store";
        return Ok(_tokenService.CreateHubToken(user, deviceKeyId));
    }

    // DOMAIN_SSO: the destination prepares a private browser secret before leaving the page.
    // Only its hash travels to the source domain; the actual cookie is never included in a URL.
    public sealed record DomainSsoPrepareRequest(string? SourceHost, string? Next);

    [HttpPost("domain/prepare")]
    [EnableRateLimiting(AuthRateLimitPolicies.DomainSso)]
    public IActionResult DomainPrepare([FromBody] DomainSsoPrepareRequest? request)
    {
        SetDomainSsoResponseHeaders();
        if (!IsProductSsoRequest() || !IsSameOriginRequest())
            return StatusCode(StatusCodes.Status403Forbidden);
        if (request?.SourceHost is not { } source || !ProductDomains.IsKnownHost(source)
            || string.Equals(source, Request.Host.Host, StringComparison.OrdinalIgnoreCase))
            return BadRequest(new { error = "unsupported_source" });

        var verifier = Request.Cookies[DomainSsoCookieName];
        if (!IsValidCodeChallenge(verifier))
            verifier = GenerateState();

        // Reusing the still-valid secret lets two tabs in the same browser finish independently.
        var cookie = AuthCookieOptions(null);
        cookie.MaxAge = HandoffCodeService.Ttl;
        Response.Cookies.Append(DomainSsoCookieName, verifier!, cookie);

        var destination = $"https://{Request.Host.Host.ToLowerInvariant()}{ProductDomains.SafeLocalPath(request.Next)}";
        var url = QueryHelpers.AddQueryString($"https://{source.ToLowerInvariant()}/api/auth/domain/start",
            new Dictionary<string, string?> { ["to"] = destination, ["browser_challenge"] = DomainBrowserChallenge(verifier!) });
        return Ok(new { url });
    }

    /// <summary>Issues a browser-bound code from a valid source-domain session.</summary>
    [HttpGet("domain/start")]
    [EnableRateLimiting(AuthRateLimitPolicies.DomainSso)]
    public async Task<IActionResult> DomainStart([FromQuery] string? to,
        [FromQuery(Name = "browser_challenge")] string? browserChallenge, CancellationToken ct)
    {
        SetDomainSsoResponseHeaders();
        if (!IsProductSsoRequest() || !TryParseDomainTarget(to, out var host, out var path))
            return BadRequest(new { error = "unsupported_target" });

        // An older frontend without the new browser challenge safely falls back to regular sign-in.
        if (!IsValidCodeChallenge(browserChallenge)
            || Request.Cookies[AuthCookieName] is not { Length: > 0 } cookie
            || await ValidateCookieTokenAsync(cookie, ct) is not { } session
            || !session.Principal.TryGetUserId(out var userId)
            || !int.TryParse(session.Principal.FindFirst(TokenRevocationValidator.TokenVersionClaim)?.Value,
                NumberStyles.None, CultureInfo.InvariantCulture, out var tokenVersion))
            return Redirect(NoDomainSession($"https://{host}{path}"));

        // Capture the version actually signed into the source token, never a freshly loaded one.
        var code = await _handoffCodes.IssueDomainAsync(userId, host, tokenVersion, browserChallenge!, ct);
        return Redirect(QueryHelpers.AddQueryString($"https://{host}/api/auth/domain/consume",
            new Dictionary<string, string?> { ["code"] = code, ["next"] = path }));
    }

    /// <summary>Exchanges a live domain code using the original destination browser's secret.</summary>
    [HttpGet("domain/consume")]
    [EnableRateLimiting(AuthRateLimitPolicies.DomainSso)]
    public async Task<IActionResult> DomainConsume(
        [FromQuery] string? code, [FromQuery] string? next, CancellationToken ct)
    {
        SetDomainSsoResponseHeaders();
        var landing = ProductDomains.SafeLocalPath(next);
        if (!IsProductSsoRequest())
            return BadRequest(new { error = "unsupported_target" });

        if (code is not { Length: > 0 } || Request.Cookies[DomainSsoCookieName] is not { } verifier
            || !IsValidCodeChallenge(verifier))
            return LocalRedirect(NoDomainSession(landing));

        var entry = await _handoffCodes.ConsumeDomainAsync(code, Request.Host.Host,
            DomainBrowserChallenge(verifier), ct);
        if (entry is null)
            return LocalRedirect(NoDomainSession(landing));

        // Check the fresh database state (not the in-process auth cache), before issuing any cookie.
        var current = await _userRepository.GetAuthStateAsync(entry.UserId, ct);
        if (current is null || current.TokenVersion != entry.TokenVersion)
            return LocalRedirect(NoDomainSession(landing));

        // The user may have finished another login while this browser navigation was in flight.
        if (Request.Cookies[AuthCookieName] is { Length: > 0 } existing
            && await ValidateCookieTokenAsync(existing, ct) is not null)
            return LocalRedirect(landing);

        // A revocation racing between the comparison and signing still makes this cookie stale:
        // the exchanged token must carry the captured source version, never a newer one.
        SetAuthCookie(_tokenService.CreateToken(entry.UserId, current.IsAdmin, entry.TokenVersion));
        _logger.LogInformation("Domain SSO: session handed over to {Host} for user {UserId}.", Request.Host.Host, entry.UserId);
        return LocalRedirect(landing);
    }

    private bool IsProductSsoRequest() => Request.IsHttps && (Request.Host.Port is null or 443)
        && ProductDomains.IsKnownHost(Request.Host.Host);

    private void SetDomainSsoResponseHeaders()
    {
        Response.Headers.CacheControl = "no-store";
        Response.Headers["Referrer-Policy"] = "no-referrer";
    }

    private static string DomainBrowserChallenge(string verifier) =>
        Base64Url(SHA256.HashData(System.Text.Encoding.ASCII.GetBytes(verifier)));

    private static string NoDomainSession(string url) => QueryHelpers.AddQueryString(url, "sso", "none");

    /// <summary>Accepts only standard HTTPS on a different configured product host.</summary>
    private bool TryParseDomainTarget(string? to, out string host, out string path)
    {
        host = string.Empty;
        path = "/";
        if (!Uri.TryCreate(to, UriKind.Absolute, out var uri) || uri.Scheme != Uri.UriSchemeHttps
            || !uri.IsDefaultPort || uri.UserInfo.Length != 0 || !ProductDomains.IsKnownHost(uri.Host)
            || string.Equals(uri.Host, Request.Host.Host, StringComparison.OrdinalIgnoreCase))
            return false;

        host = uri.Host.ToLowerInvariant();
        path = ProductDomains.SafeLocalPath(uri.PathAndQuery + uri.Fragment);
        return true;
    }

    /// <summary>RFC 7636 S256 challenge: base64url (no padding) of a SHA-256 digest = 43 characters.</summary>
    public static bool IsValidCodeChallenge(string? challenge) =>
        challenge is { Length: 43 } && challenge.All(IsBase64UrlChar);

    /// <summary>Checks <c>BASE64URL(SHA256(ASCII(verifier))) == challenge</c> in constant time.</summary>
    public static bool VerifyPkce(string? verifier, string challenge)
    {
        // RFC 7636 §4.1: 43..128 символов из [A-Z a-z 0-9 - . _ ~].
        if (verifier is not { Length: >= 43 and <= 128 } || !verifier.All(c => IsBase64UrlChar(c) || c is '.' or '~'))
            return false;

        var computed = Base64Url(SHA256.HashData(System.Text.Encoding.ASCII.GetBytes(verifier)));
        return CryptographicOperations.FixedTimeEquals(
            System.Text.Encoding.ASCII.GetBytes(computed),
            System.Text.Encoding.ASCII.GetBytes(challenge));
    }

    private static bool IsBase64UrlChar(char c) =>
        c is >= 'A' and <= 'Z' or >= 'a' and <= 'z' or >= '0' and <= '9' or '-' or '_';

    private static string Base64Url(byte[] bytes) =>
        Convert.ToBase64String(bytes).TrimEnd('=').Replace('+', '-').Replace('/', '_');

    // SEC_MOBILE_PKCE: форма подтверждения должна прийти с нашего же origin (браузеры шлют Origin на POST).
    private bool IsSameOriginRequest()
    {
        if (Request.Headers["Sec-Fetch-Site"] is { Count: > 0 } fetchSite && fetchSite.ToString() != "same-origin")
            return false;

        // A cookie authenticates the user, not the page that initiated the request.
        // Match the exact scheme, host, and effective port, not merely a sibling site.
        if (!Uri.TryCreate(Request.Headers.Origin.ToString(), UriKind.Absolute, out var origin)
            || origin.AbsolutePath != "/" || origin.Query.Length > 0 || origin.Fragment.Length > 0
            || origin.UserInfo.Length > 0)
            return false;
        return Uri.TryCreate(Request.Scheme + "://" + Request.Host.Value, UriKind.Absolute, out var expected)
            && string.Equals(expected.GetLeftPart(UriPartial.Authority), origin.GetLeftPart(UriPartial.Authority),
                StringComparison.OrdinalIgnoreCase);
    }

    private async Task<IActionResult> MobileConfirmPageAsync(ValidatedToken session, string codeChallenge, CancellationToken ct)
    {
        string account = "ваш аккаунт";
        if (session.Principal.TryGetUserId(out var userId)
            && await _userRepository.GetByIdAsync(userId, ct) is { } user)
        {
            account = user.Email ?? user.GitHubUsername ?? account;
        }

        var encodedAccount = System.Net.WebUtility.HtmlEncode(account);
        var encodedChallenge = System.Net.WebUtility.HtmlEncode(codeChallenge);
        return MobileHtml(StatusCodes.Status200OK,
            $"<p style=\"margin:0;text-align:center;padding:0 24px\">Войти в приложение ConexyAI как <b>{encodedAccount}</b>?</p>" +
            "<form method=\"post\" action=\"/api/auth/mobile/confirm\" style=\"margin:0\">" +
            $"<input type=\"hidden\" name=\"code_challenge\" value=\"{encodedChallenge}\">" +
            "<button type=\"submit\" style=\"border:0;border-radius:10px;padding:12px 22px;background:#0e7490;" +
            "color:#fff;font:inherit;font-weight:600;cursor:pointer\">Войти</button></form>" +
            "<a style=\"color:#9aa4b2\" href=\"/\">Отмена</a>");
    }

    private ContentResult MobileMessagePage(int statusCode, string message) =>
        MobileHtml(statusCode, $"<p style=\"margin:0;text-align:center;padding:0 24px\">{System.Net.WebUtility.HtmlEncode(message)}</p>");

    private ContentResult MobileHtml(int statusCode, string body, string lang = "ru")
    {
        Response.Headers.CacheControl = "no-store";
        // Страницу подтверждения нельзя встраивать во фрейм (clickjacking кнопки «Войти»).
        Response.Headers.XFrameOptions = "DENY";
        Response.Headers.ContentSecurityPolicy = "default-src 'none'; style-src 'unsafe-inline'; form-action 'self'; frame-ancestors 'none'";
        return new ContentResult
        {
            StatusCode = statusCode,
            ContentType = "text/html; charset=utf-8",
            Content =
                $"<!DOCTYPE html><html lang=\"{lang}\"><head><meta charset=\"utf-8\">" +
                "<meta name=\"viewport\" content=\"width=device-width,initial-scale=1\">" +
                "<title>ConexyAI</title></head>" +
                "<body style=\"margin:0;height:100vh;display:flex;flex-direction:column;gap:16px;align-items:center;" +
                "justify-content:center;background:#0a0a0a;color:#f2f4f8;font:16px/1.5 -apple-system,Segoe UI,Roboto,sans-serif\">" +
                body +
                "</body></html>",
        };
    }

    private IActionResult StartGitHubLogin(string? challenge = null)
    {
        var state = GenerateState();
        var (name, options) = GitHubStateCookie();
        // Keep the mobile PKCE challenge and mode with the exact request state, never in independent
        // cookies that an untrusted sibling host can set. Regular web login has no mobile suffix.
        Response.Cookies.Append(name, challenge is null ? state : state + "." + challenge, options);
        Response.Headers.CacheControl = "no-store";
        return Redirect(_gitHubOAuthService.BuildLoginUrl(state));
    }

    private (string Name, CookieOptions Options) GitHubStateCookie()
    {
        // Only plain-HTTP loopback development may use a non-prefixed cookie. Production never
        // reads that name. __Host requires Secure, Path=/, and the complete absence of Domain.
        var host = Request.Host.Host;
        var localHttp = _environment.IsDevelopment() && !Request.IsHttps &&
            (string.Equals(host, "localhost", StringComparison.OrdinalIgnoreCase) ||
                (System.Net.IPAddress.TryParse(host.Trim('[', ']'), out var ip) && System.Net.IPAddress.IsLoopback(ip)));
        return (localHttp ? LocalStateCookieName : StateCookieName, new CookieOptions
        {
            HttpOnly = true,
            Secure = !localHttp,
            Path = "/",
            SameSite = SameSiteMode.Lax,
            IsEssential = true,
            MaxAge = TimeSpan.FromMinutes(10)
        });
    }

    // GITHUB_OAUTH: добавлено 2026-09-19
    /// <summary>
    /// Handles the GitHub OAuth callback: validates state, exchanges the code, upserts the
    /// user, issues a real JWT, stores it in an httpOnly cookie and redirects the SPA to a
    /// clean URL (no fragment). The SPA then fetches the JWT via <c>GET /api/auth/session</c>.
    /// </summary>
    [HttpGet("github/callback")]
    [EnableRateLimiting(AuthRateLimitPolicies.GitHubOAuth)]
    public async Task<IActionResult> GitHubCallback(
        [FromQuery] string? code,
        [FromQuery] string? state,
        [FromServices] GitHubSignupTickets tickets,
        CancellationToken ct)
    {
        var frontendBase = FrontendBaseUrl();

        Response.Headers.CacheControl = "no-store";
        Response.Headers["Referrer-Policy"] = "no-referrer";

        if (string.IsNullOrWhiteSpace(code))
        {
            _logger.LogWarning("GitHub callback: missing code, redirecting to error.");
            return RedirectToFrontendError(frontendBase, "missing_code");
        }

        if (!ValidateState(state, out var mobileChallenge))
        {
            _logger.LogWarning("GitHub callback: state mismatch/absent, redirecting to error.");
            return RedirectToFrontendError(frontendBase, "state_mismatch");
        }

        try
        {
            var result = await _gitHubOAuthService.HandleCallbackAsync(code, ct);
            if (result.Signup is { } profile)
            {
                var signupCode = await tickets.IssueAsync(profile, mobileChallenge, ct);
                var (cookieName, options) = GitHubSignupCookie();
                Response.Cookies.Append(cookieName, signupCode, options);
                return Redirect(GitHubSignupPath);
            }

            return await FinishGitHubLoginAsync(result.Existing!, mobileChallenge, frontendBase, ct);
        }
        catch (Exception ex)
        {
            _logger.LogError(ex, "GitHub callback failed.");
            // ERROR_REDACTION: 2026-09-24 (ревью L12) — раньше в URL уходил ex.Message, а в нём бывает
            // сырой ответ GitHub. Подробности только в логе, клиенту — стабильный код.
            return RedirectToFrontendError(frontendBase, "github_auth_failed");
        }
    }

    [HttpGet("github/signup")]
    [EnableRateLimiting(AuthRateLimitPolicies.GitHubOAuth)]
    public async Task<IActionResult> GitHubSignup([FromServices] GitHubSignupTickets tickets, CancellationToken ct)
    {
        var form = await ReadGitHubSignupAsync(tickets, ct);
        return form is null
            ? GitHubSignupExpired()
            : GitHubSignupPage(form);
    }

    [HttpPost("github/signup")]
    [Consumes("application/x-www-form-urlencoded")]
    [EnableRateLimiting(AuthRateLimitPolicies.GitHubOAuth)]
    public async Task<IActionResult> ConfirmGitHubSignup(
        [FromServices] GitHubSignupTickets tickets,
        [FromForm] string? formId,
        [FromForm] bool acceptedPolicy,
        [FromForm] string? policyVersion,
        [FromForm] bool ageAttested,
        [FromForm] string? ageAttestationVersion,
        CancellationToken ct)
    {
        if (!IsSameOriginRequest())
            return MobileMessagePage(StatusCodes.Status403Forbidden, "Откройте форму регистрации ConexyAI заново.");

        var form = await ReadGitHubSignupAsync(tickets, ct);
        if (form is null || form.Id != formId)
            return GitHubSignupExpired();

        if (!acceptedPolicy || !ageAttested || policyVersion != LegalPolicy.CurrentVersion
            || ageAttestationVersion != RegistrationAge.CurrentVersion)
            return GitHubSignupPage(form, showError: true);

        if (!await tickets.TryConsumeAsync(form.Id, ct))
            return GitHubSignupExpired();

        var (cookieName, options) = GitHubSignupCookie();
        options.MaxAge = null;
        Response.Cookies.Delete(cookieName, options);

        try
        {
            var result = await _gitHubOAuthService.CompleteSignupAsync(form.Signup.Profile, ct);
            return await FinishGitHubLoginAsync(result, form.Signup.MobileChallenge, FrontendBaseUrl(), ct);
        }
        catch (AuthException ex) when (ex.Code == "github_signup_restart")
        {
            return GitHubSignupExpired();
        }
        catch (Exception ex)
        {
            _logger.LogError(ex, "GitHub signup failed.");
            return RedirectToFrontendError(FrontendBaseUrl(), "github_auth_failed");
        }
    }

    private async Task<IActionResult> FinishGitHubLoginAsync(
        GitHubOAuthResult user, string? mobileChallenge, string frontendBase, CancellationToken ct)
    {
        var token = _tokenService.CreateToken(user.UserId, user.IsAdmin, user.TokenVersion);
        SetAuthCookie(token);
        Response.Headers.CacheControl = "no-store";
        if (mobileChallenge is not null)
            return await MobileReturnAsync(token, mobileChallenge, user.UserId, ct);
        return Redirect($"{frontendBase}/");
    }

    private (string Name, CookieOptions Options) GitHubSignupCookie()
    {
        var (_, options) = GitHubStateCookie();
        options.MaxAge = GitHubSignupTickets.Lifetime;
        return (options.Secure ? GitHubSignupCookieName : LocalGitHubSignupCookieName, options);
    }

    private async Task<GitHubSignupForm?> ReadGitHubSignupAsync(GitHubSignupTickets tickets, CancellationToken ct)
    {
        var (name, _) = GitHubSignupCookie();
        return Request.Cookies[name] is { } code && IsValidCodeChallenge(code)
            ? await tickets.ReadAsync(code, ct)
            : null;
    }

    private bool UseEnglishSignup => Request.Headers.AcceptLanguage.ToString().StartsWith("en", StringComparison.OrdinalIgnoreCase);

    private ContentResult GitHubSignupExpired()
    {
        var en = UseEnglishSignup;
        return MobileHtml(StatusCodes.Status400BadRequest,
            $"""
            <p style="max-width:28rem;padding:0 24px;text-align:center">{(en
                ? "This registration attempt ended. Start again from ConexyAI."
                : "Попытка регистрации завершилась. Начните заново с сайта или из приложения ConexyAI.")}</p>
            <a href="/" style="color:#9aa4b2">ConexyAI</a>
            """, en ? "en" : "ru");
    }

    private ContentResult GitHubSignupPage(GitHubSignupForm form, bool showError = false)
    {
        var en = UseEnglishSignup;
        var username = System.Net.WebUtility.HtmlEncode(form.Signup.Profile.Username);
        Response.Headers["Referrer-Policy"] = "same-origin";
        return MobileHtml(showError ? StatusCodes.Status400BadRequest : StatusCodes.Status200OK,
            $$"""
            <main style="width:min(28rem, calc(100% - 48px));box-sizing:border-box;padding:24px;
                border:1px solid #2a2a2e;border-radius:20px;background:#151517">
              <h1 style="font-size:22px;margin:0 0 8px">{{(en ? "Create your ConexyAI account" : "Создать аккаунт ConexyAI")}}</h1>
              <p style="margin:0 0 20px;color:#aab1bf">GitHub: <b>{{username}}</b></p>
              <form method="post" action="{{GitHubSignupPath}}" style="display:grid;gap:14px">
                <input type="hidden" name="formId" value="{{form.Id}}">
                <input type="hidden" name="policyVersion" value="{{LegalPolicy.CurrentVersion}}">
                <input type="hidden" name="ageAttestationVersion" value="{{RegistrationAge.CurrentVersion}}">
                <label style="display:flex;align-items:flex-start;gap:8px">
                  <input style="margin-top:5px" type="checkbox" name="acceptedPolicy" value="true" required>
                  <span>{{(en ? "I agree to the" : "Я согласен с")}}
                    <a href="/#/privacy" target="_blank" rel="noopener noreferrer" style="color:#81d9d0">{{(en
                        ? "Personal Data Processing Policy"
                        : "Политикой обработки персональных данных")}}</a></span>
                </label>
                <label style="display:flex;align-items:flex-start;gap:8px">
                  <input style="margin-top:5px" type="checkbox" name="ageAttested" value="true" required>
                  <span>{{(en ? RegistrationAge.AttestationEn : RegistrationAge.AttestationRu)}}</span>
                </label>
                <a href="/#/registration-terms" target="_blank" rel="noopener noreferrer" style="color:#81d9d0">{{(en
                    ? "Registration terms"
                    : "Условия регистрации")}} · {{RegistrationAge.CurrentVersion}}</a>
                {{(showError ? (en
                    ? "<p role=\"alert\" style=\"margin:0;color:#ffaca7\">Review the documents and check both boxes to continue.</p>"
                    : "<p role=\"alert\" style=\"margin:0;color:#ffaca7\">Ознакомьтесь с документами и подтвердите оба пункта.</p>") : "")}}
                <button type="submit" style="border:0;border-radius:10px;padding:12px;background:#0e7490;
                    color:#fff;font:inherit;font-weight:600;cursor:pointer">{{(en ? "Create account" : "Создать аккаунт")}}</button>
                <a href="/" style="text-align:center;color:#aab1bf">{{(en ? "Cancel" : "Отмена")}}</a>
              </form>
            </main>
            """, en ? "en" : "ru");
    }

    // GITHUB_OAUTH: добавлено 2026-09-19
    /// <summary>
    /// Returns the JWT stored in the httpOnly <c>conexy_auth</c> cookie (set by the OAuth
    /// callback) after re-validating its signature and lifetime. The SPA calls this on mount
    /// and persists the token to localStorage for <c>Authorization: Bearer</c> + SignalR.
    /// Returns 401 when there is no (valid) session.
    /// </summary>
    [HttpGet("session")]
    public async Task<ActionResult<TokenResponse>> GetSession(CancellationToken ct)
    {
        var token = Request.Cookies[AuthCookieName];
        if (string.IsNullOrWhiteSpace(token))
        {
            return Unauthorized();
        }

        // TOKEN_REVOCATION: 2026-09-24 (ревью M19) — cookie-токен проходит ту же проверку, что и
        // Bearer: отозванный (logout на другом устройстве, разжалование) или токен удалённого
        // пользователя больше не выдаётся SPA.
        var validated = await ValidateCookieTokenAsync(token, ct);
        if (validated is null)
        {
            // Expired/invalid/revoked: drop the stale cookie so the client cleanly re-authenticates.
            DeleteAuthCookies();
            return Unauthorized();
        }

        return Ok(validated.Response);
    }

    // EMAIL_AUTH: изменено 2026-09-24 (EMAIL_VERIFICATION) — регистрация больше не выдаёт токен: она
    // запоминает выбранный пароль и отправляет на адрес 6-значный код, а аккаунт появляется только в
    // verify-email. Так неподтверждённых пользователей в базе не бывает вообще.
    /// <summary>
    /// Starts a sign-up: validates the address and password, mails a 6-digit code and returns the
    /// challenge. No JWT is issued here — the account does not exist yet.
    /// </summary>
    [HttpPost("register")]
    [EnableRateLimiting(AuthRateLimitPolicies.Register)]
    public async Task<IActionResult> Register([FromBody] EmailPasswordRequest request, CancellationToken ct)
    {
        // PRIVACY_POLICY: добавлено 2026-09-25 — согласие обязательно и проверяется здесь, а не только
        // галочкой в форме: клиентская блокировка обходится обычным POST на этот эндпоинт.
        if (!request.AcceptedPolicy)
        {
            return AuthError(new AuthException(
                "policy_not_accepted",
                "Для регистрации необходимо согласие с Политикой обработки персональных данных.",
                400));
        }

        if (request.AgeAttestationVersion != RegistrationAge.CurrentVersion)
        {
            return AuthError(new AuthException("age_attestation_update_required",
                "Обновите приложение или откройте актуальную форму регистрации на сайте ConexyAI, чтобы подтвердить возраст.", 400));
        }
        if (request.AgeAttested != true)
        {
            return AuthError(new AuthException("age_attestation_required",
                "Для регистрации подтвердите, что вам исполнилось 18 лет.", 400));
        }

        if (request.PolicyVersion != LegalPolicy.CurrentVersion)
        {
            return AuthError(new AuthException("policy_update_required",
                "Откройте актуальную форму регистрации, чтобы ознакомиться с новой версией Политики обработки персональных данных.", 400));
        }

        try
        {
            var challenge = await _emailVerification.StartRegistrationAsync(
                request.Email, request.Password, ClientIp(), request.AgeAttestationVersion, request.PolicyVersion, ct);

            return Ok(new
            {
                success = true,
                requireVerification = true,
                email = challenge.Email,
                resendCooldownSeconds = challenge.ResendCooldownSeconds,
            });
        }
        catch (AuthException ex)
        {
            return AuthError(ex);
        }
    }

    // EMAIL_VERIFICATION: добавлено 2026-09-24
    /// <summary>
    /// Confirms a sign-up with the 6-digit code. On success the account is created (already
    /// confirmed) and a full session is issued, so the client is logged in without a second step.
    /// </summary>
    [HttpPost("verify-email")]
    [EnableRateLimiting(AuthRateLimitPolicies.VerifyEmail)]
    public async Task<IActionResult> VerifyEmail([FromBody] EmailVerificationRequest request, CancellationToken ct)
    {
        try
        {
            var user = await _emailVerification.VerifyAsync(request.Email, request.Code, ct);
            _logger.LogInformation("Email verification: account confirmed (user {UserId}).", user.Id);
            return Ok(IssueSession(user));
        }
        catch (AuthException ex)
        {
            return AuthError(ex);
        }
    }

    // EMAIL_VERIFICATION: добавлено 2026-09-24
    /// <summary>Sends a fresh code for a pending sign-up, outside the 60-second cooldown.</summary>
    [HttpPost("resend-code")]
    [EnableRateLimiting(AuthRateLimitPolicies.ResendCode)]
    public async Task<IActionResult> ResendCode([FromBody] EmailOnlyRequest request, CancellationToken ct)
    {
        try
        {
            var challenge = await _emailVerification.ResendAsync(request.Email, ClientIp(), ct);
            return Ok(new { success = true, resendCooldownSeconds = challenge.ResendCooldownSeconds });
        }
        catch (AuthException ex)
        {
            return AuthError(ex);
        }
    }

    // PASSWORD_RESET: добавлено 2026-09-26
    /// <summary>
    /// Starts a password reset. The address must already have a password account; the mailed code then
    /// proves the requester owns it. No session is issued here — the password is chosen at
    /// <see cref="ResetPassword"/>, together with that code.
    /// </summary>
    [HttpPost("forgot-password")]
    [EnableRateLimiting(AuthRateLimitPolicies.ForgotPassword)]
    public async Task<IActionResult> ForgotPassword([FromBody] EmailOnlyRequest request, CancellationToken ct)
    {
        try
        {
            var challenge = await _emailVerification.StartPasswordResetAsync(request.Email, ClientIp(), ct);
            return Ok(new
            {
                success = true,
                email = challenge.Email,
                resendCooldownSeconds = challenge.ResendCooldownSeconds,
            });
        }
        catch (AuthException ex)
        {
            return AuthError(ex);
        }
    }

    // PASSWORD_RESET: добавлено 2026-09-26
    /// <summary>
    /// Confirms the reset code and applies the new password. The account's existing sessions are revoked
    /// in the process, and a fresh one is issued to the caller.
    /// </summary>
    [HttpPost("reset-password")]
    [EnableRateLimiting(AuthRateLimitPolicies.ResetPassword)]
    public async Task<IActionResult> ResetPassword([FromBody] PasswordResetRequest request, CancellationToken ct)
    {
        try
        {
            var user = await _emailVerification.ResetPasswordAsync(
                request.Email, request.Code, request.NewPassword, ct);
            _logger.LogInformation("Password reset: password changed, session issued (user {UserId}).", user.Id);
            return Ok(IssueSession(user));
        }
        catch (AuthException ex)
        {
            return AuthError(ex);
        }
    }

    // CHANGE_PASSWORD: добавлено 2026-11-21 — смена пароля авторизованным пользователем (в отличие от
    // reset-password по коду из письма, здесь подтверждением служит текущий пароль). Как и сброс, смена
    // отзывает все старые сессии (BumpTokenVersion) и выдаёт новую текущему устройству.
    [HttpPost("change-password")]
    [Authorize]
    [EnableRateLimiting(AuthRateLimitPolicies.ResetPassword)]
    public async Task<IActionResult> ChangePassword([FromBody] ChangePasswordRequest request, CancellationToken ct)
    {
        if (!User.TryGetUserId(out var userId))
            return Unauthorized();

        if (string.IsNullOrWhiteSpace(request.CurrentPassword) || string.IsNullOrWhiteSpace(request.NewPassword))
            return BadRequest(new { code = "invalid_password", message = "Введите текущий и новый пароль." });

        var user = await _userRepository.GetByIdAsync(userId, ct);
        if (user?.PasswordHash is not { Length: > 0 })
            return BadRequest(new { code = "no_password", message = "У этого аккаунта нет пароля: вход выполнен через GitHub." });

        if (!BCrypt.Net.BCrypt.Verify(request.CurrentPassword, user.PasswordHash))
            return BadRequest(new { code = "invalid_current_password", message = "Текущий пароль неверен." });

        if (string.Equals(request.CurrentPassword, request.NewPassword, StringComparison.Ordinal))
            return BadRequest(new { code = "same_password", message = "Новый пароль совпадает с текущим." });

        try
        {
            EmailAuthService.ValidatePassword(request.NewPassword);
        }
        catch (AuthException ex)
        {
            return BadRequest(new { code = ex.Code, message = ex.Message });
        }

        user.PasswordHash = BCrypt.Net.BCrypt.HashPassword(request.NewPassword);
        await _userRepository.UpdateAsync(user, ct);
        // TOKEN_REVOCATION: все ранее выданные токены становятся недействительными — остальные
        // устройства разлогиниваются, текущее получает новую сессию ниже.
        await _userRepository.BumpTokenVersionAsync(user.Id, ct);
        var fresh = await _userRepository.GetByIdAsync(user.Id, ct) ?? user;
        _logger.LogInformation("Account: password changed by the user (user {UserId}).", userId);
        return Ok(IssueSession(fresh));
    }

    // EMAIL_AUTH: добавлено 2026-09-19
    /// <summary>Logs in with an email/password account.</summary>
    [HttpPost("login")]
    [EnableRateLimiting(AuthRateLimitPolicies.Login)]
    public async Task<IActionResult> Login([FromBody] EmailPasswordRequest request, CancellationToken ct)
    {
        try
        {
            var user = await _emailAuthService.LoginAsync(request.Email, request.Password, ct);
            return Ok(IssueSession(user));
        }
        catch (AuthException ex)
        {
            return AuthError(ex);
        }
    }

    // EMAIL_AUTH: добавлено 2026-09-19
    /// <summary>
    /// Logs out: revokes every JWT of the user (all devices) and clears the session cookie.
    /// </summary>
    /// <remarks>
    /// TOKEN_REVOCATION: добавлено 2026-09-24 (ревью M19, H10) — раньше logout только стирал cookie,
    /// а сам 30-дневный JWT (localStorage, SignalR) продолжал работать. Теперь версия токенов
    /// пользователя увеличивается, и все выданные ранее токены отклоняются — на ВСЕХ устройствах
    /// (отдельных сессий у нас нет; это осознанная цена). Пользователь определяется по валидному
    /// Bearer-токену или по cookie; уже отозванный токен ничего не меняет (нельзя «разлогинивать»
    /// жертву утёкшим старым токеном).
    /// </remarks>
    [HttpPost("logout")]
    public async Task<IActionResult> Logout(CancellationToken ct)
    {
        Guid? userId = null;
        if (User.Identity?.IsAuthenticated == true && User.TryGetUserId(out var bearerUserId))
        {
            // The bearer already passed OnTokenValidated (signature + revocation check).
            userId = bearerUserId;
        }
        else
        {
            if (!IsSameOriginRequest())
                return StatusCode(StatusCodes.Status403Forbidden);
            if (Request.Cookies[AuthCookieName] is { Length: > 0 } cookieToken
                && await ValidateCookieTokenAsync(cookieToken, ct) is { } validated
                && validated.Principal.TryGetUserId(out var cookieUserId))
            {
                userId = cookieUserId;
            }
        }

        if (userId is { } id)
        {
            await _userRepository.BumpTokenVersionAsync(id, ct);
            _logger.LogInformation("Auth: user {UserId} logged out; all their tokens are revoked.", id);
        }

        DeleteAuthCookies();
        return Ok(new { success = true });
    }

    // EMAIL_AUTH: добавлено 2026-09-19
    /// <summary>Returns the authenticated user's profile for the account widget.</summary>
    [HttpGet("me")]
    [Authorize]
    public async Task<ActionResult<UserProfileDto>> GetMe(CancellationToken ct)
    {
        if (!User.TryGetUserId(out var userId))
            return Unauthorized();

        var user = await _userRepository.GetByIdAsync(userId, ct);
        if (user is null)
            return Unauthorized();

        var displayName = user.GitHubUsername ?? user.Email ?? "Пользователь";
        return Ok(new UserProfileDto(
            user.Email ?? string.Empty,
            displayName,
            // TIER_DISPLAY: тариф с учётом срока — истёкшая подписка показывается как Free.
            SubscriptionService.EffectiveTier(user, DateTime.UtcNow).ToString(),
            // ADMIN_PANEL: добавлено 2026-09-19 — use the same claim the backend's admin checks use.
            // TOKEN_REVOCATION 2026-09-24: этот claim уже подменён значением из БД (OnTokenValidated).
            User.IsAdmin()));
    }

    // EMAIL_AUTH: добавлено 2026-09-19
    private TokenResponse IssueSession(User user)
    {
        var token = _tokenService.CreateToken(user);
        SetAuthCookie(token);
        return token;
    }

    // LOGIN_LOCKOUT: добавлено 2026-09-24 (ревью M20) — ошибки формы остаются { code, message };
    // блокировка отвечает 429 в том же формате, что и rate limiter: { error: "TOO_MANY_ATTEMPTS",
    // retryAfterSeconds, code, message } + заголовок Retry-After.
    private IActionResult AuthError(AuthException ex)
    {
        if (ex.StatusCode == StatusCodes.Status429TooManyRequests)
        {
            var retryAfter = ex.RetryAfterSeconds ?? 60;
            Response.Headers.RetryAfter = retryAfter.ToString(System.Globalization.CultureInfo.InvariantCulture);
            return StatusCode(ex.StatusCode, AuthSecurityExtensions.TooManyAttemptsBody(retryAfter, ex.Message));
        }

        // EMAIL_VERIFICATION: retryAfterSeconds (the resend cooldown) and attemptsLeft (the remaining
        // guesses for a code) travel with the error so the form can show both without guessing.
        return StatusCode(ex.StatusCode, new
        {
            code = ex.Code,
            message = ex.Message,
            retryAfterSeconds = ex.RetryAfterSeconds,
            attemptsLeft = ex.AttemptsLeft,
        });
    }

    /// <summary>
    /// The caller's address, for the per-IP resend cooldown. Forwarded headers are already applied by
    /// the pipeline, so this is the real client address rather than the proxy's.
    /// </summary>
    private string? ClientIp() => HttpContext.Connection.RemoteIpAddress?.ToString();

    // TOKEN_REVOCATION: добавлено 2026-09-24 — подпись/срок + отзыв (tv, существование пользователя).
    private async Task<ValidatedToken?> ValidateCookieTokenAsync(string token, CancellationToken ct)
    {
        var validated = _tokenService.ValidateToken(token);
        if (validated is null)
            return null;

        var check = await _revocation.CheckAsync(validated.Principal, ct);
        return check.IsValid ? validated : null;
    }

    private void SetAuthCookie(TokenResponse token)
    {
        // EMAIL_AUTH: добавлено 2026-09-19 — Expires is set explicitly so the browser treats
        // the cookie as persistent (not a session cookie). It lives exactly as long as the JWT
        // (see JwtOptions.AccessTokenLifetimeMinutes — 90 days by default), enabling "remember me"
        // across browser restarts.
        // SESSION_LIFETIME: добавлено 2026-09-26 — если сайт открыт по http, а не по https, браузер
        // выбрасывает эту Secure-cookie, и тогда сессия не переживёт даже перезагрузки страницы;
        // клиент вытягивает это своим токеном, но причину стоит искать здесь.
        // SEC_COOKIE_PREFIX: __Host- требует Secure + Path=/ + без Domain. Secure ставим всегда, не
        // глядя на Request.IsHttps: за nginx схема запроса к бэкенду — http. Chrome/Firefox
        // принимают Secure-cookie и на http://localhost, так что локальная разработка не ломается.
        Response.Cookies.Append(AuthCookieName, token.Token, AuthCookieOptions(token.ExpiresAtUtc));
        Response.Cookies.Delete(LegacyAuthCookieName);
    }

    private static CookieOptions AuthCookieOptions(DateTime? expires) => new()
    {
        HttpOnly = true,
        Secure = true,
        Path = "/",
        SameSite = SameSiteMode.Lax,
        IsEssential = true,
        Expires = expires
    };

    private void DeleteAuthCookies()
    {
        // Удаление __Host- cookie браузер примет только с теми же Secure и Path=/.
        Response.Cookies.Delete(AuthCookieName, AuthCookieOptions(null));
        Response.Cookies.Delete(LegacyAuthCookieName);
        if (Request.Cookies.ContainsKey(DomainSsoCookieName))
            Response.Cookies.Delete(DomainSsoCookieName, AuthCookieOptions(null));
    }

    private static string GenerateState()
    {
        return Convert.ToBase64String(RandomNumberGenerator.GetBytes(32))
            .TrimEnd('=')
            .Replace('+', '-')
            .Replace('/', '_');
    }

    private bool ValidateState(string? state, out string? challenge)
    {
        challenge = null;
        var (name, options) = GitHubStateCookie();
        if (!IsValidCodeChallenge(state)
            || Request.Cookies[name] is not { Length: > 0 } value)
            return false;

        var parts = value.Split('.', 2);
        if (!string.Equals(parts[0], state, StringComparison.Ordinal)
            || (parts.Length == 2 && !IsValidCodeChallenge(parts[1])))
            return false;

        // Only a matching callback can consume the browser state.
        options.MaxAge = null;
        Response.Cookies.Delete(name, options);
        challenge = parts.Length == 2 ? parts[1] : null;
        return true;
    }

    private string FrontendBaseUrl()
    {
        // The SPA and the API are same-origin in production, so the frontend origin equals
        // the callback URL's origin.
        var callback = new Uri(_gitHubOAuthOptions.CallbackUrl);
        return callback.GetLeftPart(UriPartial.Authority);
    }

    /// <summary>Creates a one-time code and returns a tiny page that sends the app its deep link.</summary>
    /// <remarks>
    /// MOBILE_RETURN: именно страница, а не 302 на custom scheme — браузеры по-разному относятся
    /// к редиректу на незнакомую схему без жеста пользователя. Здесь есть и автоматический переход,
    /// и кнопка, если автопереход заблокирован.
    /// </remarks>
    private async Task<IActionResult> MobileReturnAsync(
        TokenResponse token, string codeChallenge, Guid userId, CancellationToken ct)
    {
        // SEC_MOBILE_PKCE: 128 бит из CSPRNG; код связан с challenge приложения. HANDOFF_PERSIST:
        // лежит в БД, поэтому обмен переживает рестарт и работает на любой реплике API.
        var code = await _handoffCodes.IssueMobileAsync(userId, token, codeChallenge, ct);

        var link = $"{MobileRedirectUri}?code={Uri.EscapeDataString(code)}";
        Response.Headers.CacheControl = "no-store";
        return Content(
            "<!DOCTYPE html><html lang=\"ru\"><head><meta charset=\"utf-8\">" +
            "<meta name=\"viewport\" content=\"width=device-width,initial-scale=1\">" +
            "<title>ConexyAI</title></head>" +
            "<body style=\"margin:0;height:100vh;display:flex;flex-direction:column;gap:16px;align-items:center;" +
            "justify-content:center;background:#0a0a0a;color:#f2f4f8;font:16px/1.5 -apple-system,Segoe UI,Roboto,sans-serif\">" +
            "<p style=\"margin:0\">Возвращаемся в приложение…</p>" +
            $"<a style=\"color:#4fd1bd\" href=\"{link}\">Открыть ConexyAI</a>" +
            $"<script>window.location.replace({System.Text.Json.JsonSerializer.Serialize(link)});</script>" +
            "</body></html>",
            "text/html; charset=utf-8");
    }

    private RedirectResult RedirectToFrontendError(string frontendBase, string message)
    {
        return Redirect($"{frontendBase}/?auth=error&message={Uri.EscapeDataString(message)}");
    }
}

// MOBILE_HANDOFF: тело запроса приложения — одноразовый код из deep link.
// SEC_MOBILE_PKCE: + code_verifier, из которого был посчитан code_challenge.
public record MobileHandoffRequest(string? Code, string? CodeVerifier = null);
