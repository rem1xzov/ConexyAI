using Microsoft.Extensions.Caching.Memory;

namespace ConexyAI.Service.Device;

// DEVICE_KEY_BINDING: добавлено 2026-11-29 — проверка «ключ ещё не отозван» нужна на КАЖДОМ запросе
// с десктопным токеном, а ходить в БД за одной строкой на каждый запрос дорого. Кэш устроен как
// IUserAuthStateCache (TOKEN_REVOCATION): короткий TTL + явная инвалидация при отзыве. Инвалидацию
// делает DeviceKeyService.RevokeAsync уже ПОСЛЕ сохранения в БД, поэтому отзыв в этом процессе виден
// со следующего запроса; TTL ограничивает расхождение только для записей, сделанных другим процессом.
/// <summary>The slice of a device key row every device-token request is checked against.</summary>
public sealed record DeviceKeyAuthState(Guid UserId, bool Revoked);

public interface IDeviceKeyStateCache
{
    ValueTask<DeviceKeyAuthState?> GetOrLoadAsync(
        Guid keyId,
        Func<CancellationToken, Task<DeviceKeyAuthState?>> loader,
        CancellationToken ct = default);

    void Invalidate(Guid keyId);
}

public sealed class DeviceKeyStateCache : IDeviceKeyStateCache, IDisposable
{
    public static readonly TimeSpan Ttl = TimeSpan.FromSeconds(30);

    private readonly MemoryCache _cache = new(new MemoryCacheOptions { SizeLimit = 100_000 });

    // Гонка «загрузили живой ключ → параллельно его отозвали → положили живой в кэш» закрыта
    // счётчиком поколений: результат загрузки кладётся в кэш, только если за время загрузки не было
    // ни одной инвалидации. Отзывы редки, лишний промах кэша после них ничего не стоит.
    private long _generation;

    public async ValueTask<DeviceKeyAuthState?> GetOrLoadAsync(
        Guid keyId,
        Func<CancellationToken, Task<DeviceKeyAuthState?>> loader,
        CancellationToken ct = default)
    {
        if (_cache.TryGetValue(keyId, out DeviceKeyAuthState? cached) && cached is not null)
            return cached;

        var generation = Interlocked.Read(ref _generation);
        var loaded = await loader(ct);

        // Несуществующий ключ не кэшируем: такой токен просто не пройдёт проверку, а ключ,
        // строка которого появится позже, не будет «затенён» устаревшим «нет такого ключа».
        if (loaded is not null && Interlocked.Read(ref _generation) == generation)
        {
            _cache.Set(keyId, loaded, new MemoryCacheEntryOptions
            {
                AbsoluteExpirationRelativeToNow = Ttl,
                Size = 1
            });
        }

        return loaded;
    }

    public void Invalidate(Guid keyId)
    {
        Interlocked.Increment(ref _generation);
        _cache.Remove(keyId);
    }

    public void Dispose() => _cache.Dispose();
}
