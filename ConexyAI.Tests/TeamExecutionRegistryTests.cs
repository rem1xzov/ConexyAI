using System;
using System.Collections.Concurrent;
using System.Linq;
using System.Reflection;
using System.Runtime.CompilerServices;
using System.Threading;
using System.Threading.Tasks;
using ConexyAI.Service;

// ORCHESTRA_STATE: добавлено 2026-11-29 — состояние команды помощников принадлежит прогону, а не
// процессу. Раньше WorkerActivity/WorkerLabels/TeamBoards/TeamTokensSpent/TeamRuns жили в статических
// словарях ConexyAgentRunner: записи не удалялись на всех путях выхода, параллельные прогоны и тесты
// делили одно состояние, а данные завершённого прогона могли достаться следующему. Эти тесты
// фиксируют изоляцию прогонов и освобождение состояния (включая отмену) без запуска модели.
internal static class TeamExecutionRegistryTests
{
    [ModuleInitializer]
    internal static void Register()
    {
        TestRegistry.Add("team registry: interleaved runs keep workers, tokens and board apart", InterleavedRunsAsync);
        TestRegistry.Add("team registry: a finished run is removed and its state released", RemoveAsync);
        TestRegistry.Add("team registry: worker activity and labels are per-run", WorkerActivityAsync);
        TestRegistry.Add("team registry: cancellation disposes the run and its workers", DisposalAsync);
        TestRegistry.Add("team registry: a live run is reused and a cancelled one is replaced", ReuseAsync);
        TestRegistry.Add("team registry: a new run for the same task id starts empty", SequentialAsync);
        TestRegistry.Add("team registry: the runner keeps no process-global team dictionaries", NoStaticDictionariesAsync);
    }

    private static void Assert(bool condition, string message) => TestRegistry.Assert(condition, message);

    private static TeamExecution Start(TeamExecutionRegistry registry, Guid taskId) =>
        registry.GetOrCreate(taskId, () => new CancellationTokenSource());

    private static Task InterleavedRunsAsync()
    {
        var registry = new TeamExecutionRegistry();
        using var first = Start(registry, Guid.NewGuid());
        using var second = Start(registry, Guid.NewGuid());

        Assert(registry.ActiveCount == 2, "both live runs are registered");
        Assert(ReferenceEquals(registry.Find(first.TaskId), first), "the first run is found by its task id");
        Assert(ReferenceEquals(registry.Find(second.TaskId), second), "the second run is found by its task id");
        Assert(!ReferenceEquals(first, second), "runs have separate execution objects");

        first.Workers.Add(new TeamWorker("worker-1", "backend"));
        second.Workers.Add(new TeamWorker("worker-1", "frontend"));
        first.TouchWorker("worker-1", "пишет backend");
        second.TouchWorker("worker-1", "пишет frontend");
        first.AddTokens(120);
        second.AddTokens(35);
        first.Board.Enqueue(new TeamMessage("lead", "backend", "first-only"));
        second.Board.Enqueue(new TeamMessage("lead", "frontend", "second-only"));

        Assert(first.Workers.Count == 1 && first.Workers[0].Role == "backend", "the first run keeps its own worker");
        Assert(second.Workers.Count == 1 && second.Workers[0].Role == "frontend", "the second run keeps its own worker");
        Assert(first.TokensSpent == 120 && second.TokensSpent == 35, "token accounting is per-run");
        Assert(first.WorkerLabel("worker-1") == "пишет backend" && second.WorkerLabel("worker-1") == "пишет frontend",
            "worker labels are per-run");
        Assert(first.Board.Count == 1 && first.Board.TryPeek(out var firstMessage) && firstMessage.Text == "first-only",
            "the board is per-run");
        Assert(second.Board.Count == 1 && second.Board.TryPeek(out var secondMessage) && secondMessage.Text == "second-only",
            "the second run does not see the first run's board");
        return Task.CompletedTask;
    }

    private static Task RemoveAsync()
    {
        var registry = new TeamExecutionRegistry();
        using var execution = Start(registry, Guid.NewGuid());
        execution.AddTokens(7);

        Assert(registry.Remove(execution.TaskId), "a finished run is removed");
        Assert(registry.Find(execution.TaskId) is null, "a removed run is no longer found");
        Assert(registry.ActiveCount == 0, "the registry is empty after removal");
        Assert(execution.IsDisposed, "removal releases the run state");

        // Дренаж снимает команду с учёта раньше освобождения: помощникам нужно успеть отдать отчёты.
        using var drained = Start(registry, Guid.NewGuid());
        Assert(registry.TryRemove(drained.TaskId, out var detached), "drain detaches the run");
        Assert(ReferenceEquals(detached, drained), "drain returns the run it detached");
        Assert(!detached.IsDisposed, "detaching alone does not release the run — the drain owns that");
        detached.Dispose();
        Assert(detached.IsDisposed, "the drain releases the run afterwards");
        return Task.CompletedTask;
    }

