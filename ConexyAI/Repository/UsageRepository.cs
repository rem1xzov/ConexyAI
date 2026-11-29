using ConexyAI.DbContext;
using ConexyAI.Entity;
using Microsoft.EntityFrameworkCore;
using Npgsql;

namespace ConexyAI.Repository;

// SUBSCRIPTION_TIERS: добавлено 2026-09-17
public class UsageRepository : IUsageRepository
{
    private readonly DbConexy _context;

    public UsageRepository(DbConexy context)
    {
        _context = context;
    }

    public async Task<UserUsageCounterEntity?> GetAsync(Guid userId, CancellationToken ct = default)
    {
        return await _context.UserUsageCounters
            .AsNoTracking()
            .FirstOrDefaultAsync(x => x.UserId == userId, ct);
    }

    public async Task<bool> TryCreateAsync(UserUsageCounterEntity entity, CancellationToken ct = default)
    {
        // LIMIT_ATOMIC: INSERT-first без UPDATE-фолбэка. Если строку уже создала другая реплика,
        // возвращаем false и НЕ пишем свою нулевую копию: на победившей строке могло уже пройти
        // начисление, и full-row UPDATE стёр бы его. Вызывающий перечитает строку победителя.
        try
        {
            await _context.UserUsageCounters.AddAsync(entity, ct);
            await _context.SaveChangesAsync(ct);
            return true;
        }
        catch (DbUpdateException ex) when (IsUniqueConstraintViolation(ex))
        {
            _context.Entry(entity).State = EntityState.Detached;
            return false;
        }
    }

    public async Task UpsertAsync(UserUsageCounterEntity entity, CancellationToken ct = default)
    {
        // LIMIT_ATOMIC: после перехода на TryCreateAsync полная запись строки осталась только для
        // смены тарифа (счётчик уже существует; событие редкое — оплата/истечение подписки).
        // Предпочитаем уже отслеживаемый экземпляр, чтобы EF не привязывал второй с тем же ключом.
        var local = _context.UserUsageCounters.Local.FirstOrDefault(e => e.UserId == entity.UserId);
        if (local != null)
        {
            _context.Entry(local).CurrentValues.SetValues(entity);
            await _context.SaveChangesAsync(ct);
            return;
        }

        // INSERT-first, falling back to UPDATE on a unique violation: так нет TOCTOU-щели
        // "AnyAsync(exists) -> Add/Update", где два запроса одновременно решают, что строки нет.
        try
        {
            await _context.UserUsageCounters.AddAsync(entity, ct);
            await _context.SaveChangesAsync(ct);
        }
        catch (DbUpdateException ex) when (IsUniqueConstraintViolation(ex))
        {
            // Строка уже есть: отсоединяем неудавшуюся вставку и обновляем существующую.
            _context.Entry(entity).State = EntityState.Detached;
            _context.UserUsageCounters.Update(entity);
            await _context.SaveChangesAsync(ct);
        }
    }

