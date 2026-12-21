using System.Diagnostics;
using System.Text;
using System.Text.Json;
using System.Text.RegularExpressions;
using ConexyAI.Configuration;
using ConexyAI.Contract;
using ConexyAI.Hub;
using ConexyAI.Model;
using ConexyAI.Repository;
using ConexyAI.Service.Device;
using ConexyAI.Service.Office;
using ConexyAI.Service.Prompts;
using ConexyAI.Service.Web;
using Microsoft.AspNetCore.SignalR;
using Microsoft.Extensions.Options;

namespace ConexyAI.Service;

public partial class ConexyAgentRunner
{
    private async Task<ConexyToolResult> SpawnAgentsAsync(
        Guid taskId,
        Guid chatId,
        JsonElement root,
        string toolCallId,
        CancellationToken ct)
    {
        var specs = ParseWorkerSpecs(root);
        if (specs.Count < 2)
        {
            return new ConexyToolResult(
                toolCallId,
                "spawn_agents требует 'agents' — минимум 2 роли, у каждой самодостаточное задание и непустой scope (префиксы путей).",
                true);
        }

        var overlap = FindScopeOverlap(specs);
        if (overlap is not null)
        {
            return new ConexyToolResult(
                toolCallId,
                $"Области агентов пересекаются ({overlap}). Каждому помощнику нужна своя непересекающаяся область, иначе два агента затрят один файл.",
                true);
        }

        if (_scopeFactory is null)
        {
            return new ConexyToolResult(toolCallId, "spawn_agents is unavailable in this environment.", true);
        }

        // LOCAL_WORKER: локальная модель может быть на сервере ИЛИ на ПК пользователя (через устройство).
        var hasLocalRoute = _routes?.Local is not null || DeviceLocalRoute(taskId) is not null;
        if (specs.Any(spec => spec.Local) && !hasLocalRoute)
            return new ConexyToolResult(toolCallId,
                "spawn_agents: локальная модель не настроена ни на сервере (AiUpstream:Local), ни на ПК пользователя. " +
                "Уберите \"local\": true у помощника или настройте локальную модель.", true);

        // SUBAGENT_AUTONOMY: пределы самостоятельной команды. Помощники стоят токенов из пула
        // пользователя, поэтому делегирование ограничено по числу запусков, по числу агентов и
        // по израсходованному бюджету — даже если модель считает, что «нужно больше».
        if (_spawnCalls >= MaxSpawnCallsPerRun)
            return new ConexyToolResult(toolCallId,
                "spawn_agents: лимит запусков команды в этом прогоне исчерпан. Доделай остальное сам.", true);
        var helpersLeft = MaxTeamHelpersPerRun - _teamHelpers;
        if (helpersLeft < 2)
            return new ConexyToolResult(toolCallId,
                $"spawn_agents: в этом прогоне уже запущено {_teamHelpers} помощников (максимум {MaxTeamHelpersPerRun}). Дальше работай сам.", true);
        var teamSpent = _teamRegistry.Find(taskId)?.TokensSpent ?? 0L;
        if (_runTokenBudget > 0 && teamSpent > _runTokenBudget / 2)
            return new ConexyToolResult(toolCallId,
                "spawn_agents: помощники израсходовали больше половины доступного бюджета токенов. Дальше работай сам.", true);
        if (specs.Count > helpersLeft)
            specs = specs.Take(helpersLeft).ToList();
        _spawnCalls++;
        _teamHelpers += specs.Count;

        _teamSpawned = true;
        _teamReportsReviewed = false;

        var group = _hubContext.Clients.Group($"task_{taskId}");
        // RE_SPAWN: повторный spawn_agents — это продолжение команды, а не новая сессия: отчёты уже
        // закончивших помощников должны остаться доступными, иначе ведущий теряет результаты их работы.
        // Поэтому живой TeamExecution переиспользуется; новый создаётся, только если команды ещё нет.
        var run = _teamRegistry.GetOrCreate(taskId, () => CancellationTokenSource.CreateLinkedTokenSource(ct));
        while (run.Board.TryDequeue(out _)) { } // свежая доска на каждую команду
        var cts = run.Cts;

        var subJob = _job;
        // BACKGROUND_AGENTS: ведущий НЕ ждёт команду. Раньше spawn_agents блокировал его на
        // Task.WhenAll: пока четыре помощника читали проект, ведущий простаивал, а весь их текст
        // всё равно попадал в его контекст одним куском. Теперь помощники работают в фоне, а отчёты
        // забираются инструментом agents_status — по мере готовности.
        var offset = run.Workers.Count;
        run.MarkSpawn();

        // ORCHESTRA: состав команды одним событием — UI рисует карточку на каждого агента.
        await group.SendAsync(HubEvents.AgentTeam, new
        {
            taskId,
            agents = specs.Select((s, i) => new
            {
                id = $"worker-{offset + i + 1}",
                role = s.Role,
                brief = s.Brief,
                scope = s.Scope
            }).ToArray()
        }, ct);
        await group.SendAsync(HubEvents.OnLog, $"[Orchestra] Команда в фоне: {string.Join(", ", specs.Select(s => s.Role))}", ct);
        await SendAgentStatusAsync(taskId, "thinking", "Запустил субагентов в фоне — продолжаю сам…", ct: ct);

        // Если все старые помощники закончили (сторож вышел), новым снова нужен сторож.
        if (run.Workers.All(w => w.Job is null || w.Job.IsCompleted))
            run.WatchdogStarted = false;

        var allSpawned = false;
        for (var i = 0; i < specs.Count; i++)
        {
            var spec = specs[i];
            var worker = new TeamWorker($"worker-{offset + i + 1}", spec.Role)
            {
                Brief = spec.Brief,
                Scope = spec.Scope,
                Cts = CancellationTokenSource.CreateLinkedTokenSource(cts.Token),
            };
            run.Workers.Add(worker);
            TouchWorker(taskId, worker.Id);
            worker.Job = RunOneAsync(worker, spec, i);
        }
        allSpawned = true;

        // ORCHESTRA_WATCH: сторож команды. Ведущий проверяет её сам, а это страховка от завтраки:
        // молчащий помощник отменяется, слишком долгий прогон — тоже.
        if (!run.WatchdogStarted)
        {
            run.WatchdogStarted = true;
            _ = WatchTeamAsync(taskId, run, group);
        }

        return new ConexyToolResult(
            toolCallId,
            "Команда запущена в фоне: " +
            string.Join(", ", specs.Select(s => s.Role + (s.After.Count > 0 ? " ← " + string.Join("+", s.After) : string.Empty))) + ".\n" +
            "Пока команда работает, НЕ правь файлы: читай и планируй. " +
            "Проверяй команду инструментом agents_status НЕ РЕЖЕ РАЗА В МИНУТУ (wait_seconds = 60). " +
            "Когда все отчёты собраны и просмотрены — проверь результат и только тогда дополняй код сам; " +
            "после этого можно вызвать spawn_agents ещё раз: новые " +
            "помощники добавляются к той же команде, старые отчёты остаются доступны.",
            false);

        // AFTER: ждём помощников, от которых зависит эта роль. Пока ждём — отмечаемся живыми, иначе
        // сторож посчитает ожидание зависанием и отменит агента.
        async Task WaitForDependenciesAsync(TeamWorker worker, WorkerSpec spec, CancellationToken token)
        {
            if (spec.After.Count == 0)
                return;
            var wanted = new HashSet<string>(spec.After, StringComparer.OrdinalIgnoreCase);
            var announced = false;
            var ticks = 0;
            while (true)
            {
                token.ThrowIfCancellationRequested();
                var deps = run.Workers.ToArray()
                    .Where(w => wanted.Contains(w.Role) && w.Job is not null && !ReferenceEquals(w, worker))
                    .Select(w => w.Job!)
                    .ToArray();
                if (deps.Length > 0 && deps.All(j => j.IsCompleted))
                    return;
                // Роли нет и все уже добавлены — ждать нечего (опечатка в 'after'): не блокируем команду.
                if (deps.Length == 0 && allSpawned)
                    return;
                if (!announced)
                {
                    announced = true;
                    await group.SendAsync(HubEvents.OnLog,
                        $"[Orchestra] [{spec.Role}] ждёт: {string.Join(", ", spec.After)}", token);
                    await group.SendAsync(HubEvents.OnAgentStatus, new
                    {
                        stage = "thinking",
                        label = "Ждёт: " + string.Join(", ", spec.After),
                        file = (string?)null,
                        agentId = worker.Id,
                        agentRole = spec.Role
                    }, token);
                }
                // 5 минут ожидания — предел: дальше ведущий лучше сделает сам, чем будет ждать молча.
                if (++ticks > 600)
                    return;
                TouchWorker(taskId, worker.Id);
                await Task.Delay(TimeSpan.FromMilliseconds(500), token);
            }
        }

        async Task RunOneAsync(TeamWorker worker, WorkerSpec spec, int index)
        {
            var token = worker.Cts?.Token ?? cts.Token;
            using var scope = _scopeFactory.CreateScope();
            var runner = scope.ServiceProvider.GetRequiredService<IConexyAgentRunner>();
            var identity = new AgentIdentity(worker.Id, spec.Role, spec.Scope);
            try
            {
                // AFTER: зависимость по роли. Проверяющий агент ждёт тех, кого проверяет, а не стартует
                // на пустом дереве и не «проходит» тест, которого нет.
                await WaitForDependenciesAsync(worker, spec, token);
                await group.SendAsync(HubEvents.OnLog, $"[Orchestra] [{spec.Role}] {spec.Brief}", token);
                // ORCHESTRA: сразу сообщаем статус помощника, чтобы его карточка не выглядела пустой,
                // пока идёт первый (медленный) вызов модели.
                await group.SendAsync(HubEvents.OnAgentStatus, new
                {
                    stage = "thinking",
                    label = "Настраиваюсь и начинаю…",
                    file = (string?)null,
                    agentId = identity.Id,
                    agentRole = spec.Role
                }, token);
                // LOCAL_WORKER: если серверной локальной модели нет, а ПК подключён — помощник идёт на модель ПК.
                var workerRoute = spec.Local && _routes?.Local is null ? DeviceLocalRoute(subJob.TaskId) : null;
                var text = await runner.RunWorkerAsync(subJob, identity, spec.Brief, token, spec.Local, workerRoute, spec.Preset);
                worker.Report = string.IsNullOrWhiteSpace(text) ? "(готово)" : text.Trim();
                await group.SendAsync(HubEvents.OnAgentStatus, new
                {
                    stage = "idle",
                    label = "Готово",
                    file = (string?)null,
                    agentId = identity.Id,
                    agentRole = spec.Role
                }, token);
            }
            catch (OperationCanceledException)
            {
                worker.Cancelled = true;
                throw;
            }
            catch (Exception ex)
            {
                // Один упавший агент не должен ронять всю команду: ведущему сообщаем об этом
                // как об обычном результате инструмента.
                _logger.LogWarning(ex, "Orchestra: agent {Role} failed task={TaskId}", spec.Role, taskId);
                worker.Failed = true;
                worker.Report = $"(агент {spec.Role} завершился с ошибкой: {UserFacingError.Scrub(ex.Message, 200)})";
            }
        }
    }

