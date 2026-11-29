using ConexyAI.Configuration;
using ConexyAI.Contract;
using ConexyAI.Entity;
using ConexyAI.Model;
using ConexyAI.Repository;
using Microsoft.Extensions.Options;

namespace ConexyAI.Service;

// SUBSCRIPTION_TIERS: добавлено 2026-09-17
/// <summary>
/// Per-user subscription limits and usage tracking. Windows reset lazily on first access
/// after their reset timestamp; flash/pro counters count requests, the agent counter
/// accumulates DeepSeek <c>usage.total_tokens</c>.
/// </summary>
public interface ISubscriptionService
{
    Task<SubscriptionUsageDto> GetUsageAsync(Guid userId, CancellationToken ct = default);
    Task<UsageDecision> CheckBeforeRunAsync(Guid userId, ConexyModelType modelType, CancellationToken ct = default);
    Task RecordRequestAsync(Guid userId, ConexyModelType modelType, CancellationToken ct = default);

    // COWORK_BUDGET: с 2026-09-26 у Coder и Cowork разные бюджеты, поэтому тип модели обязателен:
    // без него токены Cowork уходили бы в пул агента-кодера.
    // PRICED_BILLING: с 2026-10-06 принимает разбивку хода (кэш/без кэша/выход) и возвращает
    // фактически начисленную (взвешенную) сумму — её же накапливает токен-брейкер в раннере.
    Task<long> RecordAgentTokensAsync(Guid userId, ConexyModelType modelType, LlmTokenUsage usage, CancellationToken ct = default);

    // LIMIT_RESET: акция сброса всех лимитов — раз в месяц для Pro и выше.
    Task<SubscriptionUsageDto> ResetLimitsAsync(Guid userId, CancellationToken ct = default);
}

public class SubscriptionService : ISubscriptionService
{
    // COWORK_BUDGET: имена лимитов уезжают клиенту в теле 429 (`limit`) и решают, что показать:
    // «режим не входит в тариф» или «бюджет на этот период израсходован».
    private const string CoworkPlanLimit = "cowork_plan";
    private const string CoworkBudgetLimit = "cowork";
    // DAILY_CAP: отдельный код причины, чтобы UI объяснил «дневной потолок», а не «купи тариф».
    private const string AgentDailyLimit = "agent_daily";

    // LIMIT_ATOMIC: сколько раз пересчитывать сплит «тариф/докупа», если параллельный ход успел
    // изменить счётчик между чтением и атомарной записью. Практически хватает 1–2 повторов.
    private const int ChargeRetries = 64;

    private readonly IUsageRepository _repository;
    // ADMIN_UNLIMITED: добавлено 2026-09-19
    private readonly IUserRepository _userRepository;
    private readonly IOptions<SubscriptionLimitsOptions> _options;

    // LIMIT_ATOMIC: изменено 2026-11-29 — процессный лок вокруг счётчика убран. Воркер запускает
    // ходы ПАРАЛЛЕЛЬНО (ConexyBackgroundWorker: SemaphoreSlim + Task.Run), а воркеров/реплик может
    // быть несколько, поэтому «сериализация в одном процессе» не спасала: два одновременных хода
    // одного пользователя читали одну строку UserUsageCounter и затирали апдейт друг друга.
    // Теперь каждая мутация — атомарная UPDATE с условием в WHERE (см. UsageRepository):
    // инкремент запросов не переливается за лимит, токены не теряются, окна сбрасываются в той же
    // инструкции. Статический словарь семафоров (не чистился и не работал между репликами) удалён.

    public SubscriptionService(IUsageRepository repository, IUserRepository userRepository, IOptions<SubscriptionLimitsOptions> options)
    {
        _repository = repository;
        _userRepository = userRepository;
        _options = options;
    }

