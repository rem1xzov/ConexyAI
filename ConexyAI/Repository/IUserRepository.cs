using ConexyAI.Entity;
using ConexyAI.Model;
using ConexyAI.Service.Auth;

namespace ConexyAI.Repository;

// GITHUB_OAUTH: добавлено 2026-09-19
public interface IUserRepository
{
    Task<User?> GetByGitHubIdAsync(string gitHubId, CancellationToken ct = default);

    // EMAIL_AUTH: добавлено 2026-09-19
    Task<User?> GetByEmailAsync(string email, CancellationToken ct = default);
    Task<User?> GetByIdAsync(Guid id, CancellationToken ct = default);

    Task AddAsync(User user, CancellationToken ct = default);
    Task UpdateAsync(User user, CancellationToken ct = default);

    // ADMIN_PANEL: добавлено 2026-09-19
    Task<(IReadOnlyList<User> Items, int TotalCount)> GetUsersPaginatedAsync(int page, int pageSize, CancellationToken ct = default);
    Task DeleteAsync(Guid id, CancellationToken ct = default);

    /// <summary>
    /// Inserts a bare placeholder user for <paramref name="userId"/> if none exists. Used by
    /// the development dev-token endpoint so the new FK constraints remain satisfiable.
    /// </summary>
    Task EnsureExistsAsync(Guid userId, CancellationToken ct = default);

    // TOKEN_REVOCATION: добавлено 2026-09-24 (ревью M19)
    /// <summary>Loads just the fields the per-request token check needs; <c>null</c> when the user is gone.</summary>
    Task<UserAuthState?> GetAuthStateAsync(Guid userId, CancellationToken ct = default);

    /// <summary>
    /// Atomically increments <see cref="User.TokenVersion"/>, revoking every JWT issued to the user
    /// so far. Returns <c>false</c> when the user does not exist.
    /// </summary>
    Task<bool> BumpTokenVersionAsync(Guid userId, CancellationToken ct = default);

    // ADMIN_ALERTS: добавлено 2026-11-09 — получатели уведомлений о платежах и обращениях в поддержку.
    /// <summary>Ids of every user marked as an administrator (<see cref="User.IsAdmin"/>).</summary>
    Task<IReadOnlyList<Guid>> GetAdminUserIdsAsync(CancellationToken ct = default);

    // SEC_RESET_ATOMIC: добавлено 2026-12-05 — раньше решение «можно ли сбросить лимиты» принималось
    // по копии пользователя, прочитанной в памяти, а флаг гасился отдельной записью. Два параллельных
    // запроса оба видели LimitResetAvailable == true и оба тратили один купленный сброс.
    /// <summary>
    /// Атомарно гасит одноразовое право на сброс лимитов. У обычного пользователя право — это флаг
    /// <see cref="User.LimitResetAvailable"/> (гасится ровно одним UPDATE); у админа флага оплаты нет,
    /// право возобновляется раз в месяц и проверяется по <see cref="User.LimitResetUsedAt"/>.
    /// </summary>
    /// <returns><c>true</c> — право было и его погасил этот вызов; <c>false</c> — права уже нет
    /// (или пользователь не найден), значит сбрасывать счётчики нельзя.</returns>
    /// <remarks>
    /// Дефолтная реализация нужна только тестовым фейкам репозитория (они реализуют интерфейс вручную и
    /// не участвуют в выдаче платежей/сбросе лимитов). Продовый <see cref="UserRepository"/> делает это
    /// одним условным UPDATE.
    /// </remarks>
    Task<bool> TryConsumeLimitResetAsync(Guid userId, bool isAdmin, DateTime now, CancellationToken ct = default) =>
        throw new NotSupportedException("TryConsumeLimitResetAsync требует реального репозитория.");

    // SEC_PAYMENT_ATOMIC: добавлено 2026-12-05 — раньше выдача тарифа читала пользователя, считала
    // новый тариф/срок в памяти и записывала строку целиком. Два разных платежа одного пользователя
    // читали одну и ту же копию, и второй UPDATE затирал первый — оплаченный срок терялся.
    /// <summary>
    /// Применяет оплаченный тариф к ТЕКУЩЕЙ строке пользователя одним UPDATE: срок продлевается от
    /// <c>GREATEST(SubscriptionExpiresAt, now)</c> на <paramref name="months"/> месяцев, активный более
    /// высокий тариф покупкой не понижается, а для Pro и выше выставляется одноразовый сброс лимитов.
    /// </summary>
    /// <returns><c>false</c>, если пользователя нет.</returns>
    Task<bool> ApplyPaidAccessAsync(
        Guid userId, SubscriptionTier purchasedTier, int months, DateTime now, CancellationToken ct = default) =>
        throw new NotSupportedException("ApplyPaidAccessAsync требует реального репозитория.");

    // SEC_PAYMENT_ATOMIC / TOKEN_TOPUP: пополнение пула — инкремент в самой БД, иначе два параллельных
    // платежа читали одно значение и один из них терялся.
    /// <summary>
    /// Атомарно добавляет <paramref name="amount"/> купленных токенов в пул Cowork или Coder.
    /// </summary>
    /// <returns><c>false</c>, если пользователя нет.</returns>
    Task<bool> AddTokenTopUpAsync(Guid userId, bool isCoworkPool, long amount, CancellationToken ct = default) =>
        throw new NotSupportedException("AddTokenTopUpAsync требует реального репозитория.");
}