    /// <summary>
    /// ORCHESTRA_WATCH: раз в 20 с смотрит на команду. Помощник без единого действия дольше
    /// <see cref="WorkerSilenceSeconds"/> отменяется и попадает в отчёт как «застрял» — ведущий не ждёт
    /// его вечно. Слишком долгий прогон команды обрывается целиком.
    /// </summary>
    private async Task WatchTeamAsync(Guid taskId, TeamExecution run, IClientProxy group)
    {
        try
        {
            while (true)
            {
                await Task.Delay(TimeSpan.FromSeconds(20));
                // Команду сняли с учёта (дренаж/замена/выход прогона) — сторож больше не нужен.
                if (!ReferenceEquals(_teamRegistry.Find(taskId), run))
                    return;

                var now = DateTime.UtcNow;
                foreach (var worker in run.Workers.Where(w => w.Job is { IsCompleted: false }))
                {
                    var last = run.LastWorkerActivity(worker.Id) ?? worker.StartedAt;
                    var idle = (int)(now - last).TotalSeconds;
                    if (idle < WorkerSilenceSeconds) continue;

                    worker.Failed = true;
                    worker.Report = $"(застрял: {idle} с без единого действия — остановлен автоматически)";
                    try { worker.Cts?.Cancel(); } catch (ObjectDisposedException) { }
                    _logger.LogWarning(
                        "Orchestra: agent {Role} stalled for {Idle}s and was cancelled. task={TaskId}",
                        worker.Role, idle, taskId);
                    await group.SendAsync(HubEvents.OnLog,
                        $"[Orchestra] {worker.Role}: {idle} с без прогресса — остановил и передаю ведущему.", default);
                }

                var total = (int)(now - run.LastSpawnAt).TotalSeconds;
                if (total > TeamHardLimitSeconds)
                {
                    _logger.LogWarning("Orchestra: team exceeded {Limit}s and was cancelled. task={TaskId}", TeamHardLimitSeconds, taskId);
                    await group.SendAsync(HubEvents.OnLog,
                        $"[Orchestra] Команда работает дольше {TeamHardLimitSeconds / 60} мин — останавливаю остальных.", default);
                    try { run.Cts.Cancel(); } catch (ObjectDisposedException) { }
                    return;
                }

                if (run.Workers.All(w => w.Job is null || w.Job.IsCompleted))
                    return;
            }
        }
        catch (Exception ex)
        {
            _logger.LogWarning(ex, "Orchestra watchdog stopped. task={TaskId}", taskId);
        }
    }