    public async Task<SubscriptionUsageDto> GetUsageAsync(Guid userId, CancellationToken ct = default)
    {
        // ADMIN_UNLIMITED: изменено 2026-10-01 — админам по-прежнему ничего не ограничивает, но теперь
        // ИХ расход тоже считается, чтобы тот же кружок был осмысленным (раньше отдавался синтетический
        // ноль без записи в БД). Лимиты при этом отдаются как «бесконечные».
        var user = await _userRepository.GetByIdAsync(userId, ct);
        var counter = await GetOrCreateAsync(userId, user, ct);

        if (user?.IsAdmin == true)
            return AdminUsage(counter, user);

        var limits = GetTierLimits(counter.Tier);
        return new SubscriptionUsageDto(
            counter.Tier.ToString(),
            counter.FlashRequestsUsed, limits.FlashRequestsPerWindow, counter.FlashWindowResetAt,
            counter.ProRequestsUsed, limits.ProRequestsPerWindow, counter.ProWindowResetAt,
            // TOKEN_TOPUP: «использовано» = расход по тарифу (окно) + расход купленного (бессрочно).
            counter.AgentTokensUsed + counter.CoderTopUpUsed, AgentBudget(limits, user), counter.AgentWindowResetAt,
            // COWORK_REQUESTS: у Cowork теперь лимит запросов, а не токенов; 0 — режим не входит в тариф.
            counter.CoworkRequestsUsed, limits.CoworkRequestsPerWindow, counter.CoworkWindowResetAt,
            // CACHE_STATS: сырой объём из кэша + процент скидки — только для показа.
            counter.CoderCachedTokens, counter.CoworkCachedTokens, CacheHitDiscountPercent(),
            // LIMIT_RESET: акция сброса доступна только активному Pro+ и пока не израсходована.
            user.LimitResetAvailable && IsProOrHigher(counter.Tier));
    }

    // CACHE_STATS: процент скидки на кэш-хит, выведенный из веса цены (0.02 → 98%).
    private int CacheHitDiscountPercent() =>
        (int)Math.Round((1 - _options.Value.CacheHitTokenWeight) * 100);

    // LIMIT_RESET: акция только для Pro и выше (Go и Free — нет).
    private static bool IsProOrHigher(SubscriptionTier tier) =>
        tier is SubscriptionTier.Pro or SubscriptionTier.ProMax or SubscriptionTier.Ultra;

    // LIMIT_RESET: у админа сброс тоже есть, но «возобновляется» раз в месяц, а не по оплате —
    // админский тариф не покупается, поэтому флаг оплаты к нему неприменим.
    private static bool AdminResetAvailable(User user, DateTime now) =>
        user.LimitResetUsedAt is null || user.LimitResetUsedAt < now.AddMonths(-1);

    // LIMIT_RESET: добавлено 2026-10-07 — сброс всех лимитов за текущий период.
    public async Task<SubscriptionUsageDto> ResetLimitsAsync(Guid userId, CancellationToken ct = default)
    {
        // LIMIT_ATOMIC: сброс — одна атомарная UPDATE, которая обнуляет все пулы строки разом,
        // поэтому сериализовать его с начислениями процессным локом больше не нужно: начисление,
        // пришедшее до сброса, сбрасывается вместе со старым расходом, а после — остаётся в новом окне.
        var user = await _userRepository.GetByIdAsync(userId, ct);
        if (user is null)
            throw new AuthException("user_not_found", "Пользователь не найден.", 404);

        var counter = await GetOrCreateAsync(userId, user, ct);
        var now = DateTime.UtcNow;
        // LIMIT_RESET: у Pro+ сброс даётся оплатой (user.LimitResetAvailable), у админа — раз в месяц.
        var canReset = user.IsAdmin
            ? AdminResetAvailable(user, now)
            : IsProOrHigher(counter.Tier) && user.LimitResetAvailable;
        if (!canReset)
            throw new AuthException("reset_unavailable", "Сброс лимитов недоступен.", 409);

        var limits = GetTierLimits(counter.Tier);
        await _repository.ResetAllCountersAsync(userId, now,
            now.AddDays(limits.FlashWindowDays),
            now.AddDays(limits.ProWindowDays),
            now.AddDays(limits.AgentWindowDays),
            now.AddDays(1),
            now.AddDays(limits.CoworkWindowDays), ct);

        // Купленный сброс — одноразовый: гасим и запоминаем время. У админа флага оплаты нет —
        // запоминаем только время, чтобы следующий сброс был доступен через месяц.
        if (!user.IsAdmin)
            user.LimitResetAvailable = false;
        user.LimitResetUsedAt = now;
        await _userRepository.UpdateAsync(user, ct);

        return await GetUsageAsync(userId, ct);
    }

