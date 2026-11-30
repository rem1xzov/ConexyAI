namespace ConexyAI.Contract;

// SUBSCRIPTION_TIERS: добавлено 2026-09-17
/// <summary>Thrown when a user's tier limit is exhausted; the controller maps it to HTTP 429.</summary>
public class LimitExceededException : Exception
{
    public string LimitName { get; }
    public DateTime ResetsAt { get; }

    public LimitExceededException(string limitName, DateTime resetsAt)
        : base("LIMIT_EXCEEDED")
    {
        LimitName = limitName;
        ResetsAt = resetsAt;
    }
}

public enum UsageDecisionKind
{
    Allowed,
    FallbackToFlash,
    LimitExceeded
}

/// <summary>Outcome of the pre-run limit check.</summary>
public record UsageDecision(UsageDecisionKind Kind, string? LimitName = null, DateTime? ResetsAt = null);

// BUDGET_UNITS: добавлено 2026-11-30 — единица измерения бюджетного пула стала явной.
// COWORK_REQUESTS: с 2026-10-27 Cowork ограничен ЗАПРОСАМИ, а Coder — токенами. Пока этой единицы не
// было, потребители вынуждены были угадывать её по имени поля и раннер агента сравнивал остаток
// запросов с расходом токенов: первый же прогон Cowork с >300 токенами получал ложное «лимит токенов
// исчерпан». Любое сравнение Used/Limit допустимо только внутри одной единицы.
/// <summary>Единица измерения бюджетного пула тарифа.</summary>
public enum UsageBudgetUnit
{
    /// <summary>Взвешенные токены (см. SubscriptionLimitsOptions.CacheHitTokenWeight/OutputTokenWeight).</summary>
    Tokens,

    /// <summary>Количество запросов (один запуск агента = один запрос).</summary>
    Requests
}

/// <summary>
/// Бюджет, против которого начисляется ОДИН прогон: <see cref="Pool"/> — имя пула тарифа,
/// <see cref="Unit"/> — в чём измеряются <see cref="Used"/>/<see cref="Limit"/>.
/// </summary>
/// <remarks>
/// BUDGET_UNITS: <see cref="Remaining"/> считается только в единицах пула, поэтому вызывающий обязан
/// сначала посмотреть на <see cref="Unit"/>. Неположительный <see cref="Limit"/> означает «пул не
/// ограничен» (так отдаются админы и незаданный лимит), а не «доступно ноль»: решение о доступе
/// принимает <c>ISubscriptionService.CheckBeforeRunAsync</c> ДО запуска, здесь только состояние бюджета.
/// </remarks>
public record UsagePoolBudget(string Pool, UsageBudgetUnit Unit, long Used, long Limit, DateTime ResetsAt)
{
    /// <summary>Пул без ограничения (Limit &lt;= 0).</summary>
    public bool IsUnlimited => Limit <= 0;

    /// <summary>Остаток в единицах пула; <c>long.MaxValue</c> для неограниченного пула.</summary>
    public long Remaining => IsUnlimited ? long.MaxValue : Math.Max(0, Limit - Used);
}

/// <summary>
/// Current usage snapshot returned to the frontend for the donut indicator.
/// COWORK_BUDGET: у Cowork свой счётчик и свой бюджет — их показываем отдельными полями, чтобы
/// индикатор не смешивал два разных пула.
/// BUDGET_UNITS: поля несут РАЗНЫЕ единицы, и это осознанно оставлено в контракте UI:
/// <see cref="AgentUsed"/>/<see cref="AgentLimit"/> — токены пула агента,
/// <see cref="CoworkUsed"/>/<see cref="CoworkLimit"/> — запросы Cowork (с 2026-10-27).
/// Внутри прогона единицы нельзя угадывать: для этого есть <see cref="UsagePoolBudget"/> и
/// <c>ISubscriptionService.GetRunBudgetAsync</c>.
/// </summary>
public record SubscriptionUsageDto(
    string Tier,
    long FlashUsed,
    long FlashLimit,
    DateTime FlashResetsAt,
    long ProUsed,
    long ProLimit,
    DateTime ProResetsAt,
    long AgentUsed,
    long AgentLimit,
    DateTime AgentResetsAt,
    // COWORK_REQUESTS: с 2026-10-27 у Cowork лимит ЗАПРОСОВ (не токенов); 0 — режим не входит в тариф.
    long CoworkUsed,
    long CoworkLimit,
    DateTime CoworkResetsAt,
    // CACHE_STATS: добавлено 2026-10-06 — сырой объём входных токенов, прочитанных из кэша префикса
    // (для показа «прочитано из кэша — со скидкой», на лимит не влияет), и процент этой скидки.
    long AgentCachedTokens,
    long CoworkCachedTokens,
    int CacheHitDiscountPercent,
    // LIMIT_RESET: доступна ли пользователю акция сброса лимитов (Pro+ и не израсходована).
    bool LimitResetAvailable);