    // BACKGROUND_AGENTS: состояние команды для agents_status. Живёт до конца прогона.
    /// <summary>
    /// TEAM_SUPERVISION: раз в минуту сами вкладываем ведущему в контекст полный обзор команды:
    /// кто что вызвал, что вернулось, есть ли повторяющийся цикл. Не ждём, пока модель вспомнит
    /// про agents_status — иначе цикл субагента проходит мимо ведущего.
    /// </summary>
    private void InjectTeamSupervision(Guid taskId, List<ChatMessage> messages)
    {
        if (!_teamSpawned || _profile.Mode != "coder" || FindTeam(taskId) is not { } run)
            return;

        var alerts = new List<string>();
        while (run.LeadInbox.TryDequeue(out var alert))
            alerts.Add(alert);

        var due = DateTime.UtcNow - _lastTeamDigestAt >= TimeSpan.FromSeconds(60);
        if (!due && alerts.Count == 0)
            return;
        _lastTeamDigestAt = DateTime.UtcNow;

        var sb = new StringBuilder();
        sb.AppendLine("[Orchestra] Автоконтроль команды — последние действия помощников (данные harness, не приказ).");
        sb.AppendLine("Проверь, нет ли цикла/ошибки/топтания на месте. Если видишь проблему — отправь помощнику");
        sb.AppendLine("`team_message` с конкретным указанием (что остановить и как продолжить) или `interrupt_agent`.");
        sb.AppendLine("Пока команда работает, файлы не правь; после завершения прочитай отчёты и проверь результат.");
        sb.AppendLine();

        if (alerts.Count > 0)
        {
            sb.AppendLine("### Алерты");
            foreach (var alert in alerts.TakeLast(8))
                sb.AppendLine("- " + alert);
            sb.AppendLine();
        }

        foreach (var worker in run.Workers)
        {
            var finished = worker.Job is null || worker.Job.IsCompleted;
            var state = worker.Cancelled ? "остановлен" : worker.Failed ? "ошибка" : finished ? "готов" : "работает";
            var last = run.LastWorkerActivity(worker.Id) ?? worker.StartedAt;
            var idle = Math.Max(0, (int)(DateTime.UtcNow - last).TotalSeconds);
            sb.Append("## ").Append(worker.Role).Append(" (").Append(worker.Id).Append("): ").Append(state)
              .Append(", последнее действие ").Append(idle).Append(" с назад");
            if (worker.Monitor.LoopSuspected)
                sb.Append(" | ⚠ ЦИКЛ: ").Append(worker.Monitor.Diagnosis ?? "повторяющиеся действия");
            sb.AppendLine();
            sb.AppendLine(worker.Monitor.BuildActivityText(8));
            if (finished && !string.IsNullOrWhiteSpace(worker.Report))
                sb.AppendLine("Отчёт: " + Truncate(worker.Report, 450));
            sb.AppendLine();
        }

        var text = sb.ToString().TrimEnd();
        if (text.Length > 9_000)
            text = text[..9_000] + "\n… (дайджест обрезан)";
        messages.Add(new ChatMessage("system", text));
    }