    // LIMIT_RACE / LIMIT_ATOMIC: счётчик раньше менялся read-modify-write под процессным локом
    // (SubscriptionService._userLocks). Теперь каждая мутация — одна UPDATE с условием в WHERE:
    // параллельные ходы одного пользователя, воркеры и реплики бэкенда не затирают друг друга,
    // а падение между чтением и записью больше не теряет расход.
    public async Task ResetExpiredWindowsAsync(
        Guid userId,
        DateTime now,
        DateTime flashResetAt,
        DateTime proResetAt,
        DateTime agentResetAt,
        DateTime agentDailyResetAt,
        DateTime coworkResetAt,
        CancellationToken ct = default)
    {
        if (!_context.Database.IsRelational())
        {
            await ResetExpiredWindowsInMemoryAsync(
                userId, now, flashResetAt, proResetAt, agentResetAt, agentDailyResetAt, coworkResetAt, ct);
            return;
        }

        // Один UPDATE: каждый пул сбрасывается, только если именно его метка окна уже в прошлом.
        // Проверка живёт в самой SQL-инструкции: сброс, гоняющийся с начислением, либо успевает
        // первым (начисление попадёт в новое окно), либо видит уже сдвинутую метку и ничего не
        // трогает — обнулить только что начисленный расход он больше не может.
        await _context.UserUsageCounters
            .Where(x => x.UserId == userId
                && (x.FlashWindowResetAt <= now
                    || x.ProWindowResetAt <= now
                    || x.AgentWindowResetAt <= now
                    || x.AgentDailyResetAt <= now
                    || x.CoworkWindowResetAt <= now))
            .ExecuteUpdateAsync(setters => setters
                    .SetProperty(x => x.FlashRequestsUsed, x => x.FlashWindowResetAt <= now ? 0 : x.FlashRequestsUsed)
                    .SetProperty(x => x.FlashWindowResetAt, x => x.FlashWindowResetAt <= now ? flashResetAt : x.FlashWindowResetAt)
                    .SetProperty(x => x.ProRequestsUsed, x => x.ProWindowResetAt <= now ? 0 : x.ProRequestsUsed)
                    .SetProperty(x => x.ProWindowResetAt, x => x.ProWindowResetAt <= now ? proResetAt : x.ProWindowResetAt)
                    .SetProperty(x => x.AgentTokensUsed, x => x.AgentWindowResetAt <= now ? 0L : x.AgentTokensUsed)
                    .SetProperty(x => x.CoderCachedTokens, x => x.AgentWindowResetAt <= now ? 0L : x.CoderCachedTokens)
                    .SetProperty(x => x.AgentWindowResetAt, x => x.AgentWindowResetAt <= now ? agentResetAt : x.AgentWindowResetAt)
                    // DAILY_CAP: суточное окно тикает независимо от недельного.
                    .SetProperty(x => x.AgentTokensToday, x => x.AgentDailyResetAt <= now ? 0L : x.AgentTokensToday)
                    .SetProperty(x => x.AgentDailyResetAt, x => x.AgentDailyResetAt <= now ? agentDailyResetAt : x.AgentDailyResetAt)
                    .SetProperty(x => x.CoworkRequestsUsed, x => x.CoworkWindowResetAt <= now ? 0 : x.CoworkRequestsUsed)
                    .SetProperty(x => x.CoworkTokensUsed, x => x.CoworkWindowResetAt <= now ? 0L : x.CoworkTokensUsed)
                    .SetProperty(x => x.CoworkCachedTokens, x => x.CoworkWindowResetAt <= now ? 0L : x.CoworkCachedTokens)
                    .SetProperty(x => x.CoworkWindowResetAt, x => x.CoworkWindowResetAt <= now ? coworkResetAt : x.CoworkWindowResetAt),
                ct);
        DetachTrackedCounter(userId);
    }

    public async Task<bool> TryChargeRequestAsync(
        Guid userId,
        UsageRequestPool pool,
        int limit,
        DateTime now,
        DateTime newWindowResetAt,
        CancellationToken ct = default)
    {
        if (!_context.Database.IsRelational())
            return await ChargeRequestInMemoryAsync(userId, pool, limit, now, newWindowResetAt, ct);

        int affected;
        switch (pool)
        {
            case UsageRequestPool.Flash:
            {
                // Инкремент и поворот окна — в одном SET. Лимит проверяется в WHERE, поэтому два
                // параллельных начисления не могут оба пройти проверку и перелить счётчик за лимит;
                // `OR resetAt <= now` не даёт отклонить первый запрос нового окна, у которого старый
                // расход уже упёрся в лимит.
                var query = _context.UserUsageCounters.Where(x => x.UserId == userId);
                if (limit > 0)
                    query = query.Where(x => x.FlashWindowResetAt <= now || x.FlashRequestsUsed < limit);

                affected = await query.ExecuteUpdateAsync(setters => setters
                        .SetProperty(x => x.FlashRequestsUsed, x => x.FlashWindowResetAt <= now ? 1 : x.FlashRequestsUsed + 1)
                        .SetProperty(x => x.FlashWindowResetAt, x => x.FlashWindowResetAt <= now ? newWindowResetAt : x.FlashWindowResetAt),
                    ct);
                break;
            }

            case UsageRequestPool.Pro:
            {
                var query = _context.UserUsageCounters.Where(x => x.UserId == userId);
                if (limit > 0)
                    query = query.Where(x => x.ProWindowResetAt <= now || x.ProRequestsUsed < limit);

                affected = await query.ExecuteUpdateAsync(setters => setters
                        .SetProperty(x => x.ProRequestsUsed, x => x.ProWindowResetAt <= now ? 1 : x.ProRequestsUsed + 1)
                        .SetProperty(x => x.ProWindowResetAt, x => x.ProWindowResetAt <= now ? newWindowResetAt : x.ProWindowResetAt),
                    ct);
                break;
            }

            case UsageRequestPool.Cowork:
            {
                var query = _context.UserUsageCounters.Where(x => x.UserId == userId);
                if (limit > 0)
                    query = query.Where(x => x.CoworkWindowResetAt <= now || x.CoworkRequestsUsed < limit);

                affected = await query.ExecuteUpdateAsync(setters => setters
                        .SetProperty(x => x.CoworkRequestsUsed, x => x.CoworkWindowResetAt <= now ? 1 : x.CoworkRequestsUsed + 1)
                        .SetProperty(x => x.CoworkWindowResetAt, x => x.CoworkWindowResetAt <= now ? newWindowResetAt : x.CoworkWindowResetAt),
                    ct);
                break;
            }

            default:
                throw new ArgumentOutOfRangeException(nameof(pool), pool, "unknown request pool");
        }

        DetachTrackedCounter(userId);
        return affected > 0;
    }