    public async Task<UsageDecision> CheckBeforeRunAsync(Guid userId, ConexyModelType modelType, CancellationToken ct = default)
    {
        // ADMIN_UNLIMITED: добавлено 2026-09-19 — admins bypass every limit and never read or
        // increment the UserUsageCounter.
        var user = await _userRepository.GetByIdAsync(userId, ct);
        if (user?.IsAdmin == true)
            return new UsageDecision(UsageDecisionKind.Allowed);

        var counter = await GetOrCreateAsync(userId, user, ct);
        var limits = GetTierLimits(counter.Tier);
        // TOKEN_TOPUP: докупленные токены расширяют лимит пула (см. AgentBudget/CoworkBudget), а
        // «использовано» включает расход и тарифа (окно), и купленного (бессрочно).
        var agentBudget = AgentBudget(limits, user);
        var agentUsed = counter.AgentTokensUsed + counter.CoderTopUpUsed;

        switch (modelType)
        {
            case ConexyModelType.ConexyV1Flash:
                if (counter.FlashRequestsUsed >= limits.FlashRequestsPerWindow)
                    return new UsageDecision(UsageDecisionKind.LimitExceeded, "flash", counter.FlashWindowResetAt);
                return new UsageDecision(UsageDecisionKind.Allowed);

            case ConexyModelType.ConexyV1Pro:
                if (counter.ProRequestsUsed >= limits.ProRequestsPerWindow)
                {
                    // Transparent fallback to flash if the flash budget still has room.
                    if (counter.FlashRequestsUsed < limits.FlashRequestsPerWindow)
                        return new UsageDecision(UsageDecisionKind.FallbackToFlash);
                    return new UsageDecision(UsageDecisionKind.LimitExceeded, "pro", counter.ProWindowResetAt);
                }
                return new UsageDecision(UsageDecisionKind.Allowed);

            // COWORK_MODE / COWORK_BUDGET: изменено 2026-09-26 — Cowork вынесен в свой пул токенов и
            // доступен только на платных тарифах. Раньше он шёл по бюджету агента и не был ограничен
            // по тарифу вообще: на Free режим просто работал.
            // TOKEN_TOPUP: изменено 2026-10-06 — если куплены Cowork-токены, режим открыт и на Free.
            // «Не входит в тариф» — только когда купленного вообще не было; если покупали и израсходовали,
            // открывается уже бюджетная причина, чтобы пользователь увидел «докупи», а не «возьми тариф».
            case ConexyModelType.ConexyCowork:
                var coworkTopUpLeft = (user?.CoworkTokenTopUp ?? 0L) - counter.CoworkTopUpUsed;
                if (!limits.CoworkEnabled)
                {
                    // Legacy: токены Cowork, купленные до перехода на запросы, продолжают открывать режим.
                    if (coworkTopUpLeft > 0)
                        return new UsageDecision(UsageDecisionKind.Allowed);
                    return new UsageDecision(UsageDecisionKind.LimitExceeded, CoworkPlanLimit, DateTime.UtcNow);
                }
                if (limits.CoworkRequestsPerWindow > 0
                    && counter.CoworkRequestsUsed >= limits.CoworkRequestsPerWindow)
                    return new UsageDecision(UsageDecisionKind.LimitExceeded, CoworkBudgetLimit, counter.CoworkWindowResetAt);
                return new UsageDecision(UsageDecisionKind.Allowed);

            case ConexyModelType.ConexyCoder:
                if (agentUsed >= agentBudget)
                    return new UsageDecision(UsageDecisionKind.LimitExceeded, "agent", counter.AgentWindowResetAt);
                // DAILY_CAP: недельный бюджет ещё есть, но на сегодня уже всё. Купленные токены
                // дневной потолок не держат — за них человек заплатил отдельно.
                var topUpLeft = (user?.CoderTokenTopUp ?? 0L) - counter.CoderTopUpUsed;
                if (limits.AgentDailyTokenBudget > 0 && counter.AgentTokensToday >= limits.AgentDailyTokenBudget
                    && topUpLeft <= 0)
                    return new UsageDecision(UsageDecisionKind.LimitExceeded, AgentDailyLimit, counter.AgentDailyResetAt);
                return new UsageDecision(UsageDecisionKind.Allowed);

            default:
                return new UsageDecision(UsageDecisionKind.Allowed);
        }
    }

