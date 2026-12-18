using System.Globalization;
using System.Runtime.CompilerServices;
using System.Security.Claims;
using System.Security.Cryptography;
using System.Text;
using ConexyAI.Configuration;
using ConexyAI.Contract;
using ConexyAI.Controller;
using ConexyAI.DbContext;
using ConexyAI.Entity;
using ConexyAI.Repository;
using ConexyAI.Service;
using ConexyAI.Service.Auth;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Mvc;
using Microsoft.AspNetCore.WebUtilities;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Storage;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Options;
using Npgsql;

// HANDOFF_PERSIST: проверяется durable-хранилище одноразовых кодов передачи сессии. Главное, что
// должно держаться (и чего не было у статических словарей): код переживает «рестарт» (новый контекст
// над той же БД), две одновременных попытки обмена дают ровно одного победителя, код одноразовый,
// просроченный не принимается, сырой код и JWT не лежат в БД открытым текстом, а мобильный payload
// возвращается байт-в-байт тем же TokenResponse.
internal static class HandoffCodeStoreTests
{
    [ModuleInitializer]
    internal static void Register()
    {
        TestRegistry.Add("handoff store: issued once, hashed/encrypted at rest, round-trips and burns once", MobileRoundTripAsync);
        TestRegistry.Add("handoff store: unknown, expired and wrong-kind codes are refused", WrongExpiredKindAsync);
        TestRegistry.Add("handoff store: two parallel consumes yield exactly one winner", ParallelConsumeAsync);
        // The in-memory lock only proves the store's contract; this runs the real conditional UPDATE
        // on PostgreSQL when the docker-compose database is up (skipped otherwise, like other pg tests).
        TestRegistry.Add(
            "handoff store: two parallel consumes on PostgreSQL yield exactly one winner",
            PostgresConsumeRaceAsync,
            PostgresSkipReason);
        TestRegistry.Add("handoff store: a code survives a service restart / second replica", RestartPersistenceAsync);
        TestRegistry.Add("handoff store: expired rows are cleaned up in bounded batches", CleanupAsync);
        TestRegistry.Add("handoff store: domain SSO prepares a host-only browser-bound one-time transfer", DomainFlowAsync);
        TestRegistry.Add("handoff store: domain SSO retains source session version across global revocation", DomainRevokedAsync);
    }

    private const string AuthCookieName = "__Host-conexy_auth";

    private static void Assert(bool condition, string message) => TestRegistry.Assert(condition, message);

    // ---------------------------------------------------------------- mobile round-trip

    private static async Task MobileRoundTripAsync()
    {
        var root = new InMemoryDatabaseRoot();
        var dbName = NewDbName();
        var time = new ManualTime(new DateTimeOffset(2026, 11, 29, 12, 0, 0, TimeSpan.Zero));
        var userId = Guid.NewGuid();
        var issued = new TokenResponse("jwt-for-the-app-" + Guid.NewGuid().ToString("N"), DateTime.UtcNow.AddDays(90), 60);
        var challenge = Base64Url(SHA256.HashData(Encoding.ASCII.GetBytes("verifier-" + Guid.NewGuid().ToString("N"))));

        await using var context = CreateContext(dbName, root);
        var service = CreateService(context, time);

        var code = await service.IssueMobileAsync(userId, issued, challenge);
        Assert(code is { Length: 32 } && IsLowerHex(code), $"the code is 16 random bytes as lower-case hex, got '{code}'");

        var stored = await context.HandoffCodes.AsNoTracking().SingleAsync();
        Assert(stored.Kind == HandoffCodeKind.Mobile, "the row is a mobile handoff");
        Assert(stored.UserId == userId, "the row belongs to the session owner");
        Assert(stored.Challenge == challenge, "the PKCE challenge is stored with the code");
        Assert(stored.ConsumedAt is null, "a fresh code is not consumed");
        Assert(stored.CreatedAt == time.GetUtcNow().UtcDateTime, "creation time is the test clock");
        Assert(stored.ExpiresAt - stored.CreatedAt == HandoffCodeService.Ttl, "the TTL stayed at two minutes");
        Assert(stored.CodeHash.Length == 64 && stored.CodeHash != code && IsLowerHex(stored.CodeHash),
            "the database keeps only the SHA-256 hash, never the raw code");
        Assert(Sha256Hex(code) == stored.CodeHash, "the hash is SHA-256 of the raw code");
        Assert(stored.TokenPayload is { Length: > 0 } payload && !payload.Contains(issued.Token, StringComparison.Ordinal),
            "the issued JWT is not stored in clear text");

        var consumed = await service.ConsumeAsync(code, HandoffCodeKind.Mobile);
        Assert(consumed is not null, "the live code is consumed");
        Assert(consumed!.UserId == userId && consumed.PkceChallenge == challenge, "the owner and challenge round-trip");
        Assert(consumed.Token == issued, "the mobile TokenResponse round-trips exactly (token, expiry, lifetime)");

        var replay = await service.ConsumeAsync(code, HandoffCodeKind.Mobile);
        Assert(replay is null, "a second consume of the same code is refused");

        // Issuing again yields a different code that is itself redeemable exactly once.
        var second = await service.IssueMobileAsync(userId, issued, challenge);
        Assert(second != code, "every issue mints a fresh code");
        Assert(await service.ConsumeAsync(second, HandoffCodeKind.Mobile) is { } again && again.Token == issued,
            "the freshly issued code is redeemable");
        Assert(await service.ConsumeAsync(second, HandoffCodeKind.Mobile) is null, "and it burns on first use too");
    }