    public async Task<bool> TryChargeTokenPoolAsync(
        Guid userId,
        UsageTokenPool pool,
        UserUsageCounterEntity expected,
        long toTier,
        long toTopUp,
        long cachedTokens,
        DateTime now,
        CancellationToken ct = default)
    {
        if (!_context.Database.IsRelational())
        {
            return await ChargeTokenPoolInMemoryAsync(
                userId, pool, toTier, toTopUp, cachedTokens, now, ct);
        }

        // Снапшот разложен по локальным переменным: EF параметризует их в WHERE, и UPDATE проходит,
        // только если строка всё ещё в том состоянии, из которого считался сплит. Иначе — 0 строк,
        // вызывающий перечитывает счётчик и пересчитывает сплит (никакого потерянного апдейта).
        var expectedUsed = pool == UsageTokenPool.Agent ? expected.AgentTokensUsed : expected.CoworkTokensUsed;
        var expectedTopUp = pool == UsageTokenPool.Agent ? expected.CoderTopUpUsed : expected.CoworkTopUpUsed;
        var expectedCached = pool == UsageTokenPool.Agent ? expected.CoderCachedTokens : expected.CoworkCachedTokens;
        var expectedToday = expected.AgentTokensToday;

        int affected;
        if (pool == UsageTokenPool.Agent)
        {
            // Окна проверяются в WHERE: если недельное/суточное окно успело истечь между чтением и
            // записью, UPDATE не пройдёт и расход не ляжет в уже мёртвое окно (его бы обнулил сброс).
            affected = await _context.UserUsageCounters
                .Where(x => x.UserId == userId
                    && x.AgentWindowResetAt > now
                    && x.AgentDailyResetAt > now
                    && x.AgentTokensUsed == expectedUsed
                    && x.CoderTopUpUsed == expectedTopUp
                    && x.CoderCachedTokens == expectedCached
                    && x.AgentTokensToday == expectedToday)
                .ExecuteUpdateAsync(setters => setters
                        .SetProperty(x => x.AgentTokensUsed, x => x.AgentTokensUsed + toTier)
                        // DAILY_CAP: дневной потолок считает только расход по тарифу.
                        .SetProperty(x => x.AgentTokensToday, x => x.AgentTokensToday + toTier)
                        .SetProperty(x => x.CoderTopUpUsed, x => x.CoderTopUpUsed + toTopUp)
                        // CACHE_STATS: показной объём кэша двигается вместе с расходом.
                        .SetProperty(x => x.CoderCachedTokens, x => x.CoderCachedTokens + cachedTokens),
                    ct);
        }
        else
        {
            affected = await _context.UserUsageCounters
                .Where(x => x.UserId == userId
                    && x.CoworkWindowResetAt > now
                    && x.CoworkTokensUsed == expectedUsed
                    && x.CoworkTopUpUsed == expectedTopUp
                    && x.CoworkCachedTokens == expectedCached)
                .ExecuteUpdateAsync(setters => setters
                        .SetProperty(x => x.CoworkTokensUsed, x => x.CoworkTokensUsed + toTier)
                        .SetProperty(x => x.CoworkTopUpUsed, x => x.CoworkTopUpUsed + toTopUp)
                        .SetProperty(x => x.CoworkCachedTokens, x => x.CoworkCachedTokens + cachedTokens),
                    ct);
        }

        DetachTrackedCounter(userId);
        return affected == 1;
    }