    public async Task RecordRequestAsync(Guid userId, ConexyModelType modelType, CancellationToken ct = default)
    {
        // LIMIT_ATOMIC: инкремент уходит одной атомарной UPDATE вместе с ленивым поворотом окна, а
        // лимит проверяется в её WHERE (UsageRepository.TryChargeRequestAsync). Процессный лок больше
        // не нужен: параллельные ходы одного пользователя и другие реплики бэкенда не теряют и не
        // «переливают» счётчик за лимит. Отказ по лимиту здесь молчаливый — решение 429/limit-name
        // по-прежнему принимает CheckBeforeRunAsync (её форма и коды не изменились).
        // ADMIN_UNLIMITED: изменено 2026-10-01 — расход админа теперь учитывается (для кружка),
        // но ни на что не влияет: CheckBeforeRunAsync для админа всегда разрешает запуск.
        var user = await _userRepository.GetByIdAsync(userId, ct);
        var counter = await GetOrCreateAsync(userId, user, ct);

        var now = DateTime.UtcNow;
        var limits = GetTierLimits(counter.Tier);
        // ADMIN_UNLIMITED: 0 = «лимита нет», так админ пишет расход, но никогда не упирается в него.
        var unlimited = user?.IsAdmin == true;

        UsageRequestPool pool;
        int limit;
        DateTime newWindowResetAt;
        switch (modelType)
        {
            case ConexyModelType.ConexyV1Pro:
                pool = UsageRequestPool.Pro;
                limit = unlimited ? 0 : limits.ProRequestsPerWindow;
                newWindowResetAt = now.AddDays(limits.ProWindowDays);
                break;

            case ConexyModelType.ConexyV1Flash:
                pool = UsageRequestPool.Flash;
                limit = unlimited ? 0 : limits.FlashRequestsPerWindow;
                newWindowResetAt = now.AddDays(limits.FlashWindowDays);
                break;

            case ConexyModelType.ConexyCowork:
                pool = UsageRequestPool.Cowork;
                // COWORK_REQUESTS: лимит запросов действует только когда он задан и режим идёт по
                // тарифу. Legacy-путь (купленные токены при CoworkEnabled=false) лимита запросов не
                // имеет — счётчик там только для показа, поэтому инкремент без guard'а, как раньше.
                limit = unlimited || !limits.CoworkEnabled ? 0 : limits.CoworkRequestsPerWindow;
                newWindowResetAt = now.AddDays(limits.CoworkWindowDays);
                break;

            default:
                // Coder и прочие агентские модели считаются токенами (RecordAgentTokensAsync), не
                // запросами. Строку счётчика всё равно надо было создать/освежить — это уже сделал
                // GetOrCreateAsync выше; отдельной записи, как у старого UpsertAsync, не требуется.
                return;
        }

        await _repository.TryChargeRequestAsync(userId, pool, limit, now, newWindowResetAt, ct);
    }

