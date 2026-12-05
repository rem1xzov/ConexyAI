using System.Reflection;
using System.Runtime.CompilerServices;
using System.Security.Claims;
using System.Security.Cryptography;
using ConexyAI.Configuration;
using ConexyAI.Contract;
using ConexyAI.Controller;
using ConexyAI.DbContext;
using ConexyAI.Entity;
using ConexyAI.Extensions;
using ConexyAI.Repository;
using ConexyAI.Service;
using ConexyAI.Service.Auth;
using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Mvc;
using Microsoft.AspNetCore.RateLimiting;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Options;

// VISUAL_DESKTOP: проверяется то, на чём держится безопасность входа в окно визуального десктопа:
// код выпускается только по валидному JWT вызывающего клиента, обменивается без PKCE, живёт две
// минуты и сжигается при первом использовании, а мобильный handoff при этом по-прежнему требует
// PKCE-verifier. Контроллер собран поверх реального handoff-хранилища на InMemory-базе, поэтому
// проверяется и сам контроллер, и выдача/обмен кода.
internal static class DesktopHandoffTests
{
    [ModuleInitializer]
    internal static void Register()
    {
        TestRegistry.Add(
            "visual desktop: handoff is minted for the signed-in user and exchanged once without PKCE",
            DesktopFlowAsync);
        TestRegistry.Add(
            "visual desktop: mobile handoff still requires the PKCE verifier",
            MobilePkceStillRequiredAsync);
        // DESKTOP_HANDOFF_SCOPE: ключ десктопа не должен превращаться в полную сессию сайта.
        TestRegistry.Add(
            "visual desktop: a device-scoped caller gets only a device-scoped window session",
            DeviceScopedHandoffAsync);
    }

    private static void Assert(bool condition, string message) => TestRegistry.Assert(condition, message);

    private static async Task DesktopFlowAsync()
    {
        // Контракт эндпоинта: POST /api/auth/desktop-handoff, только по JWT, лимит — как у обмена
        // десктопного ключа.
        var method = typeof(AuthController).GetMethod(nameof(AuthController.DesktopHandoff))!;
        Assert(method.GetCustomAttribute<AuthorizeAttribute>() is not null, "the desktop handoff requires a JWT");
        Assert(method.GetCustomAttribute<HttpPostAttribute>()?.Template == "desktop-handoff",
            "the route is POST desktop-handoff");
        Assert(method.GetCustomAttribute<EnableRateLimitingAttribute>()?.PolicyName == AuthRateLimitPolicies.DeviceToken,
            "it is rate-limited by the device-token policy");

        await using var store = new HandoffTestStore();
        var userId = Guid.NewGuid();
        var user = new User { Id = userId, Email = "desktop@example.com" };
        var issued = new TokenResponse("desktop-jwt", DateTime.UtcNow.AddHours(1), 60);
        var users = new FakeUserRepository(user);
        var controller = Controller(new FakeTokenService(issued), users, userId, store.Service);

        var minted = await controller.DesktopHandoff(CancellationToken.None);
        var code = ReadString(minted, "code");
        Assert(minted is OkObjectResult, "an authenticated caller gets a code");
        Assert(code is { Length: 32 } && code.All(c => c is >= '0' and <= '9' or >= 'a' and <= 'f'),
            $"the code is 16 random bytes as lower-case hex, got '{code}'");
        Assert(controller.Response.Headers.CacheControl.ToString() == "no-store",
            "the code response must not be cached");
        Assert(users.LastRequestedId == userId, "the user comes from the JWT, not from the request body");

        // VISUAL_DESKTOP: Challenge пустой, поэтому обмен идёт без code_verifier.
        var exchanged = await controller.ExchangeHandoff(new MobileHandoffRequest(code, null), CancellationToken.None);
        Assert(exchanged is OkObjectResult { Value: TokenResponse token } && token == issued,
            "the desktop code is exchanged for the same JWT the client already has");
        var replay = await controller.ExchangeHandoff(new MobileHandoffRequest(code, null), CancellationToken.None);
        Assert(replay is BadRequestObjectResult && ErrorCode(replay) == "code_expired",
            "the desktop code burns on first use");

        // Мусорный verifier десктопному коду не мешает: PKCE к нему не применяется (осознанно).
        var second = await controller.DesktopHandoff(CancellationToken.None);
        Assert(await controller.ExchangeHandoff(
                new MobileHandoffRequest(ReadString(second, "code"), new string('x', 43)), CancellationToken.None)
            is OkObjectResult,
            "a desktop code does not need (or check) a PKCE verifier");

        var anonymous = Controller(new FakeTokenService(issued), users, null, store.Service);
        Assert(await anonymous.DesktopHandoff(CancellationToken.None) is UnauthorizedResult,
            "a token without a user id is refused");

        var ghost = Controller(new FakeTokenService(issued), new FakeUserRepository(null), Guid.NewGuid(), store.Service);
        Assert(await ghost.DesktopHandoff(CancellationToken.None) is UnauthorizedResult,
            "a token whose user no longer exists is refused");
    }

