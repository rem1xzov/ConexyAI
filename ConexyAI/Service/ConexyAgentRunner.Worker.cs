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
    /// <inheritdoc />
    public async Task<string> RunWorkerAsync(
        ConexyJob job,
        AgentIdentity identity,
        string brief,
        CancellationToken ct = default,
        // LOCAL_WORKER: помощник может идти на локальной модели пользователя (облачный ведущий).
        bool localModel = false,
        // LOCAL_WORKER: готовый маршрут (например, локальная модель на ПК через устройство).
        LlmRoute? routeOverride = null,
        // WORKER_PRESETS: ограничение инструментов помощника (default/researcher/reviewer).
        WorkerPreset preset = WorkerPreset.Default)
    {
        var workerRoute = routeOverride ?? (localModel ? _routes?.Local : null);
        if (localModel && workerRoute is not { Local: true })
            throw new SafeUserFacingException("Локальная модель недоступна. Запрос не отправлен в облако.");
        // Помощник — отдельный прогон в этом экземпляре: своя личность (роль и scope), полный набор
        // инструментов и своя короткая история. Текст в основной ответ он не стримит, но его
        // действия/статусы уходят с его agentId — UI рисует их в отдельной карточке.
        _job = job;
        _profile = ProfileForPreset(preset);
        _agent = identity;
        AgentExecutionContext.Current = identity;
        _mcpRegistry = _mcpRegistryFactory?.Create(_job.McpServers, McpTokenProviderFor);
        _tools = workerRoute is { SupportsToolCalls: false } ? [] : await ResolveToolsAsync(ct);

        var taskId = job.TaskId;
        var chatId = job.ChatId;

        // ORCHESTRA: доска живёт на TeamExecution прогона — чужой прогон её не увидит.
        var selfRun = FindTeam(taskId);
        var board = selfRun?.Board.ToArray() ?? Array.Empty<TeamMessage>();
        var boardText = board.Length == 0
            ? string.Empty
            : "\n\nСообщения команды:\n" + string.Join("\n", board.Select(m => $"[{m.From} → {m.To}] {m.Text}"));
        var system = $"{TeamWorkerCharter}\n\nТвоя роль: {identity.Role}.\n" +
            $"Твоя область (scope) — менять можно только эти пути: {string.Join(", ", identity.Scope)}.\n" +
            // WORKER_PRESETS: явно говорим, что за набор инструментов у помощника.
            $"Режим помощника: {WorkerPresets.Describe(preset)}.{boardText}" +
            // PROMPT_FOLDER: помощник должен знать рабочую папку и пути из задания (у него нет DesktopEnvironment).
            WorkerWorkspaceBlock(brief);

        var messages = new List<ChatMessage>
        {
            new("system", system),
            new("user", brief),
        };
        if (BuiltInSkills.Resolve(brief, []) is { } workerSkill)
            messages.Insert(1, new ChatMessage("system", workerSkill.Text));
        await AppendMcpAuthNotesAsync(messages, ct);
        // TOOL_GUIDANCE: помощник получает те же подсказки выбора, что и ведущий.
        if (AgentToolCatalog.GuidanceFor(AdvertisedToolNames(_tools)) is { Length: > 0 } workerGuidance)
            messages.Insert(1, new ChatMessage("system", workerGuidance));

        var answer = new StringBuilder();
        var group = _hubContext.Clients.Group($"task_{taskId}");
        // ORCHESTRA_WATCHDOG: помощник под присмотром — своё состояние и свой часовой.
        var workerFiles = new HashSet<string>(StringComparer.Ordinal);
        var workerCommands = new List<string>();
        var lastProgress = Stopwatch.StartNew();
        var stalls = 0;
        var noWorkNudged = false;
        var selfWorker = FindWorker(taskId, identity.Id);
        // Даже вне spawn_agents (workflow/одиночный worker) цикл ловит тот же монитор.
        var teamMonitor = selfWorker?.Monitor ?? new TeamMonitor();

        var workerStepLimit = WorkerMaxIterations;
        var workerStart = messages.Count;

        for (var step = 1; step <= workerStepLimit; step++)
        {
            ct.ThrowIfCancellationRequested();
            if (ComputerSession.Find(job.TaskId, job.UserId) is { } sessionGate)
                await sessionGate.WaitAsync(ct);

            // TEAM_INSTRUCTION: команды ведущего доставляются в живой цикл, а не только на старте.
            if (selfWorker is not null)
            {
                while (selfWorker.Inbox.TryDequeue(out var directive))
                {
                    messages.Add(new ChatMessage("system", "[Orchestra] Ведущий: " + directive));
                    selfWorker.Monitor.ClearLoop();
                }
            }

            if (stalls < MaxWorkerStalls && lastProgress.Elapsed > TimeSpan.FromSeconds(60))
            {
                stalls++;
                lastProgress.Restart();
                messages.Add(new ChatMessage("system", WorkerStallPrompt));
                _logger.LogInformation("Orchestra: worker {Role} stalled for a minute, nudging. task={TaskId}", identity.Role, taskId);
                await group.SendAsync(HubEvents.OnLog, $"[Orchestra] [{identity.Role}] минуту без прогресса — поправляю.", ct);
            }

            AgentContextCompressor.Compress(messages, _contextWindowTokens, _contextReservedTokens);
            if (workerRoute == null)
                await CompactLongRunAsync(messages, workerStart, taskId, group, ct);
            TouchWorker(taskId, identity.Id, "думает…");
            // LOCAL_WORKER: локальная модель обычно одна на машину — её ходы идут по очереди,
            // облачные помощники при этом работают параллельно.
            (ChatMessage Message, int TotalTokens, LlmTokenUsage Usage, string? FinishReason) rawTurn;
            if (workerRoute is { Local: true })
            {
                await LocalModelGate.WaitAsync(ct);
                try
                {
                    rawTurn = await RunModelTurnAsync(taskId, messages, ct, streamToClient: false, route: workerRoute);
                }
                finally
                {
                    LocalModelGate.Release();
                }
            }
            else
            {
                rawTurn = await RunModelTurnAsync(taskId, messages, ct, streamToClient: false, route: workerRoute);
            }

            var turn = rawTurn with { Message = NormalizeToolCalls(rawTurn.Message) };
            TouchWorker(taskId, identity.Id, "обдумывает результат…");
            // TOKEN_BREAKER: расход помощников идёт в тот же агентский пул тарифа.
            // LOCAL_WORKER: локальный прогон не тратит облачных токенов пользователя — не начисляем.
            var billed = workerRoute is { Local: true }
                ? 0L
                : await _subscriptionService.RecordAgentTokensAsync(job.UserId, job.ModelType, turn.Usage, ct);
            // SUBAGENT_AUTONOMY: ведущий видит расход команды и перестаёт делегировать на исходе бюджета.
            if (billed > 0)
                selfRun?.AddTokens(billed);
            messages.Add(turn.Message);
            teamMonitor.RecordNote("text", ExtractTextContent(turn.Message));

            if (turn.Message.ToolCalls is not { Count: > 0 })
            {
                // ORCHESTRA_WATCHDOG: «готово» без единого файла — не готово. Один возврат.
                if (_tools.Count > 0 && !noWorkNudged && workerFiles.Count == 0 && step < WorkerMaxIterations &&
                    (LooksLikeEditDemand(brief) || ClaimsEdits(ExtractTextContent(turn.Message))))
                {
                    noWorkNudged = true;
                    messages.Add(new ChatMessage("system", WorkerNoWorkPrompt));
                    _logger.LogInformation("Orchestra: worker {Role} reported done without edits, nudging. task={TaskId}", identity.Role, taskId);
                    await group.SendAsync(HubEvents.OnLog, $"[Orchestra] [{identity.Role}] отчёт без правок — требую результат.", ct);
                    continue;
                }

                answer.Append(ExtractTextContent(turn.Message));
                break;
            }

            // L9: картинки накапливаются и прикладываются ПОСЛЕ всех tool-результатов хода: сообщение
            // user(image) между assistant(tool_calls) и его tool-результатами ломает формат запроса.
            var batchImages = new List<ChatMessage>();
            var filesBefore = workerFiles.Count;
            var commandsBefore = workerCommands.Count;
            foreach (var call in turn.Message.ToolCalls)
            {
                var toolName = call.Function.Name;
                ConexyToolResult result;
                if (!IsToolAllowed(toolName))
                {
                    result = new ConexyToolResult(call.Id, $"Tool '{toolName}' is not available to this agent.", true);
                }
                else
                {
                    // ORCHESTRA: у помощника те же мультимодальные инструменты, что у ведущего, и
                    // обрабатываются они тем же способом — иначе вывод попадёт в "Unknown tool".
                    try
                    {
                        result = Phone.PhoneToolCatalog.IsPhoneTool(toolName)
                            ? await HandlePhoneToolAsync(taskId, call, ct)
                            : toolName == "take_screenshot"
                            ? await HandleScreenshotAsync(chatId, call, batchImages, group, ct)
                            : toolName == "view_image"
                                ? await HandleViewImageAsync(taskId, chatId, call, batchImages, ct)
                                : toolName == "browser_screenshot"
                                    ? await HandleBrowserScreenshotAsync(chatId, call, batchImages, group, ct)
                                    : toolName is "page_screenshot" or "screen_capture" || IsComputerTool(toolName)
                                        ? await HandleDeviceScreenshotAsync(taskId, call, batchImages, group, ct)
                                        : await DispatchToolAsync(taskId, chatId, call, ct);
                    }
                    catch (OperationCanceledException) when (ct.IsCancellationRequested)
                    {
                        throw;
                    }
                    catch (Exception ex)
                    {
                        _logger.LogWarning(ex, "Worker tool {Tool} failed task={TaskId}", toolName, taskId);
                        result = new ConexyToolResult(call.Id, UserFacingError.Tool(ex, toolName), true);
                    }
                }

                messages.Add(new ChatMessage(Role: "tool", Content: result.Output, ToolCallId: call.Id));
                if (!result.IsError)
                    RecordToolEffect(call, workerFiles, workerCommands);

                // TEAM_SUPERVISION: пишем каждое действие и полный (обрезанный) вывод в журнал.
                // Повторяющаяся последовательность действий сразу даёт алерт ведущему и самому помощнику.
                var progress = !result.IsError && workerFiles.Count > filesBefore;
                var alert = teamMonitor.Record(
                    "tool", toolName, Truncate(call.Function.Arguments, 220), result.Output, result.IsError, progress);
                if (alert is not null)
                {
                    if (selfWorker is not null)
                    {
                        selfWorker.LoopSuspected = true;
                        selfWorker.Inbox.Enqueue(alert);
                        selfRun?.LeadInbox.Enqueue($"[{identity.Role}] {alert}");
                        TouchWorker(taskId, identity.Id, "⚠ цикл: " + (teamMonitor.Diagnosis ?? "повтор действий"));
                        await group.SendAsync(HubEvents.OnAgentStatus, new
                        {
                            stage = "thinking",
                            label = "⚠ цикл: " + (teamMonitor.Diagnosis ?? "повтор действий"),
                            file = (string?)null,
                            agentId = identity.Id,
                            agentRole = identity.Role,
                        }, ct);
                    }
                    else
                    {
                        // Workflow: ведущий синхронно ждёт отчёт, поэтому предупреждение идёт прямо в контекст.
                        messages.Add(new ChatMessage("system", alert));
                    }
                    await group.SendAsync(HubEvents.OnLog,
                        $"[Orchestra] [{identity.Role}] обнаружен цикл — отправляю предупреждение.", ct);
                }
            }
            messages.AddRange(batchImages);
            // SCREEN_HISTORY: помощник тоже не копит скриншоты в истории (у него та же история сообщений).
            _screenshotHistory.Prune(messages, batchImages, job.Prompt);
            // ORCHESTRA_WATCH: даже долгая команда (установка зависимостей, тесты) — это работа, а не зависание.
            TouchWorker(taskId, identity.Id, workerFiles.Count > filesBefore ? "правит файлы…" : "выполняет команду…");
            if (workerFiles.Count > filesBefore || workerCommands.Count > commandsBefore)
                lastProgress.Restart();
            if (selfWorker is not null && !teamMonitor.LoopSuspected)
                selfWorker.LoopSuspected = false;

            // TEAM_SUPERVISION: harness НЕ обрывает помощника сам — он лишь сигналит ведущему.
            // Остановка/переинструктаж — решение ведущего через interrupt_agent/team_message.
            // Иначе три предупреждения убивали полезную работу трёх субагентов за 6 минут.

            // WORKER_BUDGET_RENEW: помощник на длинной задаче не должен обрываться на 40 шагах.
            // Продлеваем окно, пока он реально двигает файлы/команды; от зависаний защищает watchdog.
            if (step == workerStepLimit)
            {
                workerStepLimit += WorkerMaxIterations;
                await group.SendAsync(HubEvents.OnLog,
                    $"[Orchestra] [{identity.Role}] продлеваю лимит шагов до {workerStepLimit}.", ct);
            }
        }

        // ORCHESTRA_WATCHDOG: ведущий должен видеть, что агент НИЧЕГО не сделал, а не читать его
        // красивый отчёт как факт.
        if (workerFiles.Count == 0)
            answer.Append("\n\n[система] Этот агент за прогон не изменил ни одного файла.");

        return answer.ToString();
    }

    // ORCHESTRA: помощник меняет файлы только внутри своей области. Это и есть защита от того, что
    // два параллельных агента затрут один файл: ведущий обязан выдать непересекающиеся scope.
    private string? CheckWorkerScope(string tool, JsonElement root)
    {
        if (_agent.Scope.Count == 0) return null; // ведущий владеет всей рабочей областью

        if (tool == "apply_patch")
        {
            // Многофайловый патч несёт пути в заголовках '+++ b/...'.
            var patch = Optional(root, "patch") ?? string.Empty;
            foreach (Match match in Regex.Matches(patch, @"^\+\+\+\s+(?:[ab]/)?(?<p>\S+)", RegexOptions.Multiline))
            {
                var target = match.Groups["p"].Value.Trim();
                if (target.Length == 0 || target == "/dev/null") continue;
                if (!_agent.Owns(target)) return ScopeRefusal(target);
            }
        }

        string? path = tool switch
        {
            "str_replace_editor" => Optional(root, "command") is "view" or "undo" ? null : Optional(root, "path"),
            "file_write" or "file_patch" or "create_document" => Optional(root, "path"),
            "apply_patch" => Optional(root, "path"),
            _ => null,
        };

        if (!string.IsNullOrWhiteSpace(path) && !_agent.Owns(path)) return ScopeRefusal(path);
        return null;
    }

    private string ScopeRefusal(string path) =>
        $"Файл '{path}' вне твоей области ({string.Join(", ", _agent.Scope)}): он закреплён за другим агентом. " +
        "Работай только в своей области или передай задачу через team_message.";
}