    public async Task ResetAllCountersAsync(
        Guid userId,
        DateTime now,
        DateTime flashResetAt,
        DateTime proResetAt,
        DateTime agentResetAt,
        DateTime agentDailyResetAt,
        DateTime coworkResetAt,
        CancellationToken ct = default)
    {
        if (!_context.Database.IsRelational())
        {
            var tracked = await LoadCounterForUpdateAsync(userId, ct);
            if (tracked is null) return;

            tracked.FlashRequestsUsed = 0;
            tracked.ProRequestsUsed = 0;
            tracked.CoworkRequestsUsed = 0;
            tracked.AgentTokensUsed = 0;
            tracked.AgentTokensToday = 0;
            tracked.CoworkTokensUsed = 0;
            tracked.CoderCachedTokens = 0;
            tracked.CoworkCachedTokens = 0;
            tracked.FlashWindowResetAt = flashResetAt;
            tracked.ProWindowResetAt = proResetAt;
            tracked.AgentWindowResetAt = agentResetAt;
            tracked.AgentDailyResetAt = agentDailyResetAt;
            tracked.CoworkWindowResetAt = coworkResetAt;
            await _context.SaveChangesAsync(ct);
            return;
        }

        // LIMIT_RESET: все пулы одной строки обнуляются одной UPDATE — сброс или виден целиком,
        // или не виден вовсе (падение посреди сброса не оставит половину лимитов старыми).
        await _context.UserUsageCounters
            .Where(x => x.UserId == userId)
            .ExecuteUpdateAsync(setters => setters
                    .SetProperty(x => x.FlashRequestsUsed, 0)
                    .SetProperty(x => x.ProRequestsUsed, 0)
                    .SetProperty(x => x.CoworkRequestsUsed, 0)
                    .SetProperty(x => x.AgentTokensUsed, 0L)
                    .SetProperty(x => x.AgentTokensToday, 0L)
                    .SetProperty(x => x.CoworkTokensUsed, 0L)
                    .SetProperty(x => x.CoderCachedTokens, 0L)
                    .SetProperty(x => x.CoworkCachedTokens, 0L)
                    .SetProperty(x => x.FlashWindowResetAt, flashResetAt)
                    .SetProperty(x => x.ProWindowResetAt, proResetAt)
                    .SetProperty(x => x.AgentWindowResetAt, agentResetAt)
                    .SetProperty(x => x.AgentDailyResetAt, agentDailyResetAt)
                    .SetProperty(x => x.CoworkWindowResetAt, coworkResetAt),
                ct);
        DetachTrackedCounter(userId);
    }

    // ---- InMemory-путь (только тесты): повторяет ту же семантику, что и SQL выше. ----

    private async Task ResetExpiredWindowsInMemoryAsync(
        Guid userId,
        DateTime now,
        DateTime flashResetAt,
        DateTime proResetAt,
        DateTime agentResetAt,
        DateTime agentDailyResetAt,
        DateTime coworkResetAt,
        CancellationToken ct)
    {
        var counter = await LoadCounterForUpdateAsync(userId, ct);
        if (counter is null) return;

        if (now >= counter.FlashWindowResetAt)
        {
            counter.FlashRequestsUsed = 0;
            counter.FlashWindowResetAt = flashResetAt;
        }
        if (now >= counter.ProWindowResetAt)
        {
            counter.ProRequestsUsed = 0;
            counter.ProWindowResetAt = proResetAt;
        }
        if (now >= counter.AgentWindowResetAt)
        {
            counter.AgentTokensUsed = 0;
            counter.CoderCachedTokens = 0;
            counter.AgentWindowResetAt = agentResetAt;
        }
        if (now >= counter.AgentDailyResetAt)
        {
            counter.AgentTokensToday = 0;
            counter.AgentDailyResetAt = agentDailyResetAt;
        }
        if (now >= counter.CoworkWindowResetAt)
        {
            counter.CoworkRequestsUsed = 0;
            counter.CoworkTokensUsed = 0;
            counter.CoworkCachedTokens = 0;
            counter.CoworkWindowResetAt = coworkResetAt;
        }

        await _context.SaveChangesAsync(ct);
    }