    private async Task<ConexyToolResult> AgentsStatusAsync(Guid taskId, JsonElement root, string toolCallId, CancellationToken ct)
    {
        if (_teamRegistry.Find(taskId) is not { } run)
        {
            return new ConexyToolResult(
                toolCallId,
                "Команда не запускалась. Сначала вызови spawn_agents (только для работы 2+ агентов).",
                true);
        }

        // ORCHESTRA_WATCH: по умолчанию ждём минуту — именно так ведущий проверяет команду раз в минуту.
        var wait = Math.Clamp(GetInt(root, "wait_seconds", 60), 0, 120);
        _lastAgentsStatusAt = DateTime.UtcNow;
        var all = Task.WhenAll(run.Workers.Select(w => w.Job ?? Task.CompletedTask));
        if (wait > 0 && !all.IsCompleted)
            await Task.WhenAny(all, Task.Delay(TimeSpan.FromSeconds(wait), ct));

        var sb = new StringBuilder();
        var running = 0;
        var now = DateTime.UtcNow;
        var detail = Math.Clamp(GetInt(root, "detail", 8), 1, 40);
        foreach (var worker in run.Workers)
        {
            var finished = worker.Job is null || worker.Job.IsCompleted;
            if (!finished) running++;
            var last = run.LastWorkerActivity(worker.Id) ?? worker.StartedAt;
            var idle = (int)(now - last).TotalSeconds;
            var state = worker.Cancelled
                ? "остановлен ведущим"
                : worker.Failed
                    ? "ошибка"
                    : finished ? "готово" : idle >= WorkerSilenceSeconds ? "завис" : "работает";
            sb.AppendLine(TeamControl.StatusLine(worker.Role, worker.Id, state));
            if (!finished)
                sb.AppendLine($"последнее действие: {idle} с назад" +
                              (run.WorkerLabel(worker.Id) is { } label ? $" · {label}" : string.Empty));
            if (worker.Monitor.LoopSuspected)
                sb.AppendLine($"⚠ цикл: {worker.Monitor.Diagnosis ?? "повторяющиеся действия"} " +
                              $"({worker.Monitor.LoopWarnings} предупреждений)");
            sb.AppendLine("последние действия:");
            sb.AppendLine(worker.Monitor.BuildActivityText(detail, detail > 8 ? 600 : 180));
            if (worker.Report is { Length: > 0 } report)
                sb.AppendLine(Truncate(report, 2_500));
            sb.AppendLine();
        }

        if (running > 0)
            sb.Append("Ещё работают: " + running + ". Не правь файлы, пока они не закончат: читай и планируй, " +
                      "вернись к agents_status через минуту. Помощник без действий дольше " + WorkerSilenceSeconds +
                      " с остановится сам — тогда забери его отчёт и закончи его часть сам.");
        else
        {
            _teamReportsReviewed = true;
            sb.Append("Все помощники закончили. Проверь их отчёты и результат, при необходимости дополни код сам. " +
                      "Если отчёты не подтверждаются реальными правками в проекте — сделай работу сам, не выдавай отчёт за результат.");
        }
        return new ConexyToolResult(toolCallId, sb.ToString().TrimEnd(), false);
    }