    private static async Task MobilePkceStillRequiredAsync()
    {
        await using var store = new HandoffTestStore();
        var userId = Guid.NewGuid();
        var issued = new TokenResponse("mobile-jwt", DateTime.UtcNow.AddHours(1), 60);
        var controller = Controller(
            new FakeTokenService(issued), new FakeUserRepository(new User { Id = userId }), userId, store.Service);

        // Настоящий мобильный код всегда записывается с S256-challenge (MobileReturn проверяет его до
        // записи), поэтому здесь воспроизводим ровно такую выдачу.
        var verifier = new string('v', 43);
        var challenge = Base64Url(SHA256.HashData(System.Text.Encoding.ASCII.GetBytes(verifier)));
        Assert(AuthController.IsValidCodeChallenge(challenge), "the test challenge has the shape the app sends");

        var withoutVerifier = await store.Service.IssueMobileAsync(userId, issued, challenge);
        var rejected = await controller.ExchangeHandoff(new MobileHandoffRequest(withoutVerifier, null), CancellationToken.None);
        Assert(rejected is BadRequestObjectResult, "a mobile code without the verifier is refused");
        Assert(ErrorCode(rejected) == "invalid_code_verifier", "the error stays invalid_code_verifier");
        var burnt = await controller.ExchangeHandoff(new MobileHandoffRequest(withoutVerifier, verifier), CancellationToken.None);
        Assert(burnt is BadRequestObjectResult && ErrorCode(burnt) == "code_expired",
            "the code was burned by the failed attempt, not left for a retry");

        var good = await store.Service.IssueMobileAsync(userId, issued, challenge);
        var accepted = await controller.ExchangeHandoff(new MobileHandoffRequest(good, verifier), CancellationToken.None);
        Assert(accepted is OkObjectResult { Value: TokenResponse response } && response == issued,
            "the right verifier still exchanges the mobile code");
        Assert(await controller.ExchangeHandoff(new MobileHandoffRequest(good, verifier), CancellationToken.None)
               is BadRequestObjectResult,
            "the mobile code is still one-time");
    }

    // DESKTOP_HANDOFF_SCOPE: device-токен (`src=device`, выпущен обменом ключа) не должен выходить за
    // границу device-scope: код окна обменивается только на device-токен, привязанный к тому же ключу.
    // Иначе утёкший ключ десктопа один раз менялся на полную сессию пользователя (настройки, MCP, админка).
    private static async Task DeviceScopedHandoffAsync()
    {
        await using var store = new HandoffTestStore();
        var userId = Guid.NewGuid();
        var deviceKeyId = Guid.NewGuid();
        var user = new User { Id = userId, Email = "device@example.com" };
        var full = new TokenResponse("full-jwt", DateTime.UtcNow.AddHours(1), 60);
        var device = new TokenResponse("device-jwt", DateTime.UtcNow.AddHours(1), 60);
        var tokens = new FakeTokenService(full, device);

        var controller = Controller(tokens, new FakeUserRepository(user), userId, store.Service, new[]
        {
            new Claim(ITokenService.DeviceSourceClaim, ITokenService.DeviceSourceValue),
            new Claim(ITokenService.DeviceKeyIdClaim, deviceKeyId.ToString()),
        });

        var minted = await controller.DesktopHandoff(CancellationToken.None);
        var code = ReadString(minted, "code");
        Assert(minted is OkObjectResult && code is { Length: 32 }, "a device session still gets a handoff code");

        var exchanged = await controller.ExchangeHandoff(new MobileHandoffRequest(code, null), CancellationToken.None);
        Assert(exchanged is OkObjectResult { Value: TokenResponse token } && token == device,
            "the window session must stay device-scoped, not become a full user session");
        Assert(tokens.LastDeviceKeyId == deviceKeyId,
            "the handoff token is bound to the same device key, so revoking the key also kills it");

        // Device-токен без привязки к ключу (выпущен до релиза) не должен открывать даже окно:
        // конвейер аутентификации такие токены отклоняет, но контроллер тоже обязан отказать.
        var legacy = Controller(tokens, new FakeUserRepository(user), userId, store.Service, new[]
        {
            new Claim(ITokenService.DeviceSourceClaim, ITokenService.DeviceSourceValue),
        });
        var refused = await legacy.DesktopHandoff(CancellationToken.None);
        Assert(refused is ObjectResult { StatusCode: StatusCodes.Status403Forbidden }
               && ErrorCode(refused) == "DEVICE_SCOPE_FORBIDDEN",
            "a device token without a key binding is refused instead of escalating");
    }

