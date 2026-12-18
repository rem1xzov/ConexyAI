using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using ConexyAI.Configuration;
using ConexyAI.Contract;
using ConexyAI.Entity;
using ConexyAI.Repository;
using Microsoft.Extensions.Logging;

namespace ConexyAI.Service.Auth;

// HANDOFF_PERSIST: добавлено 2026-11-29. Единая точка выдачи/обмена одноразовых кодов передачи
// сессии. Коды больше не живут в статических словарях AuthController: сырой код в БД не попадает
// (хранится только SHA-256), полезная нагрузка мобильного кода (готовый JWT) шифруется тем же
// ISecretProtector, что и прочие пользовательские секреты, а обмен идёт атомарным UPDATE в
// репозитории — ровно один вызывающий получает код, даже если одновременно отвечают две реплики.
/// <summary>Result of a successful single-use code exchange.</summary>
/// <param name="UserId">Owner of the session the code transferred.</param>
/// <param name="Kind">Flow the code was issued for (always the requested one on success).</param>
/// <param name="Token">Issued mobile/desktop session for <see cref="HandoffCodeKind.Mobile"/>; <c>null</c> for domain codes.</param>
/// <param name="PkceChallenge">PKCE S256 challenge bound to the code; empty for the visual desktop handoff.</param>
public sealed record HandoffConsumeResult(
    Guid UserId,
    HandoffCodeKind Kind,
    TokenResponse? Token,
    string PkceChallenge);

/// <summary>Source session version to use when minting a session on the destination.</summary>
public sealed record DomainHandoffResult(Guid UserId, int TokenVersion);

public interface IHandoffCodeService
{
    /// <summary>Stores a mobile/deep-link (or visual desktop) code for <paramref name="token"/> and returns the raw code.</summary>
    Task<string> IssueMobileAsync(
        Guid userId, TokenResponse token, string pkceChallenge, CancellationToken ct = default);

    /// <summary>Issues a code usable only by the browser and exact domain that initiated SSO.</summary>
    Task<string> IssueDomainAsync(Guid userId, string targetHost, int tokenVersion, string browserChallenge,
        CancellationToken ct = default);

    /// <summary>Claims a live code only for its originating browser challenge and destination.</summary>
    Task<DomainHandoffResult?> ConsumeDomainAsync(string code, string targetHost, string browserChallenge,
        CancellationToken ct = default);

    /// <summary>
    /// Consumes a mobile/desktop code. Returns <c>null</c> for an unknown, expired or already-used
    /// code. The row is claimed before PKCE validation, so a failed mobile exchange also burns it.
    /// Domain SSO uses its separate browser-bound lookup.
    /// </summary>
    Task<HandoffConsumeResult?> ConsumeAsync(
        string code, HandoffCodeKind kind, CancellationToken ct = default);
}

/// <summary>
/// HANDOFF_PERSIST: the exact JSON shape stored (encrypted) in
/// <see cref="HandoffCodeEntity.TokenPayload"/> for mobile/desktop codes. Keeping it explicit means
/// the database format does not silently follow <see cref="TokenResponse"/> if that record grows.
/// </summary>
public sealed record HandoffTokenPayload(string Token, DateTime ExpiresAtUtc, int LifetimeMinutes);

public class HandoffCodeService : IHandoffCodeService
{
    /// <summary>
    /// Two minutes for both flows — the same TTL the in-memory dictionaries used, kept so clients and
    /// error handling do not change.
    /// </summary>
    public static readonly TimeSpan Ttl = TimeSpan.FromMinutes(2);

    // Opportunistic cleanup runs on issue. Bounded: at most this many expired rows per issue, so a
    // backlog of dead rows is drained gradually instead of one request deleting an unbounded set.
    private const int CleanupBatchSize = 200;

    // 128-bit codes from a CSPRNG: a SHA-256 collision is not a real risk. The retry is only here so a
    // duplicate insert (unique index) can never surface as a 500 on a login path.
    private const int MaxIssueAttempts = 3;

    private const int CodeBytes = 16;

    private readonly IHandoffCodeRepository _repository;
    private readonly ISecretProtector _protector;
    private readonly TimeProvider _time;
    private readonly ILogger<HandoffCodeService> _logger;

    public HandoffCodeService(
        IHandoffCodeRepository repository,
        ISecretProtector protector,
        TimeProvider time,
        ILogger<HandoffCodeService> logger)
    {
        _repository = repository;
        _protector = protector;
        _time = time;
        _logger = logger;
    }

    public Task<string> IssueMobileAsync(
        Guid userId, TokenResponse token, string pkceChallenge, CancellationToken ct = default)
    {
        // Controlled serialization: exactly the three fields of TokenResponse, encrypted before it
        // touches the table. The raw JWT therefore never exists at rest (and never in backups) even
        // though the row lives for two minutes.
        var payload = _protector.Protect(SerializeToken(token))
                      ?? throw new InvalidOperationException("Could not protect the handoff token payload.");

        return IssueAsync(userId, HandoffCodeKind.Mobile, payload, pkceChallenge, metadata: null, ct);
    }

    // Keep using the existing columns: no migration and no mobile payload changes. Legacy
    // unbound codes use a different digest and cannot be redeemed through this flow.
    private sealed record DomainMetadata(string Host, int Version);

    public Task<string> IssueDomainAsync(Guid userId, string targetHost, int tokenVersion, string browserChallenge,
        CancellationToken ct = default)
    {
        if (!ValidDomainBinding(targetHost, browserChallenge) || tokenVersion < 0)
            throw new ArgumentException("Missing domain session binding.");
        var host = targetHost.ToLowerInvariant();
        return IssueAsync(userId, HandoffCodeKind.Domain, tokenPayload: null,
            pkceChallenge: browserChallenge, JsonSerializer.Serialize(new DomainMetadata(host, tokenVersion)),
            ct, code => DomainHash(code, host, browserChallenge));
    }