    /// <summary>
    /// Дождаться фоновых агентов (не дольше 20 с), затем освободить состояние команды. Снимаем
    /// команду с учёта сразу, чтобы status-инструменты и сторож больше её не видели, но сначала
    /// даём помощникам шанс дописать отчёты — иначе их работа пропадёт вместе с прогоном.
    /// </summary>
    private async Task DrainTeamAsync(Guid taskId)
    {
        if (!_teamRegistry.TryRemove(taskId, out var run))
            return;
        try
        {
            await Task.WhenAll(run.Workers.Select(w => w.Job ?? Task.CompletedTask))
                .WaitAsync(TimeSpan.FromSeconds(20));
        }
        catch (Exception)
        {
            // Отменённые/упавшие помощники не должны ломать итоговый ответ ведущего.
        }
        finally
        {
            // Отменяет и освобождает токены команды и помощников; идемпотентно.
            run.Dispose();
        }
    }

    // LOCAL_WORKER: одна локальная модель обычно одна на машину — тяжёлые прогоны сериализуем.
    // Это не состояние команды, а общий физический ресурс процесса, поэтому статика здесь уместна.
    private static readonly SemaphoreSlim LocalModelGate = new(1, 1);

    /// <summary>ORCHESTRA_LEAD_WAIT: есть ли в команде хотя бы один незавершённый помощник.</summary>
    private bool TeamStillWorking(Guid taskId) =>
        FindTeam(taskId) is { } run
        && run.Workers.Any(worker => worker.Job is { IsCompleted: false });