    public async Task<long> RecordAgentTokensAsync(Guid userId, ConexyModelType modelType, LlmTokenUsage usage, CancellationToken ct = default)
    {
        // PRICED_BILLING: в бюджет идёт взвешенная сумма, а не сырой total_tokens: у DeepSeek кэш-хит
        // стоит ~2% от обычного входа, а выход ~4× — без веса пользователь платил бы за кэшированное
        // как за новое (85% его «расхода» — именно кэш-хиты).
        var billed = BilledTokens(usage);
        if (billed <= 0) return 0;

        // ADMIN_UNLIMITED: изменено 2026-10-01 — расход админа учитывается, но не блокирует.
        var user = await _userRepository.GetByIdAsync(userId, ct);
        var counter = await GetOrCreateAsync(userId, user, ct);
        var limits = GetTierLimits(counter.Tier);
        // ADMIN_COUNT_FIX: у админа окна берутся у Ultra, и Split переставал начислять расход, как только счётчик
        // достигал бюджета Ultra (5.5M): «использовано» навсегда застревало. Админу пишем расход целиком,
        // без потолка: его лимиты всё равно не проверяются (CheckBeforeRunAsync).
        var unlimited = user?.IsAdmin == true;
        var pool = modelType == ConexyModelType.ConexyCowork ? UsageTokenPool.Cowork : UsageTokenPool.Agent;

        // LIMIT_ATOMIC: сплит «тариф/докупа» считается по снапшоту счётчика, но запись — одна атомарная
        // UPDATE с оптимистичной проверкой снапшота в WHERE. Параллельный ход, успевший записать
        // расход, делает UPDATE no-op (0 строк) — перечитываем счётчик и пересчитываем сплит. Поэтому
        // бюджет не переполняется, купленное не тратится дважды и расход не теряется; процессный
        // лок (не работавший между репликами) для этого больше не нужен.
        for (var attempt = 0; ; attempt++)
        {
            // TOKEN_TOPUP: billed сначала закрывает бюджет тарифа (окно), а его перелив — купленные
            // токены (бессрочные). Так купленное действительно расходуется один раз, а не
            // возобновляется каждую неделю.
            long toTier;
            long toTopUp;
            if (pool == UsageTokenPool.Cowork)
            {
                // COWORK_REQUESTS: лимит теперь по запросам, поэтому токены Cowork считаем только
                // для показа (кэш и сырой расход) — на доступ они больше не влияют.
                if (unlimited)
                {
                    toTier = billed;
                    toTopUp = 0L;
                }
                else
                {
                    (toTier, toTopUp) = Split(billed, limits.CoworkTokenBudget, counter.CoworkTokensUsed,
                        user?.CoworkTokenTopUp ?? 0L, counter.CoworkTopUpUsed);
                }
            }
            else
            {
                if (unlimited)
                {
                    toTier = billed;
                    toTopUp = 0L;
                }
                else
                {
                    (toTier, toTopUp) = Split(billed, limits.AgentTokenBudget, counter.AgentTokensUsed,
                        user?.CoderTokenTopUp ?? 0L, counter.CoderTopUpUsed);
                }
            }

            if (await _repository.TryChargeTokenPoolAsync(userId, pool, counter, toTier, toTopUp, usage.CachedInput, DateTime.UtcNow, ct))
                break;

            if (attempt >= ChargeRetries)
                throw new InvalidOperationException("usage counter did not settle under concurrent charges");

            counter = await GetOrCreateAsync(userId, user, ct);
        }

        // Токен-брейкеру отдаём ПОЛНую взвешенную сумму: он сторожит перерасход внутри прогона
        // и должен видеть реальный расход даже когда обе части лимита уже закрыты.
        return billed;
    }

    // TOKEN_TOPUP: добавлено 2026-10-06
    /// <summary>
    /// Делит начисленное между бюджетом тарифа и купленным пулом: сначала тарифное окно, остаток — в
    /// купленное (но не больше, чем его осталось). Оба пула закрыты — лишнее никуда не пишется (вал
    /// уже заблокирует следующий запуск).
    /// </summary>
    private static (long ToTier, long ToTopUp) Split(long billed, long tierBudget, long tierUsed, long topUpPurchased, long topUpUsed)
    {
        var tierRoom = Math.Max(0L, tierBudget - tierUsed);
        var toTier = Math.Min(billed, tierRoom);
        var overflow = billed - toTier;
        var topUpRoom = Math.Max(0L, topUpPurchased - topUpUsed);
        var toTopUp = Math.Min(overflow, topUpRoom);
        return (toTier, toTopUp);
    }

    // PRICED_BILLING: добавлено 2026-10-06
    /// <summary>
    /// Переводит разбивку хода в «эквивалент входного токена без кэша» с учётом реальных цен
    /// (см. SubscriptionLimitsOptions.CacheHitTokenWeight / OutputTokenWeight). Округление вверх —
    /// чтобы мелкие ходы не обнулялись.
    /// </summary>
    private long BilledTokens(LlmTokenUsage usage)
    {
        var weights = _options.Value;
        var billed = usage.UncachedInput
            + usage.CachedInput * weights.CacheHitTokenWeight
            + usage.Output * weights.OutputTokenWeight;
        return billed <= 0 ? 0 : (long)Math.Ceiling(billed);
    }