    // ---------------------------------------------------------------- refusals

    private static async Task WrongExpiredKindAsync()
    {
        var root = new InMemoryDatabaseRoot();
        var dbName = NewDbName();
        var time = new ManualTime(new DateTimeOffset(2026, 11, 29, 12, 0, 0, TimeSpan.Zero));
        var userId = Guid.NewGuid();
        var issued = new TokenResponse("jwt", DateTime.UtcNow.AddHours(1), 60);

        await using var context = CreateContext(dbName, root);
        var service = CreateService(context, time);

        Assert(await service.ConsumeAsync("deadbeefdeadbeefdeadbeefdeadbeef", HandoffCodeKind.Mobile) is null,
            "an unknown code is refused");
        Assert(await service.ConsumeAsync(string.Empty, HandoffCodeKind.Mobile) is null,
            "an empty code is refused");

        // A kind mismatch must not burn the other flow's code: a domain code is not a mobile code.
        var browser = Base64Url(RandomNumberGenerator.GetBytes(32));
        var differentBrowser = Base64Url(RandomNumberGenerator.GetBytes(32));
        var domainCode = await service.IssueDomainAsync(userId, "conexy.ru", 4, browser);
        Assert(await service.ConsumeAsync(domainCode, HandoffCodeKind.Mobile) is null,
            "a domain code cannot be exchanged through the mobile handoff");
        Assert(await service.ConsumeAsync(domainCode, HandoffCodeKind.Domain) is null,
            "a domain code cannot be exchanged without its destination binding");
        Assert(await service.ConsumeDomainAsync(domainCode, "www.conexy.ru", browser) is null
            && await service.ConsumeDomainAsync(domainCode, "conexy.ru", differentBrowser) is null,
            "another alias or another browser cannot consume the transfer");
        var domain = await service.ConsumeDomainAsync(domainCode, "conexy.ru", browser);
        Assert(domain == new DomainHandoffResult(userId, 4), "the domain code carries the user id and the source version");
        Assert(await service.ConsumeDomainAsync(domainCode, "conexy.ru", browser) is null, "domain transfers are single-use");

        var expiredDomain = await service.IssueDomainAsync(userId, "conexy.ru", 4, browser);

        // Expired mobile code: refused and (once the next code is issued) cleaned up.
        var expiredCode = await service.IssueMobileAsync(userId, issued, string.Empty);
        time.Advance(HandoffCodeService.Ttl + TimeSpan.FromSeconds(1));
        Assert(await service.ConsumeAsync(expiredCode, HandoffCodeKind.Mobile) is null, "an expired code is refused");
        Assert(await service.ConsumeDomainAsync(expiredDomain, "conexy.ru", browser) is null,
            "an expired domain code is refused even when the browser matches");

        _ = await service.IssueMobileAsync(userId, issued, string.Empty);
        Assert(await context.HandoffCodes.CountAsync(c => c.ExpiresAt <= time.GetUtcNow().UtcDateTime) == 0,
            "issuing the next code swept the expired one");
    }

    // ---------------------------------------------------------------- parallel consume

