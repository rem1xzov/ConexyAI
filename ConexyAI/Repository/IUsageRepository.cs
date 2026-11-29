using ConexyAI.Entity;

namespace ConexyAI.Repository;

// SUBSCRIPTION_TIERS: добавлено 2026-09-17

// LIMIT_ATOMIC: пул запросов, который двигает начисление. Enum вместо строки — чтобы switch в
// репозитории был исчерпывающим и компилятор ловил новый пул, для которого нет атомарного пути.
public enum UsageRequestPool
{
    Flash,
    Pro,
    Cowork
}

// LIMIT_ATOMIC: пул токенов. Coder (и прочие агентские модели) платят из Agent, Cowork — из Cowork.
public enum UsageTokenPool
{
    Agent,
    Cowork
}

public interface IUsageRepository
{
    Task<UserUsageCounterEntity?> GetAsync(Guid userId, CancellationToken ct = default);

    /// <summary>
    /// LIMIT_ATOMIC: inserts the row if it does not exist yet (first access for a user). Returns false
    /// when another replica won the insert; the caller re-reads the winner's row instead of writing its
    /// own zeroed copy over a charge that may already have landed on it.
    /// </summary>
    Task<bool> TryCreateAsync(UserUsageCounterEntity entity, CancellationToken ct = default);

    /// <summary>Inserts or updates the user's usage counter row.</summary>
    Task UpsertAsync(UserUsageCounterEntity entity, CancellationToken ct = default);

    // LIMIT_ATOMIC: все мутации счётчика ниже — одна атомарная UPDATE на реляционном провайдере
    // (Postgres), поэтому они безопасны для параллельных воркеров и нескольких реплик бэкенда.
    // Нереляционный путь (InMemory в тестах) не умеет ExecuteUpdate и повторяет ту же семантику
    // в процессе — только для тестов; боевой путь всегда SQL.

    /// <summary>
    /// LIMIT_ATOMIC: rotates every usage window whose reset timestamp has passed, in one UPDATE.
    /// The guard is the window's own timestamp, so a lazy reset can never overwrite a charge that
    /// already landed in the new window (the old read-modify-write did exactly that).
    /// </summary>
    Task ResetExpiredWindowsAsync(
        Guid userId,
        DateTime now,
        DateTime flashResetAt,
        DateTime proResetAt,
        DateTime agentResetAt,
        DateTime agentDailyResetAt,
        DateTime coworkResetAt,
        CancellationToken ct = default);

    /// <summary>
    /// LIMIT_ATOMIC: charges one request to a pool. Increment and lazy window rotation happen in
    /// the same statement. <paramref name="limit"/> &gt; 0 guards the charge
    /// (<c>WHERE used &lt; limit</c>), so parallel charges can never push the counter over the tier
    /// limit; <paramref name="limit"/> &lt;= 0 means "no request limit" (admin/legacy Cowork).
    /// Returns false when the charge was refused by the limit.
    /// </summary>
    Task<bool> TryChargeRequestAsync(
        Guid userId,
        UsageRequestPool pool,
        int limit,
        DateTime now,
        DateTime newWindowResetAt,
        CancellationToken ct = default);

    /// <summary>
    /// LIMIT_ATOMIC: charges agent/cowork tokens split between the tier window and the purchased
    /// pool. <paramref name="expected"/> is the snapshot the split was computed from; the UPDATE
    /// applies only while the row still carries those values and its windows are still open
    /// (optimistic concurrency). A concurrent charge makes it a no-op, the caller re-reads and
    /// recomputes the split — so the budget can never be overrun and no usage is lost.
    /// </summary>
    Task<bool> TryChargeTokenPoolAsync(
        Guid userId,
        UsageTokenPool pool,
        UserUsageCounterEntity expected,
        long toTier,
        long toTopUp,
        long cachedTokens,
        DateTime now,
        CancellationToken ct = default);

    /// <summary>LIMIT_RESET: clears every pool and reopens all windows in one atomic UPDATE.</summary>
    Task ResetAllCountersAsync(
        Guid userId,
        DateTime now,
        DateTime flashResetAt,
        DateTime proResetAt,
        DateTime agentResetAt,
        DateTime agentDailyResetAt,
        DateTime coworkResetAt,
        CancellationToken ct = default);
}
