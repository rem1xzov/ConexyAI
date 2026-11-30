using ConexyAI.Contract;

namespace ConexyAI.Service;

// BUDGET_UNITS: добавлено 2026-11-30 — мост между типизированным бюджетом подписки и токен-брейкером.
/// <summary>
/// Что токен-брейкер прогона знает о бюджете тарифа: сколько токенов осталось и нужно ли их вообще
/// сторожить.
/// </summary>
/// <remarks>
/// Внутри прогона сторожится ТОЛЬКО токенный бюджет: токены — единица, которую раннер реально считает
/// по <c>usage.total_tokens</c>. Тарифная единица Cowork с 2026-10-27 — ЗАПРОСЫ: доступ по ним проверяет
/// <c>ISubscriptionService.CheckBeforeRunAsync</c>, а списывает один запрос атомарно
/// <c>ISubscriptionService.AdmitAgentRunAsync</c> ДО старта прогона. Поэтому у запросного пула брейкер
/// выключен (<see cref="EnforcesTokenLimit"/> = false, <see cref="RemainingTokens"/> = long.MaxValue):
/// отдельный потолок токенов на один прогон — самостоятельная задача, а не тарифный лимит.
/// </remarks>
public readonly record struct RunTokenBudget(long RemainingTokens, bool EnforcesTokenLimit)
{
    /// <summary>Пул не ограничен в токенах (или считает не токены): брейкер не срабатывает никогда.</summary>
    public static RunTokenBudget Unlimited { get; } = new(long.MaxValue, false);

    /// <summary>Бюджет для самостоятельной команды: 0 = «не ограничиваем» (см. SUBAGENT_AUTONOMY).</summary>
    public long SubagentBudget => EnforcesTokenLimit ? RemainingTokens : 0L;

    /// <summary>Сработал ли лимит: сравнивать с остатком можно только токены и только при реальном лимите.</summary>
    public bool IsExceeded(long runTokens) => EnforcesTokenLimit && runTokens > RemainingTokens;

    /// <summary>
    /// Переводит бюджет подписки в термины токен-брейкера. Запросный пул и неограниченный бюджет дают
    /// <see cref="Unlimited"/>; ограниченный токенный пул — свой остаток (0 — бюджет уже исчерпан).
    /// </summary>
    public static RunTokenBudget From(UsagePoolBudget budget) =>
        budget.Unit == UsageBudgetUnit.Requests || budget.IsUnlimited
            ? Unlimited
            : new RunTokenBudget(budget.Remaining, true);
}