    private static async Task ParallelConsumeAsync()
    {
        var root = new InMemoryDatabaseRoot();
        var dbName = NewDbName();
        var time = new ManualTime(new DateTimeOffset(2026, 11, 29, 12, 0, 0, TimeSpan.Zero));
        var userId = Guid.NewGuid();
        var issued = new TokenResponse("jwt-parallel", DateTime.UtcNow.AddHours(1), 60);

        string code;
        await using (var issuerContext = CreateContext(dbName, root))
        {
            code = await CreateService(issuerContext, time).IssueMobileAsync(userId, issued, string.Empty);
        }

        // Every "replica" is its own context over the same database, exactly like two API instances.
        var consumers = Enumerable.Range(0, 8).Select(async _ =>
        {
            await using var context = CreateContext(dbName, root);
            return await CreateService(context, time).ConsumeAsync(code, HandoffCodeKind.Mobile);
        });

        var results = await Task.WhenAll(consumers);
        var winners = results.Where(r => r is not null).ToList();
        Assert(winners.Count == 1, $"exactly one parallel consumer must win, got {winners.Count}");
        Assert(winners[0]!.Token == issued, "the winner gets the issued session");
    }

    // ---------------------------------------------------------------- PostgreSQL race (real provider)

    private const string PostgresAdmin =
        "Host=localhost;Port=5433;Database=postgres;Username=postgres;Password=postgres";

    private static string? PostgresSkipReason()
    {
        try
        {
            using var connection = new NpgsqlConnection(PostgresAdmin + ";Timeout=3");
            connection.Open();
            return null;
        }
        catch
        {
            return "requires Postgres on localhost:5433 (docker compose up)";
        }
    }

    // The in-memory lock guarantees the single-winner contract in tests, but the production claim is
    // about the database: this runs the real conditional UPDATE on PostgreSQL when it is available.
    private static async Task PostgresConsumeRaceAsync()
    {
        var dbName = "conexy_handoff_" + Guid.NewGuid().ToString("N");
        var connectionString = $"Host=localhost;Port=5433;Database={dbName};Username=postgres;Password=postgres";
        var userId = Guid.NewGuid();
        var issued = new TokenResponse("jwt-postgres-race", DateTime.UtcNow.AddHours(1), 60);

        string code;
        try
        {
            await using (var admin = new NpgsqlConnection(PostgresAdmin))
            {
                await admin.OpenAsync();
                await using var create = admin.CreateCommand();
                create.CommandText = $"CREATE DATABASE {dbName}";
                await create.ExecuteNonQueryAsync();
            }

            await using (var setup = new DbConexy(
                             new DbContextOptionsBuilder<DbConexy>().UseNpgsql(connectionString).Options))
            {
                await setup.Database.EnsureCreatedAsync();
                // The handoff table has a real FK to users; the owner must exist.
                setup.Users.Add(new User { Id = userId });
                await setup.SaveChangesAsync();
            }

            await using (var issuer = new DbConexy(
                             new DbContextOptionsBuilder<DbConexy>().UseNpgsql(connectionString).Options))
            {
                code = await CreateService(issuer, TimeProvider.System)
                    .IssueMobileAsync(userId, issued, string.Empty);
            }
        }
        catch
        {
            // The database could not be prepared; nothing to assert against.
            await DropDatabaseAsync(dbName);
            throw;
        }

        try
        {
            var consumers = Enumerable.Range(0, 8).Select(async _ =>
            {
                await using var context = new DbConexy(
                    new DbContextOptionsBuilder<DbConexy>().UseNpgsql(connectionString).Options);
                return await CreateService(context, TimeProvider.System).ConsumeAsync(code, HandoffCodeKind.Mobile);
            });

            var results = await Task.WhenAll(consumers);
            var winners = results.Where(r => r is not null).ToList();
            Assert(winners.Count == 1, $"PostgreSQL must let exactly one consume win, got {winners.Count}");
            Assert(winners[0]!.Token == issued, "the winner gets the issued session");
        }
        finally
        {
            await DropDatabaseAsync(dbName);
        }
    }

    private static async Task DropDatabaseAsync(string dbName)
    {
        try
        {
            await using var admin = new NpgsqlConnection(PostgresAdmin);
            await admin.OpenAsync();
            await using var drop = admin.CreateCommand();
            drop.CommandText = $"DROP DATABASE IF EXISTS {dbName} WITH (FORCE)";
            await drop.ExecuteNonQueryAsync();
        }
        catch
        {
            // Best-effort cleanup; never mask the original test result.
        }
    }

    // ---------------------------------------------------------------- restart / second replica

