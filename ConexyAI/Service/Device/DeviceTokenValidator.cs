using System.Security.Claims;
using ConexyAI.DbContext;
using ConexyAI.Extensions;
using Microsoft.EntityFrameworkCore;

namespace ConexyAI.Service.Device;

// DEVICE_KEY_BINDING: добавлено 2026-11-29 — проверка десктопного JWT по ключу, которым он выдан.
//
// Раньше отзыв ключа в настройках означал только «этим ключом нельзя получить НОВЫЙ токен»: уже
// выданный 90-дневный JWT продолжал работать, то есть утёкший ключ достаточно было один раз обменять,
// а «отзыв» ничего не отзывал. Теперь токен несёт claim dkid, и на каждом запросе (через
// JwtBearerEvents.OnTokenValidated) проверяется, что строка device_api_keys существует, принадлежит
// тому же пользователю и не помечена RevokedAt. Кэш (IDeviceKeyStateCache) убирает лишние запросы в БД.
/// <summary>Outcome of <see cref="IDeviceTokenValidator.CheckAsync"/>.</summary>
public sealed record DeviceTokenCheckResult(bool IsValid, string? FailureReason)
{
    public static readonly DeviceTokenCheckResult Valid = new(true, null);
    public static DeviceTokenCheckResult Invalid(string reason) => new(false, reason);
}

/// <summary>
/// Rejects device-scoped tokens whose key has been revoked (or no longer exists). Ordinary user
/// sessions are not touched: the check only applies when the token carries <c>src=device</c>.
/// </summary>
public interface IDeviceTokenValidator
{
    Task<DeviceTokenCheckResult> CheckAsync(ClaimsPrincipal principal, CancellationToken ct = default);
}

public sealed class DeviceTokenValidator : IDeviceTokenValidator
{
    public const string ReasonNoUserId = "device_token_without_user";
    public const string ReasonNoKeyId = "device_token_without_key_id";
    public const string ReasonKeyNotFound = "device_key_not_found";
    public const string ReasonKeyRevoked = "device_key_revoked";
    public const string ReasonWrongUser = "device_key_owner_mismatch";

    private readonly DbConexy _db;
    private readonly IDeviceKeyStateCache _cache;

    public DeviceTokenValidator(DbConexy db, IDeviceKeyStateCache cache)
    {
        _db = db;
        _cache = cache;
    }

    public async Task<DeviceTokenCheckResult> CheckAsync(ClaimsPrincipal principal, CancellationToken ct = default)
    {
        // Обычная сессия сайта — эту проверку не трогаем.
        if (principal.FindFirst(ITokenService.DeviceSourceClaim)?.Value != ITokenService.DeviceSourceValue)
            return DeviceTokenCheckResult.Valid;

        if (!principal.TryGetUserId(out var userId))
            return DeviceTokenCheckResult.Invalid(ReasonNoUserId);

        // Токены, выданные до релиза привязки к ключу, не содержат dkid: отклонить их — осознанное
        // решение. Клиент десктопа сам обменивает ключ на новый токен при следующем обращении, а
        // оставить такие токены живыми значило бы оставить дыру с отзывом открытой ещё 90 дней.
        if (!Guid.TryParse(principal.FindFirst(ITokenService.DeviceKeyIdClaim)?.Value, out var keyId))
            return DeviceTokenCheckResult.Invalid(ReasonNoKeyId);

        var state = await _cache.GetOrLoadAsync(keyId, c => LoadAsync(keyId, c), ct);
        if (state is null)
            return DeviceTokenCheckResult.Invalid(ReasonKeyNotFound);
        if (state.Revoked)
            return DeviceTokenCheckResult.Invalid(ReasonKeyRevoked);
        if (state.UserId != userId)
            return DeviceTokenCheckResult.Invalid(ReasonWrongUser);
        return DeviceTokenCheckResult.Valid;
    }

    private async Task<DeviceKeyAuthState?> LoadAsync(Guid keyId, CancellationToken ct)
    {
        var row = await _db.DeviceApiKeys.AsNoTracking()
            .Where(k => k.Id == keyId)
            .Select(k => new { k.UserId, Revoked = k.RevokedAt != null })
            .FirstOrDefaultAsync(ct);
        return row is null ? null : new DeviceKeyAuthState(row.UserId, row.Revoked);
    }
}