    private TeamExecution? FindTeam(Guid taskId) => _teamRegistry.Find(taskId);

    private TeamWorker? FindWorker(Guid taskId, string id) =>
        FindTeam(taskId)?.Workers.FirstOrDefault(w => string.Equals(w.Id, id, StringComparison.Ordinal));

    private sealed record WorkerSpec(string Role, string Brief, IReadOnlyList<string> Scope, IReadOnlyList<string> After, bool Local = false, WorkerPreset Preset = WorkerPreset.Default);

    /// <summary>Разбирает состав команды: роль, задание и область работы каждого агента.</summary>
    private static List<WorkerSpec> ParseWorkerSpecs(JsonElement root)
    {
        var specs = new List<WorkerSpec>();
        if (!root.TryGetProperty("agents", out var agentsEl) || agentsEl.ValueKind != JsonValueKind.Array)
            return specs;

        foreach (var item in agentsEl.EnumerateArray().Take(MaxOrchestraAgents))
        {
            if (item.ValueKind != JsonValueKind.Object) continue;

            var role = item.TryGetProperty("role", out var roleEl) && roleEl.ValueKind == JsonValueKind.String
                ? roleEl.GetString()?.Trim() ?? string.Empty
                : string.Empty;
            var brief = item.TryGetProperty("brief", out var briefEl) && briefEl.ValueKind == JsonValueKind.String
                ? briefEl.GetString()?.Trim() ?? string.Empty
                : string.Empty;

            var scope = new List<string>();
            if (item.TryGetProperty("scope", out var scopeEl) && scopeEl.ValueKind == JsonValueKind.Array)
            {
                foreach (var entry in scopeEl.EnumerateArray())
                {
                    if (entry.ValueKind != JsonValueKind.String) continue;
                    var value = entry.GetString()?.Replace('\\', '/').Trim().Trim('/') ?? string.Empty;
                    if (value.Length > 0) scope.Add(value);
                }
            }

            // AFTER: роли, которые должны закончить раньше. Так проверяющий агент тестирует готовую работу,
            // а не пустое дерево: раньше QA стартовал одновременно с frontend и «проходил» впустую.
            var after = new List<string>();
            if (item.TryGetProperty("after", out var afterEl) && afterEl.ValueKind == JsonValueKind.Array)
            {
                foreach (var entry in afterEl.EnumerateArray())
                {
                    if (entry.ValueKind != JsonValueKind.String) continue;
                    var value = entry.GetString()?.Trim() ?? string.Empty;
                    if (value.Length > 0) after.Add(value);
                }
            }

            // Без задания или без области помощник бесполезен и опасен: пропускаем.
            if (brief.Length == 0 || scope.Count == 0) continue;
            if (role.Length == 0) role = $"agent{specs.Count + 1}";
            // LOCAL_WORKER: этот помощник идёт на локальной модели, если сервер её настроил.
            var local = item.TryGetProperty("local", out var localEl) && localEl.ValueKind == JsonValueKind.True;
            // WORKER_PRESETS: ограничение инструментов помощника (ресёрчер/ревьюер).
            var preset = WorkerPresets.Parse(
                item.TryGetProperty("preset", out var presetEl) && presetEl.ValueKind == JsonValueKind.String
                    ? presetEl.GetString()
                    : null);
            specs.Add(new WorkerSpec(role, brief, scope, after, local, preset));
        }

        return specs;
    }

    /// <summary>Возвращает описание пересечения областей или <c>null</c>, если они не пересекаются.</summary>
    private static string? FindScopeOverlap(List<WorkerSpec> specs)
    {
        static bool Overlaps(string a, string b) =>
            a.Equals(b, StringComparison.Ordinal)
            || a.StartsWith(b + "/", StringComparison.Ordinal)
            || b.StartsWith(a + "/", StringComparison.Ordinal);

        for (var i = 0; i < specs.Count; i++)
        for (var j = i + 1; j < specs.Count; j++)
        foreach (var a in specs[i].Scope)
        foreach (var b in specs[j].Scope)
        {
            if (Overlaps(a, b)) return $"{specs[i].Role}:{a} ↔ {specs[j].Role}:{b}";
        }

        return null;
    }

}