    private async Task<bool> ChargeRequestInMemoryAsync(
        Guid userId,
        UsageRequestPool pool,
        int limit,
        DateTime now,
        DateTime newWindowResetAt,
        CancellationToken ct)
    {
        var counter = await LoadCounterForUpdateAsync(userId, ct);
        if (counter is null) return false;

        switch (pool)
        {
            case UsageRequestPool.Flash:
                if (counter.FlashWindowResetAt <= now)
                {
                    counter.FlashRequestsUsed = 1;
                    counter.FlashWindowResetAt = newWindowResetAt;
                }
                else if (limit <= 0 || counter.FlashRequestsUsed < limit)
                {
                    counter.FlashRequestsUsed++;
                }
                else
                {
                    return false;
                }
                break;

            case UsageRequestPool.Pro:
                if (counter.ProWindowResetAt <= now)
                {
                    counter.ProRequestsUsed = 1;
                    counter.ProWindowResetAt = newWindowResetAt;
                }
                else if (limit <= 0 || counter.ProRequestsUsed < limit)
                {
                    counter.ProRequestsUsed++;
                }
                else
                {
                    return false;
                }
                break;

            case UsageRequestPool.Cowork:
                if (counter.CoworkWindowResetAt <= now)
                {
                    counter.CoworkRequestsUsed = 1;
                    counter.CoworkWindowResetAt = newWindowResetAt;
                }
                else if (limit <= 0 || counter.CoworkRequestsUsed < limit)
                {
                    counter.CoworkRequestsUsed++;
                }
                else
                {
                    return false;
                }
                break;

            default:
                throw new ArgumentOutOfRangeException(nameof(pool), pool, "unknown request pool");
        }

        await _context.SaveChangesAsync(ct);
        return true;
    }

    private async Task<bool> ChargeTokenPoolInMemoryAsync(
        Guid userId,
        UsageTokenPool pool,
        long toTier,
        long toTopUp,
        long cachedTokens,
        DateTime now,
        CancellationToken ct)
    {
        var counter = await LoadCounterForUpdateAsync(userId, ct);
        if (counter is null) return false;

        if (pool == UsageTokenPool.Agent)
        {
            // Окно истекло — сообщаем «не записалось»: вызывающий перечитает счётчик, выполнит
            // атомарный сброс окна и повторит начисление, уже в новом окне.
            if (counter.AgentWindowResetAt <= now || counter.AgentDailyResetAt <= now) return false;

            counter.AgentTokensUsed += toTier;
            counter.AgentTokensToday += toTier;
            counter.CoderTopUpUsed += toTopUp;
            counter.CoderCachedTokens += cachedTokens;
        }
        else
        {
            if (counter.CoworkWindowResetAt <= now) return false;

            counter.CoworkTokensUsed += toTier;
            counter.CoworkTopUpUsed += toTopUp;
            counter.CoworkCachedTokens += cachedTokens;
        }

        await _context.SaveChangesAsync(ct);
        return true;
    }

    /// <summary>
    /// Загружает строку счётчика для изменения на нереляционном провайдере и, если EF уже
    /// отслеживает её, перечитывает из хранилища — иначе мутация пошла бы по устаревшей копии.
    /// </summary>
    private async Task<UserUsageCounterEntity?> LoadCounterForUpdateAsync(Guid userId, CancellationToken ct)
    {
        var local = _context.UserUsageCounters.Local.FirstOrDefault(x => x.UserId == userId);
        if (local is not null)
        {
            var state = _context.Entry(local).State;
            if (state is EntityState.Unchanged or EntityState.Modified)
                await _context.Entry(local).ReloadAsync(ct);
            return local;
        }

        return await _context.UserUsageCounters.FirstOrDefaultAsync(x => x.UserId == userId, ct);
    }

    /// <summary>
    /// LIMIT_ATOMIC: bulk UPDATE идёт мимо change tracker. Снимаем устаревшую отслеживаемую копию,
    /// чтобы её нельзя было записать обратно (например, при смене тарифа) и откатить атомарное
    /// начисление.
    /// </summary>
    private void DetachTrackedCounter(Guid userId)
    {
        var local = _context.UserUsageCounters.Local.FirstOrDefault(x => x.UserId == userId);
        if (local is not null)
            _context.Entry(local).State = EntityState.Detached;
    }

    private static bool IsUniqueConstraintViolation(DbUpdateException ex) =>
        ex.InnerException is PostgresException { SqlState: PostgresErrorCodes.UniqueViolation };
}