    private async Task<UserUsageCounterEntity> GetOrCreateAsync(Guid userId, User? user, CancellationToken ct)
    {
        // TIER_SYNC: тариф счётчика следует за тарифом пользователя. Раньше счётчик создавался
        // бесплатным и таким же оставался навсегда: оплаченный тариф не применялся вообще, а с
        // появлением платного Cowork это заперло бы режим и у тех, кто за него заплатил.
        // YOOKASSA: тариф берём с учётом срока оплаты — просроченный платный тариф равен Free.
        var now = DateTime.UtcNow;
        var tier = EffectiveTier(user, now);

        var counter = await _repository.GetAsync(userId, ct);

        if (counter is not null && counter.Tier != tier)
        {
            // Смена тарифа: счётчики обнуляем и окна открываем заново — лимиты нового тарифа должны
            // быть доступны сразу, а не после остатка чужого периода. Событие редкое и приходит из
            // оплаты/истечения подписки; для начислений это не горячий путь, поэтому здесь остаётся
            // запись всей строки (атомарные начисления уже могли её опередить — их расход сбрасывается
            // вместе с расходом старого тарифа, как и раньше).
            var limits = GetTierLimits(tier);
            counter.Tier = tier;
            counter.FlashRequestsUsed = 0;
            counter.ProRequestsUsed = 0;
            counter.CoworkRequestsUsed = 0;
            counter.AgentTokensUsed = 0;
            counter.AgentTokensToday = 0;
            counter.CoworkTokensUsed = 0;
            // CACHE_STATS: показный объём из кэша тоже начинается заново.
            counter.CoderCachedTokens = 0;
            counter.CoworkCachedTokens = 0;
            counter.FlashWindowResetAt = now.AddDays(limits.FlashWindowDays);
            counter.ProWindowResetAt = now.AddDays(limits.ProWindowDays);
            counter.AgentWindowResetAt = now.AddDays(limits.AgentWindowDays);
            counter.AgentDailyResetAt = now.AddDays(1);
            counter.CoworkWindowResetAt = now.AddDays(limits.CoworkWindowDays);
            await _repository.UpsertAsync(counter, ct);
            return counter;
        }

        if (counter is null)
        {
            var created = NewCounter(userId, tier, now);
            // LIMIT_ATOMIC: вставка без UPDATE-фолбэка. Если строку успела создать другая реплика,
            // возвращаем её (с уже возможным начислением), а не затираем своей нулевой копией.
            counter = await _repository.TryCreateAsync(created, ct)
                ? created
                : await _repository.GetAsync(userId, ct) ?? created;
            return counter;
        }

        // Lazy window resets — только когда что-то реально истекло. Сброс атомарный (guard по метке
        // самого окна), после него перечитываем строку: параллельный ход мог успеть начислить
        // расход в новое окно, и отдавать вызывающему устаревший снапшот нельзя.
        if (AnyWindowExpired(counter, now))
        {
            var limits = GetTierLimits(counter.Tier);
            await _repository.ResetExpiredWindowsAsync(userId, now,
                now.AddDays(limits.FlashWindowDays),
                now.AddDays(limits.ProWindowDays),
                now.AddDays(limits.AgentWindowDays),
                now.AddDays(1),
                now.AddDays(limits.CoworkWindowDays), ct);
            counter = await _repository.GetAsync(userId, ct) ?? counter;
        }

        return counter;
    }

    /// <summary>Есть ли хотя бы одно окно, метка сброса которого уже прошла.</summary>
    private static bool AnyWindowExpired(UserUsageCounterEntity counter, DateTime now) =>
        now >= counter.FlashWindowResetAt
        || now >= counter.ProWindowResetAt
        || now >= counter.AgentWindowResetAt
        || now >= counter.AgentDailyResetAt
        || now >= counter.CoworkWindowResetAt;

