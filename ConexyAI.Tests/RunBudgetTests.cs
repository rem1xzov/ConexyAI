using System.Runtime.CompilerServices;
using ConexyAI.Contract;
using ConexyAI.Model;
using ConexyAI.Service;

// BUDGET_UNITS: добавлено 2026-11-30 — регрессия на продовый баг «Ultra, Cowork 0/300, но написано
// "Лимит токенов тарифа исчерпан (доступно: 300, израсходовано за запуск: 11366)"».
//
// После перевода Cowork с токенов на ЗАПРОСЫ поля SubscriptionUsageDto.CoworkUsed/CoworkLimit стали
// нести запросы, а раннер продолжал читать их как токены: первый же прогон, потративший >300 токенов,
// упирался в воображаемый токенный лимит. Теперь раннер берёт бюджет из типизированного
// ISubscriptionService.GetRunBudgetAsync и переводит его через RunTokenBudget.From. Эти тесты
// проверяют и сам перевод единиц, и поведение прогона Cowork на обоих видах бюджета.
internal static class RunBudgetTests
{
    [ModuleInitializer]
    internal static void Register()
    {
        TestRegistry.Add("budget units: RunTokenBudget enforces tokens and ignores request quotas", MappingAsync);
        TestRegistry.Add("budget units: a Cowork request quota never trips the token breaker", CoworkRequestsAsync);
        TestRegistry.Add("budget units: an exhausted Cowork token budget still reports the token limit", CoworkTokensAsync);
    }

    private static void Assert(bool condition, string message) => TestRegistry.Assert(condition, message);

    private static readonly DateTime ResetsAt = DateTime.UtcNow.AddDays(3);

    /// <summary>
    /// Чистая логика перевода бюджета в термины токен-брейкера: запросный пул не сторожится токенами,
    /// токенный — сторожится ровно на остаток (включая уже исчерпанный бюджет).
    /// </summary>
    private static Task MappingAsync()
    {
        // Cowork на запросном тарифе: 0 из 300 запросов. Большой расход токенов НЕ должен выглядеть
        // перерасходом — это и был продовый баг.
        var requests = new UsagePoolBudget("cowork", UsageBudgetUnit.Requests, 0, 300, ResetsAt);
        var mappedRequests = RunTokenBudget.From(requests);
        Assert(!mappedRequests.EnforcesTokenLimit,
            "a request quota must not arm the token breaker");
        Assert(mappedRequests.RemainingTokens == long.MaxValue,
            $"a request quota has no token remainder, got {mappedRequests.RemainingTokens}");
        Assert(!mappedRequests.IsExceeded(11_366),
            "11366 tokens must not count as 11366 requests against a 300-request quota");
        Assert(mappedRequests.SubagentBudget == 0,
            "a request quota gives the subagent budget no token budget to halve");
        Assert(requests.Remaining == 300 && requests.Used == 0,
            "the request pool still reports its own remaining requests");

        // Coder/Worker: остаток токенов реален и сторожится.
        var tokens = new UsagePoolBudget("agent", UsageBudgetUnit.Tokens, 900, 1_000, ResetsAt);
        var mappedTokens = RunTokenBudget.From(tokens);
        Assert(mappedTokens.EnforcesTokenLimit && mappedTokens.RemainingTokens == 100,
            $"a limited token pool must arm the breaker with its remainder, got {mappedTokens.RemainingTokens}");
        Assert(!mappedTokens.IsExceeded(100) && mappedTokens.IsExceeded(101),
            "the token breaker must trip strictly above the remaining budget");
        Assert(mappedTokens.SubagentBudget == 100,
            "the subagent budget must see the remaining tokens");

        // Бюджет уже исчерпан: 0 остатка, первые же начисленные токены фиксируют перерасход.
        var exhausted = RunTokenBudget.From(new UsagePoolBudget("agent", UsageBudgetUnit.Tokens, 1_000, 1_000, ResetsAt));
        Assert(exhausted.EnforcesTokenLimit && exhausted.RemainingTokens == 0,
            "an exhausted token budget must still be enforced with zero remaining");
        Assert(exhausted.IsExceeded(1), "any token spend over an exhausted budget is an overrun");

        // Неограниченный токенный пул (админ / Limit<=0) — брейкер выключен.
        var unlimited = RunTokenBudget.From(new UsagePoolBudget("agent", UsageBudgetUnit.Tokens, 5_000, 0, ResetsAt));
        Assert(unlimited == RunTokenBudget.Unlimited && !unlimited.IsExceeded(long.MaxValue - 1),
            "an unlimited token pool must never trip the breaker");

        return Task.CompletedTask;
    }

