using ConexyAI.DbContext;
using ConexyAI.Entity;
using ConexyAI.Model;
using ConexyAI.Service.Auth;
using Microsoft.EntityFrameworkCore;

namespace ConexyAI.Repository;

// GITHUB_OAUTH: добавлено 2026-09-19
public class UserRepository : IUserRepository
{
    private readonly DbConexy _context;
    // TOKEN_REVOCATION: добавлено 2026-09-24 — любая запись/удаление пользователя сбрасывает его
    // запись в кэше проверки токена, чтобы логаут/разжалование/удаление действовали сразу.
    private readonly IUserAuthStateCache? _authStateCache;
    private readonly ConexyAI.Hub.ConexyHubConnections? _hubConnections;

    public UserRepository(DbConexy context, IUserAuthStateCache? authStateCache = null,
        ConexyAI.Hub.ConexyHubConnections? hubConnections = null)
    {
        _context = context;
        _authStateCache = authStateCache;
        _hubConnections = hubConnections;
    }

    public async Task<User?> GetByGitHubIdAsync(string gitHubId, CancellationToken ct = default)
    {
        return await _context.Users
            .AsNoTracking()
            .FirstOrDefaultAsync(u => u.GitHubId == gitHubId, ct);
    }

    // EMAIL_AUTH: добавлено 2026-09-19
    public async Task<User?> GetByEmailAsync(string email, CancellationToken ct = default)
    {
        return await _context.Users
            .AsNoTracking()
            .FirstOrDefaultAsync(u => u.Email == email, ct);
    }

    public async Task<User?> GetByIdAsync(Guid id, CancellationToken ct = default)
    {
        return await _context.Users
            .AsNoTracking()
            .FirstOrDefaultAsync(u => u.Id == id, ct);
    }

    public async Task AddAsync(User user, CancellationToken ct = default)
    {
        await _context.Users.AddAsync(user, ct);
        await _context.SaveChangesAsync(ct);
    }

    public async Task UpdateAsync(User user, CancellationToken ct = default)
    {
        var local = _context.Users.Local.FirstOrDefault(e => e.Id == user.Id);
        // HUB_REVOKE_ADMIN: прежнее значение читаем ДО SetValues: иначе трекнутая копия уже содержит
        // новый IsAdmin, adminChanged всегда false и снятие прав не отзывает живое соединение.
        var previousAdmin = local?.IsAdmin
            ?? await _context.Users.AsNoTracking().Where(u => u.Id == user.Id).Select(u => (bool?)u.IsAdmin).FirstOrDefaultAsync(ct);
        var entry = local != null ? _context.Entry(local) : _context.Users.Update(user);
        if (local != null)
        {
            entry.CurrentValues.SetValues(user);
        }

        // TOKEN_REVOCATION: добавлено 2026-09-24 — обычное обновление (логин, смена тарифа, make-admin)
        // пишет строку целиком из копии, прочитанной раньше. Если между чтением и записью случился
        // логаут, старая копия вернула бы прежний TokenVersion и «оживила» отозванные токены.
        // Поэтому версия меняется только атомарным BumpTokenVersionAsync.
        entry.Property(u => u.TokenVersion).IsModified = false;
        // Signup evidence records the original affirmative statement and is never rewritten by login,
        // admin updates or the subsequent verification of a previously registered email.
        entry.Property(u => u.AgeAttestedAt).IsModified = false;
        entry.Property(u => u.AgeAttestationVersion).IsModified = false;

        var adminChanged = previousAdmin != user.IsAdmin;
        await _context.SaveChangesAsync(ct);
        _authStateCache?.Invalidate(user.Id);
        if (adminChanged)
            _hubConnections?.RevokeUser(user.Id);
    }

    public async Task EnsureExistsAsync(Guid userId, CancellationToken ct = default)
    {
        if (await _context.Users.AnyAsync(u => u.Id == userId, ct))
            return;

        _context.Users.Add(new User { Id = userId });
        await _context.SaveChangesAsync(ct);
    }

    // ADMIN_PANEL: добавлено 2026-09-19
    public async Task<(IReadOnlyList<User> Items, int TotalCount)> GetUsersPaginatedAsync(
        int page, int pageSize, CancellationToken ct = default)
    {
        var query = _context.Users.AsNoTracking();
        var total = await query.CountAsync(ct);
        var items = await query
            .OrderBy(u => u.CreatedAt)
            .Skip((page - 1) * pageSize)
            .Take(pageSize)
            .ToListAsync(ct);
        return (items, total);
    }