    private static async Task RestartPersistenceAsync()
    {
        var root = new InMemoryDatabaseRoot();
        var dbName = NewDbName();
        var time = new ManualTime(new DateTimeOffset(2026, 11, 29, 12, 0, 0, TimeSpan.Zero));
        var userId = Guid.NewGuid();
        var issued = new TokenResponse("jwt-after-restart", DateTime.UtcNow.AddHours(1), 60);

        string code;
        await using (var firstInstance = CreateContext(dbName, root))
        {
            code = await CreateService(firstInstance, time).IssueMobileAsync(userId, issued, string.Empty);
        }

        // "The API restarted": a brand-new context/service over the same database must still find the code.
        await using var secondInstance = CreateContext(dbName, root);
        var consumed = await CreateService(secondInstance, time).ConsumeAsync(code, HandoffCodeKind.Mobile);
        Assert(consumed?.Token == issued, "the code outlives the process that issued it");
    }

    // ---------------------------------------------------------------- bounded cleanup

    private static async Task CleanupAsync()
    {
        var root = new InMemoryDatabaseRoot();
        var dbName = NewDbName();
        var now = new DateTime(2026, 11, 29, 12, 0, 0, DateTimeKind.Utc);
        var time = new ManualTime(new DateTimeOffset(now));

        await using var context = CreateContext(dbName, root);
        var repository = new HandoffCodeRepository(context);

        for (var i = 0; i < 5; i++)
        {
            var added = await repository.TryAddAsync(new HandoffCodeEntity
            {
                CodeHash = i.ToString("x").PadLeft(64, '0'),
                Kind = HandoffCodeKind.Mobile,
                UserId = Guid.NewGuid(),
                Challenge = string.Empty,
                CreatedAt = now.AddMinutes(-10),
                ExpiresAt = now.AddMinutes(-5),
            });
            Assert(added, $"seeding expired row {i} succeeded");
        }

        var removed = await repository.DeleteExpiredAsync(now, maxRows: 2);
        Assert(removed == 2, $"a sweep is bounded to the requested batch, removed {removed}");
        Assert(await context.HandoffCodes.CountAsync() == 3, "three expired rows are left for the next sweep");

        // Issuing a new code triggers the same opportunistic sweep.
        var service = CreateService(context, time);
        var fresh = await service.IssueMobileAsync(Guid.NewGuid(), new TokenResponse("jwt", DateTime.UtcNow.AddHours(1), 60), string.Empty);
        Assert(fresh.Length == 32, "a new code is issued while sweeping");
        Assert(await context.HandoffCodes.CountAsync() == 1, "the bounded sweep removed the remaining expired rows");
        Assert(await context.HandoffCodes.CountAsync(c => c.ExpiresAt > now) == 1, "only the fresh code remains");
    }

    // ---------------------------------------------------------------- domain controller flow

    private static async Task DomainFlowAsync()
    {
        var time = new ManualTime(new DateTimeOffset(2026, 11, 29, 12, 0, 0, TimeSpan.Zero));
        var user = new User { Id = Guid.NewGuid(), Email = "domain@example.com", TokenVersion = 4 };
        var sourceToken = new TokenResponse("source-cookie", DateTime.UtcNow.AddDays(1), 60);
        var tokens = new FakeTokenService(sourceToken, user.Id, user.TokenVersion);
        var users = new FakeUserRepository(user);
        await using var context = CreateContext(NewDbName(), new InMemoryDatabaseRoot());
        var service = CreateService(context, time);

        var prepared = PrepareDomain(tokens, users, service);
        var started = await BeginDomain(tokens, users, service, sourceToken.Token, prepared.StartUrl);
        Assert(started.Host == "www.conexy.ru" && started.AbsolutePath == "/api/auth/domain/consume",
            "the valid flow returns to the original destination alias");
        var consume = QueryHelpers.ParseQuery(started.Query);
        var receiver = BuildController(tokens, users, service, started.Host, prepared.Cookie);
        var consumed = await receiver.DomainConsume(consume["code"], consume["next"], CancellationToken.None);
        Assert(consumed is LocalRedirectResult { Url: "/chat?x=1#notes" }, "the destination restores path, query and fragment");
        Assert(receiver.Response.Headers.SetCookie.ToString().Contains(AuthCookieName + "=", StringComparison.Ordinal),
            "the session cookie is set only after the browser-bound exchange");
        Assert(tokens.IssuedVersion == 4, "the destination token inherits the exact source token version");
        Assert(receiver.Response.Headers.CacheControl.ToString() == "no-store", "the exchange response is not cacheable");
        Assert(receiver.Response.Headers["Referrer-Policy"].ToString() == "no-referrer", "the code is not forwarded as Referer");

        var replay = await receiver.DomainConsume(consume["code"], consume["next"], CancellationToken.None);
        Assert(replay is LocalRedirectResult { Url: "/chat?x=1&sso=none#notes" },
            "the code burns once and the failure flag goes before the fragment");
    }