    public async Task<DomainHandoffResult?> ConsumeDomainAsync(string code, string targetHost, string browserChallenge,
        CancellationToken ct = default)
    {
        if (!ValidDomainBinding(targetHost, browserChallenge)
            || code.Length != CodeBytes * 2 || !code.All(c => c is >= '0' and <= '9' or >= 'a' and <= 'f'))
            return null;

        var host = targetHost.ToLowerInvariant();
        var row = await _repository.TryConsumeAsync(DomainHash(code, host, browserChallenge),
            HandoffCodeKind.Domain, _time.GetUtcNow().UtcDateTime, ct);
        if (row?.Metadata is not { } json) return null;
        try
        {
            var metadata = JsonSerializer.Deserialize<DomainMetadata>(json);
            if (metadata is not { Version: >= 0 } || metadata.Host != host || row.Challenge != browserChallenge)
                return null;
            return new DomainHandoffResult(row.UserId, metadata.Version);
        }
        catch (JsonException)
        {
            return null;
        }
    }

    private static bool ValidDomainBinding(string targetHost, string browserChallenge) =>
        ProductDomains.IsKnownHost(targetHost) && browserChallenge is { Length: 43 }
        && browserChallenge.All(c => c is >= 'A' and <= 'Z' or >= 'a' and <= 'z'
            or >= '0' and <= '9' or '-' or '_');

    private static string DomainHash(string code, string targetHost, string browserChallenge) =>
        Hash($"domain-v1\n{targetHost}\n{browserChallenge}\n{code}");

    public async Task<HandoffConsumeResult?> ConsumeAsync(
        string code, HandoffCodeKind kind, CancellationToken ct = default)
    {
        if (kind != HandoffCodeKind.Mobile) return null;

        // Hash even a junk code: an indexed equality lookup on 64 chars is cheap, and no user input
        // ever reaches the database as text.
        var row = await _repository.TryConsumeAsync(Hash(code), kind, _time.GetUtcNow().UtcDateTime, ct);
        if (row is null)
            return null;

        var token = DeserializeToken(row.TokenPayload);
        if (token is null)
        {
            // The row is already burned at this point: a corrupt/foreign-key payload must not fall
            // back to an unauthenticated retry path.
            _logger.LogWarning(
                "Handoff code {HandoffId}: stored token payload is unreadable; the code stays consumed.", row.Id);
            return null;
        }

        return new HandoffConsumeResult(row.UserId, row.Kind, token, row.Challenge);
    }

    private async Task<string> IssueAsync(
        Guid userId,
        HandoffCodeKind kind,
        string? tokenPayload,
        string pkceChallenge,
        string? metadata,
        CancellationToken ct,
        Func<string, string>? hashCode = null)
    {
        var now = _time.GetUtcNow().UtcDateTime;

        for (var attempt = 0; attempt < MaxIssueAttempts; attempt++)
        {
            var code = GenerateCode();
            var entity = new HandoffCodeEntity
            {
                CodeHash = hashCode?.Invoke(code) ?? Hash(code),
                Kind = kind,
                UserId = userId,
                TokenPayload = tokenPayload,
                Challenge = pkceChallenge,
                Metadata = metadata,
                CreatedAt = now,
                ExpiresAt = now.Add(Ttl),
            };

            if (!await _repository.TryAddAsync(entity, ct))
                continue;

            await CleanupExpiredAsync(now, ct);
            return code;
        }

        // 128-bit CSPRNG codes colliding three times in a row means the generator is broken, not that
        // the client did something wrong. Fail loudly instead of issuing a code that cannot be stored.
        throw new InvalidOperationException("Could not store a handoff code: repeated code-hash collision.");
    }

    /// <summary>
    /// Removes a bounded batch of expired rows. Cleanup is best-effort: a failed sweep must never break
    /// issuing a login code, and the next issue will try again.
    /// </summary>
    private async Task CleanupExpiredAsync(DateTime now, CancellationToken ct)
    {
        try
        {
            var removed = await _repository.DeleteExpiredAsync(now, CleanupBatchSize, ct);
            if (removed > 0)
                _logger.LogDebug("Handoff codes: removed {Count} expired rows.", removed);
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            _logger.LogWarning(ex, "Handoff codes: could not clean up expired rows; issuing is unaffected.");
        }
    }

    /// <summary>128 bits from the CSPRNG as lower-case hex — the same shape the mobile/desktop codes had.</summary>
    private static string GenerateCode() =>
        Convert.ToHexString(RandomNumberGenerator.GetBytes(CodeBytes)).ToLowerInvariant();

    /// <summary>Lower-case hex SHA-256; the only representation of the code that reaches the database.</summary>
    private static string Hash(string code) =>
        Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(code))).ToLowerInvariant();

    /// <summary>Serializes exactly the <see cref="TokenResponse"/> fields into the controlled payload shape.</summary>
    private static string SerializeToken(TokenResponse token) =>
        JsonSerializer.Serialize(new HandoffTokenPayload(token.Token, token.ExpiresAtUtc, token.LifetimeMinutes));

    private TokenResponse? DeserializeToken(string? payload)
    {
        try
        {
            var json = _protector.Unprotect(payload);
            if (json is null)
                return null;

            var stored = JsonSerializer.Deserialize<HandoffTokenPayload>(json);
            if (stored is null || stored.Token is not { Length: > 0 })
                return null;

            return new TokenResponse(stored.Token, stored.ExpiresAtUtc, stored.LifetimeMinutes);
        }
        catch (Exception ex) when (ex is JsonException or FormatException or CryptographicException)
        {
            return null;
        }
    }
}