    // ADMIN_ALERTS: добавлено 2026-11-09
    public async Task<IReadOnlyList<Guid>> GetAdminUserIdsAsync(CancellationToken ct = default)
    {
        return await _context.Users
            .AsNoTracking()
            .Where(u => u.IsAdmin)
            .Select(u => u.Id)
            .ToListAsync(ct);
    }

    public async Task DeleteAsync(Guid id, CancellationToken ct = default)
    {
        var user = await _context.Users.FirstOrDefaultAsync(u => u.Id == id, ct);
        if (user is null)
            return;

        _context.Users.Remove(user);
        await _context.SaveChangesAsync(ct);
        _authStateCache?.Invalidate(id);
        _hubConnections?.RevokeUser(id);
    }

    // TOKEN_REVOCATION: добавлено 2026-09-24 (ревью M19)
    public async Task<UserAuthState?> GetAuthStateAsync(Guid userId, CancellationToken ct = default)
    {
        return await _context.Users
            .AsNoTracking()
            .Where(u => u.Id == userId)
            .Select(u => new UserAuthState(u.TokenVersion, u.IsAdmin))
            .FirstOrDefaultAsync(ct);
    }

    // TOKEN_REVOCATION: добавлено 2026-09-24 (ревью M19)
    public async Task<bool> BumpTokenVersionAsync(Guid userId, CancellationToken ct = default)
    {
        bool found;
        if (_context.Database.IsRelational())
        {
            await using var tx = await _context.Database.BeginTransactionAsync(ct);
            // Один UPDATE ... SET "TokenVersion" = "TokenVersion" + 1: без гонки чтение-запись.
            var rows = await _context.Users
                .Where(u => u.Id == userId)
                .ExecuteUpdateAsync(s => s.SetProperty(u => u.TokenVersion, u => u.TokenVersion + 1), ct);
            found = rows > 0;
            if (found)
            {
                // Global revocation also unlinks notifications from the logged-out devices.
                await _context.MobilePushTokens.Where(t => t.UserId == userId).ExecuteDeleteAsync(ct);
                await tx.CommitAsync(ct);
            }
        }
        else
        {
            // Нерелейционный провайдер (InMemory в тестах) не умеет ExecuteUpdate.
            var local = _context.Users.Local.FirstOrDefault(u => u.Id == userId);
            if (local != null)
                await _context.Entry(local).ReloadAsync(ct);

            var user = local ?? await _context.Users.FirstOrDefaultAsync(u => u.Id == userId, ct);
            found = user is not null && _context.Entry(user).State != EntityState.Detached;
            if (found)
            {
                user!.TokenVersion++;
                _context.MobilePushTokens.RemoveRange(
                    await _context.MobilePushTokens.Where(t => t.UserId == userId).ToListAsync(ct));
                await _context.SaveChangesAsync(ct);
            }
        }

        _authStateCache?.Invalidate(userId);
        _hubConnections?.RevokeUser(userId);
        return found;
    }

    // ============================================================================================
    // SEC_PAYMENT_ATOMIC / SEC_RESET_ATOMIC: добавлено 2026-12-05. Атомарные мутации строки
    // пользователя. Раньше сервисы (PaymentService, SubscriptionService) читали пользователя,
    // считали новые значения в памяти и записывали строку целиком. Два параллельных запроса —
    // два разных платежа или два сброса лимитов — брали одну и ту же копию, и последняя запись
    // затирала предыдущую: оплаченный срок/токены терялись, одноразовый сброс тратился дважды.
    // Теперь каждая мутация — один UPDATE, а «проигравший» видит 0 затронутых строк.
    // ============================================================================================