    private static async Task DomainRevokedAsync()
    {
        var time = new ManualTime(new DateTimeOffset(2026, 11, 29, 12, 0, 0, TimeSpan.Zero));
        var user = new User { Id = Guid.NewGuid(), TokenVersion = 7 };
        var sourceToken = new TokenResponse("source-cookie", DateTime.UtcNow.AddDays(1), 60);
        var tokens = new FakeTokenService(sourceToken, user.Id, user.TokenVersion);
        var users = new FakeUserRepository(user);
        await using var context = CreateContext(NewDbName(), new InMemoryDatabaseRoot());
        var service = CreateService(context, time);

        var prepared = PrepareDomain(tokens, users, service);
        var started = await BeginDomain(tokens, users, service, sourceToken.Token, prepared.StartUrl);
        await users.BumpTokenVersionAsync(user.Id);
        var consume = QueryHelpers.ParseQuery(started.Query);
        var receiver = BuildController(tokens, users, service, started.Host, prepared.Cookie);
        Assert(await receiver.DomainConsume(consume["code"], consume["next"], CancellationToken.None)
            is LocalRedirectResult { Url: "/chat?x=1&sso=none#notes" }, "an in-flight handoff ends at sign-in after global revocation");
        Assert(tokens.IssuedVersion is null && receiver.Response.Headers.SetCookie.Count == 0,
            "revoked handoff creates no new token or cookie");
    }

    private static (Uri StartUrl, string Cookie) PrepareDomain(ITokenService tokens, IUserRepository users, IHandoffCodeService service)
    {
        var browser = BuildController(tokens, users, service, "www.conexy.ru");
        browser.Request.Headers.Origin = "https://www.conexy.ru";
        browser.Request.Headers["Sec-Fetch-Site"] = "same-origin";
        var prepared = browser.DomainPrepare(new AuthController.DomainSsoPrepareRequest("conexyai.ru", "/chat?x=1#notes"));
        Assert(prepared is OkObjectResult, "the destination prepares a same-origin transfer");
        var value = ((OkObjectResult)prepared).Value!;
        var startUrl = new Uri((string)value.GetType().GetProperty("url")!.GetValue(value)!);
        var cookie = browser.Response.Headers.SetCookie.ToString();
        Assert(cookie.StartsWith("__Host-conexy_domain_sso=", StringComparison.Ordinal)
            && cookie.Contains("httponly", StringComparison.OrdinalIgnoreCase)
            && cookie.Contains("secure", StringComparison.OrdinalIgnoreCase)
            && cookie.Contains("path=/", StringComparison.OrdinalIgnoreCase)
            && cookie.Contains("samesite=lax", StringComparison.OrdinalIgnoreCase)
            && !cookie.Contains("domain=", StringComparison.OrdinalIgnoreCase), "browser secret is HttpOnly and host-only");
        var cookiePair = cookie.Split(';')[0];
        Assert(!startUrl.Query.Contains(cookiePair.Split('=')[1], StringComparison.Ordinal),
            "the raw destination secret is absent from navigation");
        return (startUrl, cookiePair);
    }

    private static async Task<Uri> BeginDomain(ITokenService tokens, IUserRepository users,
        IHandoffCodeService service, string token, Uri startUrl)
    {
        var source = BuildController(tokens, users, service, startUrl.Host, $"{AuthCookieName}={token}");
        var query = QueryHelpers.ParseQuery(startUrl.Query);
        var started = await source.DomainStart(query["to"], query["browser_challenge"], CancellationToken.None);
        Assert(started is RedirectResult, "an authenticated source returns a one-time destination transfer");
        return new Uri(((RedirectResult)started).Url!);
    }

    // ================================================================ helpers

    private static string NewDbName() => "handoff_" + Guid.NewGuid().ToString("N");

    private static DbConexy CreateContext(string dbName, InMemoryDatabaseRoot root) =>
        new(new DbContextOptionsBuilder<DbConexy>().UseTestDatabase(dbName, root).Options);

    private static HandoffCodeService CreateService(DbConexy context, TimeProvider time) =>
        new(new HandoffCodeRepository(context), new TestSecretProtector(), time, NullLogger<HandoffCodeService>.Instance);