    private static AuthController Controller(
        ITokenService tokens,
        IUserRepository users,
        Guid? userId,
        IHandoffCodeService handoffs,
        IEnumerable<Claim>? extraClaims = null)
    {
        var http = new DefaultHttpContext();
        if (userId is { } id)
        {
            var claims = new List<Claim> { new(ClaimTypes.NameIdentifier, id.ToString()) };
            if (extraClaims is not null)
                claims.AddRange(extraClaims);
            http.User = new ClaimsPrincipal(new ClaimsIdentity(claims, "test"));
        }

        // Неиспользуемые в этих тестах зависимости контроллера не нужны: методы handoff их не трогают.
        return new AuthController(
            tokens,
            null!,
            null!,
            Options.Create(new GitHubOAuthOptions()),
            users,
            NullLogger<AuthController>.Instance,
            null!,
            null!,
            null!,
            handoffs)
        {
            ControllerContext = new ControllerContext { HttpContext = http },
        };
    }

    private static string? ReadString(object? result, string property) =>
        result is ObjectResult { Value: { } value }
            ? value.GetType().GetProperty(property)?.GetValue(value) as string
            : null;

    private static string? ErrorCode(object? result) => ReadString(result, "error");

    private static string Base64Url(byte[] bytes) =>
        Convert.ToBase64String(bytes).TrimEnd('=').Replace('+', '-').Replace('/', '_');

    /// <summary>
    /// HANDOFF_PERSIST: тот же реальный путь, что в Program.cs, но на InMemory-базе: репозиторий с
    /// атомарным consume и сервис с шифрованием payload. Тест живёт с одним контекстом, поэтому
    /// выдача и обмен видят одну и ту же БД.
    /// </summary>
    private sealed class HandoffTestStore : IAsyncDisposable
    {
        public HandoffTestStore()
        {
            var options = new DbContextOptionsBuilder<DbConexy>()
                .UseTestDatabase("handoff_" + Guid.NewGuid().ToString("N"))
                .Options;
            Context = new DbConexy(options);
            Service = new HandoffCodeService(
                new HandoffCodeRepository(Context),
                new TestSecretProtector(),
                TimeProvider.System,
                NullLogger<HandoffCodeService>.Instance);
        }

        public DbConexy Context { get; }

        public IHandoffCodeService Service { get; }

        public ValueTask DisposeAsync() => Context.DisposeAsync();
    }

    private sealed class TestSecretProtector : ISecretProtector
    {
        private const string Prefix = "enc:";

        public string? Protect(string? plaintext) =>
            plaintext is null ? null : Prefix + Convert.ToBase64String(System.Text.Encoding.UTF8.GetBytes(plaintext));

        public string? Unprotect(string? ciphertext)
        {
            if (ciphertext is null || ciphertext.Length <= Prefix.Length
                || !ciphertext.StartsWith(Prefix, StringComparison.Ordinal))
                return null;

            try
            {
                return System.Text.Encoding.UTF8.GetString(Convert.FromBase64String(ciphertext[Prefix.Length..]));
            }
            catch (FormatException)
            {
                return null;
            }
        }
    }

    private sealed class FakeTokenService(TokenResponse token, TokenResponse? deviceToken = null) : ITokenService
    {
        public Guid? LastDeviceKeyId { get; private set; }

        public TokenResponse CreateToken(Guid userId, bool isAdmin, int tokenVersion) => token;

        public TokenResponse CreateToken(User user) => token;

        public TokenResponse CreateDeviceToken(User user, Guid deviceKeyId)
        {
            LastDeviceKeyId = deviceKeyId;
            return deviceToken ?? token;
        }

        public TokenResponse CreateHubToken(User user, Guid? deviceKeyId = null) => deviceToken ?? token;

        public ValidatedToken? ValidateToken(string token) => null;
    }

    private sealed class FakeUserRepository(User? user) : IUserRepository
    {
        public Guid? LastRequestedId { get; private set; }

        public Task<User?> GetByIdAsync(Guid id, CancellationToken ct = default)
        {
            LastRequestedId = id;
            return Task.FromResult(user?.Id == id ? user : null);
        }

        public Task<User?> GetByGitHubIdAsync(string gitHubId, CancellationToken ct = default) =>
            throw new NotSupportedException();

        public Task<User?> GetByEmailAsync(string email, CancellationToken ct = default) =>
            throw new NotSupportedException();

        public Task AddAsync(User user, CancellationToken ct = default) => throw new NotSupportedException();

        public Task UpdateAsync(User user, CancellationToken ct = default) => throw new NotSupportedException();

        public Task<(IReadOnlyList<User> Items, int TotalCount)> GetUsersPaginatedAsync(
            int page, int pageSize, CancellationToken ct = default) => throw new NotSupportedException();

        public Task DeleteAsync(Guid id, CancellationToken ct = default) => throw new NotSupportedException();

        public Task EnsureExistsAsync(Guid userId, CancellationToken ct = default) => throw new NotSupportedException();

        public Task<UserAuthState?> GetAuthStateAsync(Guid userId, CancellationToken ct = default) =>
            throw new NotSupportedException();

        public Task<bool> BumpTokenVersionAsync(Guid userId, CancellationToken ct = default) =>
            throw new NotSupportedException();

        public Task<IReadOnlyList<Guid>> GetAdminUserIdsAsync(CancellationToken ct = default) =>
            throw new NotSupportedException();
    }
}