    private UserUsageCounterEntity NewCounter(Guid userId, SubscriptionTier tier, DateTime now)
    {
        // TIER_SYNC: окна сразу считаем по тарифу пользователя, а не по бесплатному — карта
        // «тариф → окна» живёт в конфигурации (GetTierLimits), дублировать её здесь нечем.
        var limits = GetTierLimits(tier);

        return new UserUsageCounterEntity
        {
            UserId = userId,
            Tier = tier,
            FlashRequestsUsed = 0,
            ProRequestsUsed = 0,
            CoworkRequestsUsed = 0,
            AgentTokensUsed = 0,
            AgentTokensToday = 0,
            CoworkTokensUsed = 0,
            FlashWindowResetAt = now.AddDays(limits.FlashWindowDays),
            ProWindowResetAt = now.AddDays(limits.ProWindowDays),
            AgentWindowResetAt = now.AddDays(limits.AgentWindowDays),
            AgentDailyResetAt = now.AddDays(1),
            CoworkWindowResetAt = now.AddDays(limits.CoworkWindowDays)
        };
    }

    // YOOKASSA: добавлено 2026-09-27
    /// <summary>Тариф с учётом срока оплаты: истёкший платный тариф считается Free.</summary>
    /// <remarks>
    /// TIER_DISPLAY: публичный, потому что всё, что показывает тариф пользователю (профиль, админка),
    /// обязано брать его отсюда, а не из сырого <see cref="User.SubscriptionTier"/>: поле в БД после
    /// окончания срока не меняется, и виджет аккаунта продолжал показывать оплаченный тариф.
    /// </remarks>
    public static SubscriptionTier EffectiveTier(User? user, DateTime now)
    {
        if (user is null) return SubscriptionTier.Free;
        if (user.IsAdmin) return SubscriptionTier.Admin;
        if (user.SubscriptionTier == SubscriptionTier.Free) return SubscriptionTier.Free;
        if (user.SubscriptionExpiresAt is { } expires && expires <= now) return SubscriptionTier.Free;
        return user.SubscriptionTier;
    }

    // TOKEN_TOPUP: добавлено 2026-10-06
    /// <summary>
    /// Эффективный лимит пула = бюджет тарифа + разово докупленные токены. Пополнение хранится на
    /// пользователе, поэтому переживает и смену тарифа, и сброс окна (счётчик при этом обнуляется).
    /// </summary>
    private static long AgentBudget(TierLimits limits, User? user) =>
        limits.AgentTokenBudget + (user?.CoderTokenTopUp ?? 0L);

    private TierLimits GetTierLimits(SubscriptionTier tier) => tier switch
    {
        // TIER_GO: добавлено 2026-09-26
        SubscriptionTier.Go => _options.Value.Go,
        SubscriptionTier.Pro => _options.Value.Pro,
        SubscriptionTier.ProMax => _options.Value.ProMax,
        // ANNUAL_ULTRA: добавлено 2026-10-01
        SubscriptionTier.Ultra => _options.Value.Ultra,
        // ADMIN_UNLIMITED: окна админского счётчика берём у Ultra; лимиты всё равно заменяются на ∞.
        SubscriptionTier.Admin => _options.Value.Ultra,
        _ => _options.Value.Free
    };

    // ADMIN_UNLIMITED: изменено 2026-10-01 — расход админа реальный, а лимиты «бесконечные»,
    // поэтому один и тот же кружок работает и у обычного пользователя, и у админа.
    private SubscriptionUsageDto AdminUsage(UserUsageCounterEntity counter, User user) =>
        new("Admin",
            counter.FlashRequestsUsed, long.MaxValue, counter.FlashWindowResetAt,
            counter.ProRequestsUsed, long.MaxValue, counter.ProWindowResetAt,
            counter.AgentTokensUsed, long.MaxValue, counter.AgentWindowResetAt,
            counter.CoworkRequestsUsed, long.MaxValue, counter.CoworkWindowResetAt,
            counter.CoderCachedTokens, counter.CoworkCachedTokens, CacheHitDiscountPercent(),
            // LIMIT_RESET: у админа кнопка сброса есть — как у платных, но возобновляется раз в месяц.
            AdminResetAvailable(user, DateTime.UtcNow));
}