    private static Task WorkerActivityAsync()
    {
        var registry = new TeamExecutionRegistry();
        using var first = Start(registry, Guid.NewGuid());
        using var second = Start(registry, Guid.NewGuid());

        first.TouchWorker("worker-1", "читает");
        var firstSeen = first.LastWorkerActivity("worker-1");
        // Тот же agentId в другом прогоне не должен сдвигать часы первого: раньше ключ был
        // (taskId, agentId) в общем словаре процесса, теперь активность принадлежит TeamExecution.
        second.TouchWorker("worker-1", "правит");

        var secondSeen = second.LastWorkerActivity("worker-1");
        Assert(firstSeen is not null && secondSeen is not null, "both runs track their own worker");
        Assert(first.LastWorkerActivity("worker-1") == firstSeen,
            "another run's touch does not move this run's last activity");
        Assert(first.WorkerLabel("worker-1") == "читает", "the first label belongs to the first run");
        Assert(second.WorkerLabel("worker-1") == "правит", "the second label belongs to the second run");
        Assert(first.LastWorkerActivity("nobody") is null && first.WorkerLabel("nobody") is null,
            "an unknown worker has no activity in this run");
        return Task.CompletedTask;
    }

    private static Task DisposalAsync()
    {
        var registry = new TeamExecutionRegistry();
        var workerCts = new CancellationTokenSource();
        var execution = Start(registry, Guid.NewGuid());
        execution.Workers.Add(new TeamWorker("worker-1", "backend") { Cts = workerCts });

        Assert(registry.Remove(execution.TaskId), "the cancelled run is removed from the registry");
        Assert(execution.IsDisposed, "the cancelled run is disposed");
        Assert(execution.Cts.IsCancellationRequested, "the run token is cancelled on disposal");
        Assert(workerCts.IsCancellationRequested, "worker tokens are cancelled on disposal too");
        Assert(registry.ActiveCount == 0, "a cancelled run leaves nothing behind in the registry");
        return Task.CompletedTask;
    }

    private static Task ReuseAsync()
    {
        var registry = new TeamExecutionRegistry();
        var taskId = Guid.NewGuid();
        var creations = 0;

        var first = registry.GetOrCreate(taskId, () =>
        {
            creations++;
            return new CancellationTokenSource();
        });
        var reused = registry.GetOrCreate(taskId, () =>
        {
            creations++;
            return new CancellationTokenSource();
        });

        Assert(ReferenceEquals(first, reused), "a live run is reused on a repeated spawn");
        Assert(creations == 1, "re-spawn must not create a second token source — it would leak");
        Assert(registry.ActiveCount == 1, "reuse keeps a single registry entry");
        Assert(ReferenceEquals(registry.GetOrCreate(taskId, () => new CancellationTokenSource()), first),
            "reuse is stable for the whole run");

        first.AddTokens(10);
        first.Cts.Cancel();
        var replacement = registry.GetOrCreate(taskId, () => new CancellationTokenSource());
        Assert(!ReferenceEquals(first, replacement), "a cancelled run is replaced, not reused");
        Assert(first.IsDisposed, "the cancelled run is released when it is replaced");
        Assert(ReferenceEquals(registry.Find(taskId), replacement), "the replacement is registered");
        Assert(registry.ActiveCount == 1, "the replacement does not duplicate the registry entry");
        Assert(replacement.TokensSpent == 10, "token spend of an interrupted run carries into its replacement");

        registry.Remove(taskId);
        return Task.CompletedTask;
    }

    private static Task SequentialAsync()
    {
        var registry = new TeamExecutionRegistry();
        var taskId = Guid.NewGuid();

        var first = Start(registry, taskId);
        first.Workers.Add(new TeamWorker("worker-1", "backend"));
        first.TouchWorker("worker-1", "старая команда");
        first.AddTokens(50);
        first.Board.Enqueue(new TeamMessage("lead", "backend", "old"));
        Assert(registry.Remove(taskId), "the first run is finished and removed");

        using var second = Start(registry, taskId);
        Assert(!ReferenceEquals(first, second), "the next run on the same task id is a new object");
        Assert(second.Workers.Count == 0, "a fresh run has no workers from the previous run");
        Assert(second.TokensSpent == 0, "a fresh run has no token spend from the previous run");
        Assert(second.Board.IsEmpty, "a fresh run has an empty board");
        Assert(second.LastWorkerActivity("worker-1") is null && second.WorkerLabel("worker-1") is null,
            "worker activity does not leak into the next run");
        Assert(registry.ActiveCount == 1, "only the new run is registered");
        return Task.CompletedTask;
    }

    private static Task NoStaticDictionariesAsync()
    {
        var staticFields = typeof(ConexyAgentRunner)
            .GetFields(BindingFlags.Static | BindingFlags.Public | BindingFlags.NonPublic);
        var offenders = staticFields
            .Where(field => field.FieldType.IsGenericType
                            && field.FieldType.GetGenericTypeDefinition() == typeof(ConcurrentDictionary<,>))
            .Select(field => field.Name)
            .ToArray();

        Assert(offenders.Length == 0,
            "ConexyAgentRunner must not keep process-global team dictionaries: " + string.Join(", ", offenders));
        return Task.CompletedTask;
    }
}