    // LIMIT_RESET: гасим право на сброс ДО сброса счётчиков, одним условным UPDATE.
    public async Task<bool> TryConsumeLimitResetAsync(
        Guid userId, bool isAdmin, DateTime now, CancellationToken ct = default)
    {
        bool consumed;
        if (_context.Database.IsRelational())
        {
            if (isAdmin)
            {
                // У админа флага оплаты нет: право возобновляется раз в месяц, проверка — в WHERE,
                // поэтому из двух одновременных сбросов проходит только один.
                var cutoff = now.AddMonths(-1);
                var rows = await _context.Users
                    .Where(u => u.Id == userId && (u.LimitResetUsedAt == null || u.LimitResetUsedAt < cutoff))
                    .ExecuteUpdateAsync(s => s.SetProperty(u => u.LimitResetUsedAt, (DateTime?)now), ct);
                consumed = rows == 1;
            }
            else
            {
                // Pro+ получает сброс по оплате: ровно один UPDATE превращает флаг true -> false.
                // Флаг в WHERE — это и есть защита от гонки: второй запрос уже не найдёт строку.
                var rows = await _context.Users
                    .Where(u => u.Id == userId && u.LimitResetAvailable)
                    .ExecuteUpdateAsync(s => s
                            .SetProperty(u => u.LimitResetAvailable, false)
                            .SetProperty(u => u.LimitResetUsedAt, (DateTime?)now), ct);
                consumed = rows == 1;
            }

            DetachTracked(userId);
        }
        else
        {
            // Нереляционный провайдер (InMemory в тестах) не умеет ExecuteUpdate — повторяем ту же
            // семантику read-modify-write. Настоящая параллельность проверяется на Postgres.
            var user = await LoadTrackedForUpdateAsync(userId, ct);
            if (user is null)
            {
                consumed = false;
            }
            else if (isAdmin)
            {
                consumed = user.LimitResetUsedAt is null || user.LimitResetUsedAt < now.AddMonths(-1);
                if (consumed)
                {
                    user.LimitResetUsedAt = now;
                    await _context.SaveChangesAsync(ct);
                }
            }
            else
            {
                consumed = user.LimitResetAvailable;
                if (consumed)
                {
                    user.LimitResetAvailable = false;
                    user.LimitResetUsedAt = now;
                    await _context.SaveChangesAsync(ct);
                }
            }
        }

        if (consumed)
            _authStateCache?.Invalidate(userId);
        return consumed;
    }

    // YOOKASSA: продление/повышение оплаченного тарифа — одним UPDATE по текущей строке БД.
    public async Task<bool> ApplyPaidAccessAsync(
        Guid userId, SubscriptionTier purchasedTier, int months, DateTime now, CancellationToken ct = default)
    {
        var grantedMonths = Math.Max(1, months);
        bool applied;
        if (_context.Database.IsRelational())
        {
            // Тариф хранится СТРОКОЙ (HasConversion<string>), поэтому «какой выше» напрямую сравнивать
            // нельзя: разворачиваем текущий тариф в числовой ранг через CASE. Один UPDATE считает и
            // срок, и тариф от АКТУАЛЬНОЙ строки, а не от прочитанной ранее копии:
            //   срок  = GREATEST(COALESCE(SubscriptionExpiresAt, now), now) + months месяцев;
            //   тариф = max(активный текущий, купленный) — активный более высокий не понижаем;
            //   сброс = true для Pro и выше (акция «один сброс за оплату»).
            var purchasedTierName = purchasedTier.ToString();
            var purchasedRank = (int)purchasedTier;
            FormattableString sql = $"""
                UPDATE users
                SET "SubscriptionTier" = CASE
                        WHEN "SubscriptionExpiresAt" IS NOT NULL AND "SubscriptionExpiresAt" > {now} THEN
                            CASE
                                WHEN {purchasedRank} > CASE "SubscriptionTier"
                                        WHEN 'Ultra' THEN 4
                                        WHEN 'Max' THEN 3
                                        WHEN 'ProMax' THEN 3
                                        WHEN 'Pro' THEN 2
                                        WHEN 'Go' THEN 1
                                        WHEN 'Admin' THEN 5
                                        ELSE 0
                                    END
                                    THEN {purchasedTierName}
                                ELSE "SubscriptionTier"
                            END
                        ELSE {purchasedTierName}
                    END,
                    "SubscriptionExpiresAt" = GREATEST(COALESCE("SubscriptionExpiresAt", {now}), {now})
                        + make_interval(months => {grantedMonths}),
                    "LimitResetAvailable" = CASE
                        WHEN {purchasedRank} >= 2 THEN TRUE
                        WHEN "SubscriptionExpiresAt" IS NOT NULL AND "SubscriptionExpiresAt" > {now}
                             AND "SubscriptionTier" IN ('Pro', 'Max', 'ProMax', 'Ultra') THEN TRUE
                        ELSE "LimitResetAvailable"
                    END
                WHERE "Id" = {userId}
                """;
            var rows = await _context.Database.ExecuteSqlInterpolatedAsync(sql, ct);
            applied = rows == 1;
            DetachTracked(userId);
        }
        else
        {
            // InMemory-путь (тесты): та же семантика, что и в SQL выше.
            var user = await LoadTrackedForUpdateAsync(userId, ct);
            if (user is null)
            {
                applied = false;
            }
            else
            {
                var activeExisting = user.SubscriptionExpiresAt is { } expires && expires > now
                    ? user.SubscriptionTier
                    : SubscriptionTier.Free;
                var granted = (int)activeExisting > (int)purchasedTier ? activeExisting : purchasedTier;
                var from = user.SubscriptionExpiresAt is { } current && current > now ? current : now;
                user.SubscriptionTier = granted;
                user.SubscriptionExpiresAt = from.AddMonths(grantedMonths);
                if (granted is SubscriptionTier.Pro or SubscriptionTier.Max or SubscriptionTier.Ultra)
                    user.LimitResetAvailable = true;
                await _context.SaveChangesAsync(ct);
                applied = true;
            }
        }

        if (applied)
            _authStateCache?.Invalidate(userId);
        return applied;
    }

