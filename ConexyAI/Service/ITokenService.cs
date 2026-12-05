using System.Security.Claims;
using ConexyAI.Contract;
using ConexyAI.Entity;

namespace ConexyAI.Service;

public interface ITokenService
{
    /// <summary>
    /// Issues a signed JWT whose <c>sub</c> claim (exposed to the app as
    /// <see cref="System.Security.Claims.ClaimTypes.NameIdentifier"/>) carries the
    /// authenticated user id.
    /// </summary>
    /// <remarks>
    /// TOKEN_REVOCATION: добавлено 2026-09-24 (ревью M19) — <paramref name="tokenVersion"/> обязателен
    /// и попадает в claim <c>tv</c>; токен живёт, пока он равен <c>User.TokenVersion</c> в БД.
    /// Поэтому версия берётся только из свежепрочитанной строки пользователя — см. перегрузку
    /// <see cref="CreateToken(User)"/>.
    /// </remarks>
    TokenResponse CreateToken(Guid userId, bool isAdmin, int tokenVersion);

    /// <summary>Issues a JWT for <paramref name="user"/> (its id, admin flag and token version).</summary>
    TokenResponse CreateToken(User user);

    /// <summary>Claim-маркер токена, полученного обменом десктопного ключа: такой токен не может выпускать новые ключи.</summary>
    public const string DeviceSourceClaim = "src";

    public const string DeviceSourceValue = "device";

    // DEVICE_KEY_BINDING: добавлено 2026-11-29 — токен десктопа привязан к конкретному ключу в БД.
    // Без этой привязки отзыв ключа не отзывал уже выданные 90-дневные токены: утёкший ключ можно
    // было один раз обменять и пользоваться токеном, даже после "отзыва" ключа в настройках.
    // Проверяется на каждом запросе (см. ITokenService + DeviceTokenValidator).
    /// <summary>JWT claim с id ключа десктопа (<see cref="Entity.DeviceApiKeyEntity.Id"/>), выдавшего токен.</summary>
    public const string DeviceKeyIdClaim = "dkid";

    /// <summary>
    /// Issues a JWT for <paramref name="user"/> marked as obtained from the given desktop key.
    /// <paramref name="deviceKeyId"/> связывает токен с ключом, чтобы отзыв ключа гасил и токен.
    /// </summary>
    TokenResponse CreateDeviceToken(User user, Guid deviceKeyId);

    /// <summary>Short-lived token accepted only by the SignalR hub endpoint.</summary>
    TokenResponse CreateHubToken(User user, Guid? deviceKeyId = null);

    public const string HubScopeClaim = "scope";
    public const string HubScopeValue = "hub";

    // GITHUB_OAUTH: добавлено 2026-09-19
    /// <summary>
    /// Validates a JWT (signature, issuer, audience, lifetime) and returns its expiry and claims
    /// when valid; otherwise <c>null</c>. Used by <c>/api/auth/session</c> and logout, which read
    /// the token from the httpOnly cookie. This does NOT check revocation — callers pair it with
    /// <c>ITokenRevocationValidator</c>.
    /// </summary>
    ValidatedToken? ValidateToken(string token);
}

// TOKEN_REVOCATION: добавлено 2026-09-24
/// <summary>A signature/lifetime-valid token: the response to hand back plus its claims.</summary>
public sealed record ValidatedToken(TokenResponse Response, ClaimsPrincipal Principal);