    private static AuthController BuildController(
        ITokenService tokens, IUserRepository users, IHandoffCodeService handoffs, string host, string? cookie = null)
    {
        var http = new DefaultHttpContext();
        http.Request.Scheme = "https";
        http.Request.Host = new HostString(host);
        if (cookie is not null)
            http.Request.Headers.Cookie = cookie;

        return new AuthController(
            tokens,
            null!,
            null!,
            Options.Create(new GitHubOAuthOptions()),
            users,
            NullLogger<AuthController>.Instance,
            null!,
            new FakeRevocationValidator(),
            null!,
            handoffs)
        {
            ControllerContext = new ControllerContext { HttpContext = http },
        };
    }

    private static string Sha256Hex(string value) =>
        Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(value))).ToLowerInvariant();

    private static bool IsLowerHex(string value) =>
        value.Length > 0 && value.All(c => c is >= '0' and <= '9' or >= 'a' and <= 'f');

    private static string Base64Url(byte[] bytes) =>
        Convert.ToBase64String(bytes).TrimEnd('=').Replace('+', '-').Replace('/', '_');

    private sealed class ManualTime(DateTimeOffset start) : TimeProvider
    {
        public DateTimeOffset Now { get; private set; } = start;

        public override DateTimeOffset GetUtcNow() => Now;

        public void Advance(TimeSpan by) => Now += by;
    }

    /// <summary>
    /// HANDOFF_PERSIST: шифрование подменено base64-с-меткой, чтобы тест видел, что payload в БД
    /// не содержит JWT открытым текстом (и при этом честно проверял round-trip).
    /// </summary>
    private sealed class TestSecretProtector : ISecretProtector
    {
        private const string Prefix = "enc:";

        public string? Protect(string? plaintext) =>
            plaintext is null ? null : Prefix + Convert.ToBase64String(Encoding.UTF8.GetBytes(plaintext));

        public string? Unprotect(string? ciphertext)
        {
            if (ciphertext is null || ciphertext.Length <= Prefix.Length
                || !ciphertext.StartsWith(Prefix, StringComparison.Ordinal))
                return null;

            try
            {
                return Encoding.UTF8.GetString(Convert.FromBase64String(ciphertext[Prefix.Length..]));
            }
            catch (FormatException)
            {
                return null;
            }
        }
    }

    private sealed class FakeTokenService(TokenResponse token, Guid userId, int sourceVersion) : ITokenService
    {
        public int? IssuedVersion { get; private set; }

        public TokenResponse CreateToken(Guid userId, bool isAdmin, int tokenVersion)
        {
            IssuedVersion = tokenVersion;
            return token;
        }

        public TokenResponse CreateToken(User user) => token;

        public TokenResponse CreateDeviceToken(User user, Guid deviceKeyId) => token;

        public TokenResponse CreateHubToken(User user, Guid? deviceKeyId = null) => token;

        public ValidatedToken? ValidateToken(string value) =>
            value == token.Token
                ? new ValidatedToken(
                    token,
                    new ClaimsPrincipal(new ClaimsIdentity(new[]
                    {
                        new Claim(ClaimTypes.NameIdentifier, userId.ToString()),
                        new Claim(TokenRevocationValidator.TokenVersionClaim, sourceVersion.ToString(CultureInfo.InvariantCulture)),
                    }, "test")))
                : null;
    }

    private sealed class FakeRevocationValidator : ITokenRevocationValidator
    {
        public Task<TokenCheckResult> CheckAsync(ClaimsPrincipal principal, CancellationToken ct = default) =>
            Task.FromResult(TokenCheckResult.Valid(new UserAuthState(0, false)));
    }

    private sealed class FakeUserRepository(User? user) : IUserRepository
    {
        public Task<User?> GetByIdAsync(Guid id, CancellationToken ct = default) =>
            Task.FromResult(user?.Id == id ? user : null);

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
            Task.FromResult(user?.Id == userId ? new UserAuthState(user.TokenVersion, user.IsAdmin) : null);

        public Task<bool> BumpTokenVersionAsync(Guid userId, CancellationToken ct = default)
        {
            if (user?.Id != userId) return Task.FromResult(false);
            user.TokenVersion++;
            return Task.FromResult(true);
        }

        public Task<IReadOnlyList<Guid>> GetAdminUserIdsAsync(CancellationToken ct = default) =>
            throw new NotSupportedException();
    }
}