    // TOKEN_TOPUP: докупка токенов — инкремент в самой БД (иначе второе пополнение затирало первое).
    public async Task<bool> AddTokenTopUpAsync(
        Guid userId, bool isCoworkPool, long amount, CancellationToken ct = default)
    {
        if (amount <= 0)
            throw new ArgumentOutOfRangeException(nameof(amount), "Сумма пополнения должна быть положительной.");

        bool applied;
        if (_context.Database.IsRelational())
        {
            var rows = isCoworkPool
                ? await _context.Users
                    .Where(u => u.Id == userId)
                    .ExecuteUpdateAsync(
                        s => s.SetProperty(u => u.CoworkTokenTopUp, u => u.CoworkTokenTopUp + amount), ct)
                : await _context.Users
                    .Where(u => u.Id == userId)
                    .ExecuteUpdateAsync(
                        s => s.SetProperty(u => u.CoderTokenTopUp, u => u.CoderTokenTopUp + amount), ct);
            applied = rows == 1;
            DetachTracked(userId);
        }
        else
        {
            var user = await LoadTrackedForUpdateAsync(userId, ct);
            if (user is null)
            {
                applied = false;
            }
            else
            {
                if (isCoworkPool)
                    user.CoworkTokenTopUp += amount;
                else
                    user.CoderTokenTopUp += amount;
                await _context.SaveChangesAsync(ct);
                applied = true;
            }
        }

        if (applied)
            _authStateCache?.Invalidate(userId);
        return applied;
    }

    /// <summary>
    /// Загружает строку пользователя для изменения на нереляционном провайдере и перечитывает её,
    /// если EF уже отслеживает копию: иначе мутация легла бы на устаревший снапшот.
    /// </summary>
    private async Task<User?> LoadTrackedForUpdateAsync(Guid userId, CancellationToken ct)
    {
        var local = _context.Users.Local.FirstOrDefault(u => u.Id == userId);
        if (local is not null)
        {
            var state = _context.Entry(local).State;
            if (state is EntityState.Unchanged or EntityState.Modified)
                await _context.Entry(local).ReloadAsync(ct);
            return local;
        }

        return await _context.Users.FirstOrDefaultAsync(u => u.Id == userId, ct);
    }

    /// <summary>
    /// ExecuteUpdate/ExecuteSql идут мимо ChangeTracker: снимаем устаревшую отслеживаемую копию,
    /// чтобы её нельзя было записать обратно через <see cref="UpdateAsync"/> и откатить атомарную запись.
    /// </summary>
    private void DetachTracked(Guid userId)
    {
        var local = _context.Users.Local.FirstOrDefault(u => u.Id == userId);
        if (local is not null)
            _context.Entry(local).State = EntityState.Detached;
    }
}