    /// <summary>
    /// Продовый сценарий: Ultra, Cowork 0/300, за ход израсходовано 11 366 токенов. Прогон обязан
    /// завершиться обычным ответом — без токенной приписки, без токенного исхода и без хука on_error.
    /// </summary>
    private static async Task CoworkRequestsAsync()
    {
        var root = AgentCapabilityTests.CreateTempRoot();
        try
        {
            var hub = new RecordingHubContext();
            // Бюджет прогона: запросный пул Cowork, 0 из 300 — как в проде у Ultra.
            var subscription = new FixedBudgetSubscriptionService(
                new UsagePoolBudget("cowork", UsageBudgetUnit.Requests, 0, 300, ResetsAt),
                billedPerTurn: 11_366);
            var llm = new AgentCapabilityTests.ScriptLlm(AgentCapabilityTests.Text("Готово, задача выполнена."));
            var (runner, job, context) = AgentCapabilityTests.CreateRunner(
                root, llm, hub, ConexyModelType.ConexyCowork, subscription: subscription);

            var result = await runner.RunLoopAsync(job, context, AgentCapabilityTests.Guard());

            Assert(result.Contains("Готово, задача выполнена."),
                $"the Cowork run must return its answer, got '{result}'");
            Assert(!result.Contains("Лимит токенов") && !result.Contains("доделал"),
                $"a request quota must never produce the token-limit note, got '{result}'");
            Assert(runner.LastOutcome is { } outcome && outcome.Reason != TurnOutcome.TokenBudget,
                $"a request quota must not finish as token_budget, got {runner.LastOutcome?.Reason}");
            Assert(!hub.Sent.Any(m => m.Method == HubEvents.OnLog
                    && (m.Args[0] as string ?? string.Empty).Contains("[Token Limit]")),
                "the in-run token breaker must not report a request quota as a token overrun");
        }
        finally
        {
            AgentCapabilityTests.DeleteDir(root);
        }
    }

    /// <summary>
    /// Обратная сторона: legacy-токенный бюджет Cowork (купленные токены) обязан сохранить прежнее
    /// поведение — мягкую приписку о лимите, при этом прогон доводится до конца.
    /// </summary>
    private static async Task CoworkTokensAsync()
    {
        var root = AgentCapabilityTests.CreateTempRoot();
        try
        {
            var hub = new RecordingHubContext();
            // Legacy Cowork: 100k токенов уже израсходовано при лимите 50 — остаток 0.
            var subscription = new FixedBudgetSubscriptionService(
                new UsagePoolBudget("cowork", UsageBudgetUnit.Tokens, 100_000, 50, ResetsAt),
                billedPerTurn: 100_000);
            var llm = new AgentCapabilityTests.ScriptLlm(AgentCapabilityTests.Text("Готово, задача выполнена."));
            var (runner, job, context) = AgentCapabilityTests.CreateRunner(
                root, llm, hub, ConexyModelType.ConexyCowork, subscription: subscription);

            var result = await runner.RunLoopAsync(job, context, AgentCapabilityTests.Guard());

            Assert(result.Contains("Готово, задача выполнена."),
                $"the run must finish even with a blown token budget, got '{result}'");
            Assert(result.Contains("Лимит токенов") && result.Contains("доделал"),
                $"a real token budget must keep the soft token-limit note, got '{result}'");
            Assert(hub.Sent.Any(m => m.Method == HubEvents.OnLog
                    && (m.Args[0] as string ?? string.Empty).Contains("[Token Limit]")),
                "a real token overrun must be reported in the agent log");
        }
        finally
        {
            AgentCapabilityTests.DeleteDir(root);
        }
    }

    /// <summary>
    /// Подставной сервис подписки: отдаёт РОВНО заданный типизированный бюджет, а UI-снапшот оставляет
    /// таким же, каким его видел сломанный раннер (Cowork 0/300) — чтобы тест ловил чтение DTO вместо
    /// бюджета. На каждый ход «начисляет» заданную сумму токенов.
    /// </summary>
    private sealed class FixedBudgetSubscriptionService : ISubscriptionService
    {
        private readonly UsagePoolBudget _budget;
        private readonly long _billedPerTurn;

        public FixedBudgetSubscriptionService(UsagePoolBudget budget, long billedPerTurn)
        {
            _budget = budget;
            _billedPerTurn = billedPerTurn;
        }

        public Task<SubscriptionUsageDto> GetUsageAsync(Guid userId, CancellationToken ct = default) =>
            Task.FromResult(new SubscriptionUsageDto(
                "Ultra",
                0, 0, DateTime.UtcNow,
                0, 0, DateTime.UtcNow,
                0, 50_000_000, ResetsAt,
                // Продовый UI-снапшот до бага: Cowork показывает 0 из 300 ЗАПРОСОВ.
                0, 300, ResetsAt,
                0, 0, 98, false));

        public Task<UsagePoolBudget> GetRunBudgetAsync(Guid userId, ConexyModelType modelType, CancellationToken ct = default) =>
            Task.FromResult(_budget);

        public Task<UsageDecision> CheckBeforeRunAsync(Guid userId, ConexyModelType modelType, CancellationToken ct = default) =>
            Task.FromResult(new UsageDecision(UsageDecisionKind.Allowed));

        // Допуск в раннере не участвует (его делает воркер) — заглушка всегда пропускает.
        public Task<UsageDecision> AdmitAgentRunAsync(Guid userId, ConexyModelType modelType, CancellationToken ct = default) =>
            Task.FromResult(new UsageDecision(UsageDecisionKind.Allowed));

        public Task RecordRequestAsync(Guid userId, ConexyModelType modelType, CancellationToken ct = default) =>
            Task.CompletedTask;

        public Task<long> RecordAgentTokensAsync(Guid userId, ConexyModelType modelType, LlmTokenUsage usage, CancellationToken ct = default) =>
            Task.FromResult(_billedPerTurn);

        public Task<SubscriptionUsageDto> ResetLimitsAsync(Guid userId, CancellationToken ct = default) =>
            GetUsageAsync(userId, ct);
    }
}
