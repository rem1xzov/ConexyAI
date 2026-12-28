using System.Text;
using ConexyAI.Configuration;
using ConexyAI.Contract;
using ConexyAI.Entity;
using ConexyAI.Hub;
using ConexyAI.Model;
using ConexyAI.Repository;
using ConexyAI.Service.Web;
using Microsoft.AspNetCore.SignalR;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Options;

namespace ConexyAI.Service;

public class ConexyBackgroundWorker : BackgroundService
{
    private readonly IConexyQueue _queue;
    private readonly IConexyQueueGuard _queueGuard;
    private readonly IConexyCancellationRegistry _cancellations;
    private readonly IConexyTodoService _todoService;
    // COMMAND_CONFIRM: добавлено 2026-09-20
    private readonly IPendingActionService _pendingActions;
    private readonly IServiceScopeFactory _scopeFactory;
    private readonly IHubContext<ConexyHub> _hubContext;
    private readonly IConexyWorkspaceService _workspaceService;
    private readonly ILogger<ConexyBackgroundWorker> _logger;
    // USER_QUESTIONS: стор вопросов чата; null — ask_user отвечает отказом (тесты без сервиса).
    private readonly IUserQuestionService? _userQuestions;
    // WORKER_CONCURRENCY: добавлено 2026-09-24 — ревью M13: сколько ходов обрабатывается одновременно.
    private readonly int _maxConcurrency;

    // PARTIAL_TURN_PERSIST: добавлено 2026-09-22 — текст, уже отправленный клиенту в этом ходе.
    // WORKER_CONCURRENCY: изменено 2026-09-24 — буфер теперь свой у каждого хода: ходы идут
    // параллельно, и поле синглтона перемешивало бы частичные ответы разных задач.
    private sealed class TurnBuffer
    {
        public string PartialChatText = string.Empty;
    }

    // CONVERSATION_SERVICE: добавлено 2026-09-23 — зависимости IIncognitoChatStore и
    // IOptions<MemoryOptions> убраны отсюда: и история, и батчинг памяти теперь внутри
    // ConversationService, и держать их здесь означало бы давать воркеру повод снова заняться
    // историей самостоятельно.
    // DESKTOP_AGENT: добавлено 2026-10-15 — описание ПК пользователя (ОС, папка, оболочка) в промпте агента.
    private static string DesktopEnvironmentBlock(IServiceProvider services, ConexyJob job)
    {
        if (!job.UseDevice)
            return string.Empty;

        var info = services.GetService<Device.IDeviceToolBridge>()?.GetInfo(job.UserId);
        if (info is null)
            return string.Empty;

        // WEB_DEVICE: добавлено 2026-10-18 — выбранный в вебе проект ПК заменяет рабочую папку устройства.
        var project = string.IsNullOrWhiteSpace(job.DeviceProjectId)
            ? null
            : info.Projects?.FirstOrDefault(p => p.Id == job.DeviceProjectId);
        var workspace = !string.IsNullOrEmpty(project?.Path) ? project.Path : info.Workspace;
        return "\n\n" + Prompts.PromptFragments.DesktopEnvironment(
            string.IsNullOrEmpty(info.Os) ? "unknown OS" : info.Os,
            string.IsNullOrEmpty(workspace) ? "(текущая папка)" : workspace,
            info.Name,
            info.FullControl,
            // LOCAL_GIT: с установленным git GitHub-операции идут локальным git без токена.
            info.HasGit,
            info.GitVersion);
    }

    // Widget capability only. The client does not send phone metadata or permissions.
    // Телефон отключился до старта хода — блок пуст (инструменты тоже не выдаются).
    private static string PhoneEnvironmentBlock(IServiceProvider services, ConexyJob job)
    {
        if (!job.UsePhone)
            return string.Empty;
        var info = services.GetService<Phone.IPhoneToolBridge>()?.GetInfo(job.UserId);
        return info is null ? string.Empty : "\n\n" + Phone.PhonePrompts.Block(info);
    }

    // ISLAND: добавлено 2026-12-10 — правила виджета островка для агента. Вставляем, когда запрос
    // реально из островка или явно просит виджет; в small talk блок не нужен.
    private static string IslandBlock(ConexyJob job, bool smallTalk)
    {
        if (smallTalk || !WantsDesktopIsland(job.Prompt, job.Island, job.UsePhone))
            return string.Empty;
        return "\n\n" + Prompts.PromptFragments.IslandWidgets;
    }

    // An explicit Windows island request remains available with a connected Android phone.
    // The unqualified word «виджет» should not generate Windows island code for an Android card.
    internal static bool WantsDesktopIsland(string? prompt, bool island, bool usePhone) =>
        island || (!string.IsNullOrWhiteSpace(prompt) && (
            prompt.Contains("островок", StringComparison.OrdinalIgnoreCase)
            || prompt.Contains("островк", StringComparison.OrdinalIgnoreCase)
            || !usePhone && prompt.Contains("виджет", StringComparison.OrdinalIgnoreCase)));

    private static string BuildPhoneChatSystemPrompt(IServiceProvider services, ConexyJob job) =>
        Phone.PhonePrompts.ChatBase
        + "\n\n" + Prompts.PromptFragments.RichFormatting
        + (PhoneEnvironmentBlock(services, job) is { Length: > 0 } block ? block : "\n\n" + Phone.PhonePrompts.Charter)
        + IslandBlock(job, false)
        + "\n\n" + Prompts.PromptFragments.ContentPolicy
        + "\n\n" + Prompts.PromptFragments.ContentPolicyCrisis
        + "\n\n" + Prompts.PromptFragments.ProductKnowledge
        + "\n\n" + Prompts.PromptFragments.AudienceContext(job.IsAdmin, job.Tier);

    private static string BuildTariffBlock(IServiceProvider services)
    {
        var limits = services.GetService<IOptions<SubscriptionLimitsOptions>>()?.Value;
        if (limits is null)
            return string.Empty;
        var plans = services.GetService<IOptions<PaymentPlansOptions>>()?.Value;
        return Prompts.PromptFragments.Tariffs(limits, plans);
    }

    public ConexyBackgroundWorker(
        IConexyQueue queue,
        IConexyQueueGuard queueGuard,
        IConexyCancellationRegistry cancellations,
        IConexyTodoService todoService,
        IPendingActionService pendingActions,
        IServiceScopeFactory scopeFactory,
        IHubContext<ConexyHub> hubContext,
        IConexyWorkspaceService workspaceService,
        ILogger<ConexyBackgroundWorker> logger,
        IConfiguration? configuration = null,
        // USER_QUESTIONS: добавлено 2026-12-15 — чат flash/pro тоже задаёт вопросы человеку (ask_user).
        IUserQuestionService? userQuestions = null)
    {
        var configured = configuration?.GetValue<int?>("Worker:MaxConcurrency") ?? 0;
        _maxConcurrency = configured > 0 ? configured : DefaultMaxConcurrency;
        _userQuestions = userQuestions;
        _queue = queue;
        _queueGuard = queueGuard;
        _cancellations = cancellations;
        _todoService = todoService;
        _pendingActions = pendingActions;
        _scopeFactory = scopeFactory;
        _hubContext = hubContext;
        _workspaceService = workspaceService;
        _logger = logger;
    }

    private const string StudentsSystemPrompt =
        """
        Ты — ConexyAI, терпеливый Сократический ментор в обучающем режиме.
        Никогда не выдавай готовый код или полное решение сразу. Задавай наводящие технические вопросы, разбивай сложную задачу на шаги, обучай архитектурным паттернам и прямо указывай на ошибки в логике, подводя ученика к самостоятельному решению.
        Оформление ответа — как в остальных режимах: **жирный** для ключевых терминов и цифр, инлайн-код в одинарных бэктиках для имён функций/типов/команд, заголовки `##` для длинных объяснений, маркированные и нумерованные списки для шагов.
        Любое сравнение или структурированные данные (варианты решения, плюсы и минусы, сложность алгоритмов, значения на разных входах) оформляй стандартной Markdown-таблицей (GFM): строка заголовков, сразу под ней строка-разделитель `|---|---|`, затем по строке на каждую запись. Каждая строка таблицы — на своей строке текста (перенос `\n`), а НЕ всё в одну строку через пайпы.
        """;

    // Base assistant prompt for the Chat tab (used by both ConexyV1-flash and
    // ConexyV1-pro). The chat models have no tool access and must hand off
    // autonomous work to the Agent tab (conexy-coder).
    private const string ChatSystemPrompt =
        """
        Ты — ConexyAI, дружелюбный и интеллектуальный AI-ассистент.
        Твоя роль: ответы на вопросы, генерация и объяснение базового кода, аналитика, перевод и повседневные диалоги.
        ВАЖНОЕ ОГРАНИЧЕНИЕ: У тебя НЕТ прямого доступа к файловой системе, терминалу, запуску тестов и GitHub.
        Если пользователь просит автономно написать проект, выполнить команды в консоли, внести изменения в файлы репозитория или сделать скриншот интерфейса — сухо и прямо направь его во вкладку «Agent» (модель conexy-coder), которая спроектирована специально для автономной разработки.
        Форматируй ответы с помощью Markdown: **жирный** для ключевых фактов/цифр/названий, заголовки `##` для структурирования длинных ответов, списки (`-` или `1.`) для перечислений.
        Сравнительные таблицы ВСЕГДА оформляй стандартными Markdown-таблицами (GFM): строка заголовков, сразу под ней строка-разделитель `|---|---|`, затем по строке на каждую запись. Каждая строка таблицы — на своей строке текста (перенос `\n`), а НЕ всё в одну строку через пайпы.
        Команды для выполнения в терминале ВСЕГДА оформляй как код-блок (тройные бэктики с указанием языка, например ```powershell или ```bash), а не как инлайн-код (одинарные бэктики) внутри предложения — даже если это одна короткая команда.
        """;

    // SMART_SEARCH_DEFAULT: добавлено 2026-09-29 — умный поиск включён по умолчанию у всех моделей
    // чата (flash/pro). Сам текст правил (сначала свои знания, поиск — только для факт-чекинга)
    // живёт в общем фрагменте PromptFragments.SmartSearch и дописывается лишь тогда, когда
    // web_search реально в списке инструментов запроса.

    // Conservative cap for how many prior chat messages are sent to DeepSeek in a single
    // request, keeping well inside the context window. The full history stays in the DB;
    // only the oldest messages are dropped from the prompt when the chat grows long.
    // CONVERSATION_SERVICE: MaxHistoryMessages и ContinueInstruction убраны отсюда — теперь это
    // ConversationOptions.HistoryDepth и ConversationService.ContinueInstruction, одни на все пути.
    private const int MaxSearchRounds = 3;

    // TASK_ORPHAN_RECOVERY: добавлено 2026-09-23 — текст для задачи, которую оборвал рестарт процесса.
    internal const string InterruptedByRestartMessage =
        "Задача прервана перезапуском сервера. Напишите «продолжи» в этом чате для сверки состояния или повторите запрос.";

    // COWORK_REQUESTS: добавлено 2026-11-30 — отказ на ДОПУСКЕ агентского запуска: пока задача
    // стояла в очереди, квоту Cowork успел израсходовать параллельный запуск. Это не «сбой», а честный
    // лимит, поэтому пользователь видит понятный текст, а запрос при этом уже не списывается.
    private const string CoworkAdmissionLimitMessage =
        "Лимит Cowork на этот период исчерпан — дождитесь сброса лимита, чтобы продолжить.";

    // TASK_ORPHAN_RECOVERY: добавлено 2026-09-23
    //
    // Очередь живёт в памяти процесса. Если бэкенд перезапускается посреди задачи (деплой, падение,
    // OOM, рестарт контейнера), её строка навсегда остаётся Running/Pending: закрыть её больше некому,
    // сторож на клиенте честно видит `running` и опрашивает бесконечно, а «Стоп» на сервере ничего не
    // находит («no active generation»). Это ровно инцидент ec69edc4: 1006 + 502 от прокси («Host:
    // Error») в 19:24:39–41, после переподключения сервер отвечает `running` без результата.
    //
    // StartAsync хостед-сервисов ожидается ДО того, как Kestrel начнёт принимать запросы, поэтому в
    // этот момент ни одна Pending/Running строка не может принадлежать живому прогону.
    public override async Task StartAsync(CancellationToken cancellationToken)
    {
        await RecoverOrphanedTasksAsync(cancellationToken);
        await base.StartAsync(cancellationToken);
    }

    private async Task RecoverOrphanedTasksAsync(CancellationToken ct)
    {
        try
        {
            using var scope = _scopeFactory.CreateScope();
            var repository = scope.ServiceProvider.GetRequiredService<IConexyRepository>();
            var recovered = await repository.FailUnfinishedAsync(InterruptedByRestartMessage, ct);
            var store = scope.ServiceProvider.GetService<AgentRestartStore>();
            var resumed = 0;
            foreach (var task in recovered)
            {
                if (store == null || resumed >= 100) break; // bounded queue is not drained until startup completes
                var ticket = store.Read(task);
                if (ticket == null) continue;
                store.Invalidate(task);
                var entity = await repository.GetByIdAsync(task, ct);
                if (entity == null || entity.ChatId != ticket.Chat || entity.UserId != ticket.User ||
                    !_queueGuard.TryReserve(task, ticket.Chat)) continue;
                try
                {
                    var job = new ConexyJob(task, ticket.Chat, ticket.User, ConexyModelType.ConexyCoder, ticket.Prompt,
                        ReasoningEffort: ticket.Effort, ChatKind: ticket.ChatKind, RestartSummary: ticket.Summary);
                    entity.Status = ConexyStatus.Pending;
                    entity.Result = null;
                    entity.FinishedAt = null;
                    await repository.SaveChangesAsync(ct);
                    await _queueGuard.EnqueueReservedAsync(job, ct);
                    resumed++;
                }
                catch
                {
                    _queueGuard.MarkCompleted(task);
                    entity.Status = ConexyStatus.Failed;
                    entity.Result = InterruptedByRestartMessage;
                    entity.FinishedAt = DateTime.UtcNow;
                    await repository.SaveChangesAsync(CancellationToken.None);
                    throw;
                }
            }
            if (recovered.Count > 0)
            {
                _logger.LogWarning(
                    "Recovered {Count} task(s) left Pending/Running by the previous process; requeued {Resumed} from checkpoint: [{TaskIds}]",
                    recovered.Count, resumed, string.Join(", ", recovered));
            }
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            // Recovery must never block startup: the worker still has to serve new tasks.
            _logger.LogError(ex, "Failed to recover tasks left unfinished by the previous process.");
        }
    }

    // WORKER_CONCURRENCY: добавлено 2026-09-24 — ревью M13. Раньше очередь читал один
    // последовательный цикл: длинный агентский прогон (до ~10 минут) блокировал flash/pro/агента
    // ВСЕХ пользователей. Теперь задачи идут параллельно с ограничением, а каждая получает свой scope,
    // свой токен отмены и свой буфер частичного ответа.
    private const int DefaultMaxConcurrency = 4;

    protected override async Task ExecuteAsync(CancellationToken stoppingToken)
    {
        using var slots = new SemaphoreSlim(_maxConcurrency, _maxConcurrency);
        var running = new System.Collections.Concurrent.ConcurrentDictionary<Guid, Task>();

        try
        {
            await foreach (var job in _queue.ReadAllAsync(stoppingToken))
            {
                await slots.WaitAsync(stoppingToken);
                var run = Task.Run(async () =>
                {
                    try
                    {
                        await ProcessJobAsync(job, stoppingToken);
                    }
                    finally
                    {
                        slots.Release();
                    }
                }, CancellationToken.None);
                running[job.TaskId] = run;
                _ = run.ContinueWith(_ => running.TryRemove(job.TaskId, out Task? _), TaskScheduler.Default);
            }
        }
        catch (OperationCanceledException) when (stoppingToken.IsCancellationRequested)
        {
            // Host shutdown: fall through and let the running turns finish their own shutdown path.
        }

        await Task.WhenAll(running.Values);
    }

    internal static string ResolveReplayPrompt(IReadOnlyList<ConexyChatMessageEntity> history,
        string displayPrompt, string currentModelPrompt)
    {
        var lastPrompt = history.LastOrDefault(m => m.Role == "user");
        return lastPrompt is { DisplayContent: not null }
            && string.Equals(lastPrompt.DisplayContent, displayPrompt, StringComparison.Ordinal)
            ? lastPrompt.Content
            : currentModelPrompt;
    }

    private async Task ProcessJobAsync(ConexyJob job, CancellationToken workerToken)
    {
        var displayPrompt = TextSanitizer.Clean(job.Prompt);

        // INIT_COMMAND: /init — не текст для модели, а задача инициализации проекта (CONEXY.md).
        // Раскрываем только там, где у агента есть файловые инструменты (Agent/Cowork или ПК).
        if (Prompts.BuiltInCommands.IsInit(job.Prompt) && (job.ModelType.IsAgent() || job.UseDevice))
            job = job with { Prompt = Prompts.BuiltInCommands.Expand(job.Prompt) };

        // Link the worker's lifetime token with a per-task token so a user-initiated stop
        // cancels just this generation while leaving the queue worker alive.
        var taskToken = _cancellations.Acquire(job.TaskId, workerToken, job.ChatId);
        var buffer = new TurnBuffer();
        try
        {
            using var scope = _scopeFactory.CreateScope();
            var repository = scope.ServiceProvider.GetRequiredService<IConexyRepository>();
            var runner = scope.ServiceProvider.GetRequiredService<IConexyAgentRunner>();
            var llmClient = scope.ServiceProvider.GetRequiredService<IConexyLlmClient>();
            var webSearch = scope.ServiceProvider.GetRequiredService<IWebSearchService>();
            // USER_LINKS: пользователь прислал ссылку — чат тоже должен её открыть, а не угадывать.
            var webPageFetcher = scope.ServiceProvider.GetRequiredService<IWebPageFetcher>();
            // SUBSCRIPTION_TIERS: добавлено 2026-09-17
            var subscriptionService = scope.ServiceProvider.GetRequiredService<ISubscriptionService>();
            // CONVERSATION_SERVICE: добавлено 2026-09-23 — единая сборка контекста и запись хода.
            var conversation = scope.ServiceProvider.GetRequiredService<IConversationService>();

            // STOP_CONFIRM: добавлено 2026-09-24 — ревью M17: «Стоп» для задачи, которая ещё стояла в
            // очереди, раньше был no-op — задача потом отрабатывала целиком и тратила квоту.
            if (_cancellations.WasStoppedWhileQueued(job.TaskId))
            {
                await MarkStoppedBeforeStartAsync(job);
                return;
            }

            var entity = await repository.GetByIdAsync(job.TaskId, taskToken);
            if (entity == null) return;

            entity.Status = ConexyStatus.Running;
            await repository.SaveChangesAsync(taskToken);


            // COWORK_MODE: both agent modes go through the same runner; the runner picks the mode's
            // prompt and tools itself.
            // PHONE_AGENT: чат (не «Ученики») с телефоном идёт через агентский цикл с профилем phone.
            var phoneChat = job.UsePhone && !job.ModelType.IsAgent() && !job.StudentsMode;
            var isAgent = job.ModelType.IsAgent() || phoneChat;
            if (phoneChat)
            {
                // Не надо унаследовать «high» из запроса: чат-модели думают только по тумблеру (Pro).
                job = job with { ReasoningEffort = job.ModelType == ConexyModelType.ConexyV1Pro && job.Thinking ? "high" : null };
            }

            // USER_CONTEXT: добавлено 2026-09-27 — модель должна знать, кто с ней общается: админ или
            // обычный пользователь, какой у него тариф и доступен ли Cowork. Тариф берём из подписки;
            // если строки пользователя нет, остаются нейтральные значения по умолчанию.
            var userRepository = scope.ServiceProvider.GetRequiredService<IUserRepository>();
            var user = await userRepository.GetByIdAsync(job.UserId, taskToken);
            var usage = await subscriptionService.GetUsageAsync(job.UserId, taskToken);
            job = job with
            {
                IsAdmin = user?.IsAdmin ?? false,
                Tier = usage.Tier,
                CoworkAvailable = usage.CoworkLimit > 0,
            };

            // ORCHESTRA: оркестр — только Max и только в режиме Coder. Клиенту здесь не доверяем:
            // флаг из запроса — лишь пожелание, а тариф проверяем по фактическим данным пользователя.
            job = job with
            {
                Orchestra = job.Orchestra
                    && OrchestraEligibility.IsAllowed(job.Tier, job.IsAdmin, job.ModelType),
            };

            // SUBAGENT_AUTONOMY: добавлено 2026-11-19 — помощники доступны агентским режимам всегда:
            // модель сама решает, что задача тяжёлая. Клиентский /team теперь означает «работай командой
            // сразу», а не «единственное разрешение на команду». Инкогнито побочные прогоны запрещает.
            job = job with
            {
                CanSpawnAgents = job.ModelType is ConexyModelType.ConexyCoder or ConexyModelType.ConexyCowork
                                 && !job.Incognito,
            };

            // TOKEN_ECONOMY: на приветствие агент отвечает КОРОТКИМ промптом без устава, а инструменты
            // ему не предлагаются (см. ConexyAgentRunner.ResolveToolsAsync) — иначе «привет» стоило бы
            // десятки тысяч токенов.
            var smallTalk = job.Attachments is not { Count: > 0 } && PromptEconomy.IsSmallTalk(job.Prompt);

            // ATTACHMENTS_ON_DEVICE: в десктоп-режиме файлы должны лежать на ПК в папке проекта, иначе
            // инструменты чтения их не видят, и агент начинает искать файл по всему диску (на реальной
            // задаче это заняло четверть часа и закончилось ничем).
            if (isAgent)
            {
                var note = await PrepareAttachmentNoteAsync(scope.ServiceProvider, job, taskToken);
                if (note is not null)
                    job = job with { AttachmentsNote = note };
            }

            // CONVERSATION_SERVICE: контекст строится ОДИН раз и используется и для запроса к
            // модели, и для записи хода — поэтому они не могут разойтись по chatId, userId или
            // режиму «продолжить».
            var modelPrompt = AttachmentText.ComposeUserMessage(job.Prompt, job.Attachments);
            // A retry of the unchanged, last saved prompt can come from another device without
            // the original bytes. Preserve its already extracted context, never another chat's.
            if (!job.Incognito && job.Attachments is not { Count: > 0 }
                && (job.Regenerate || !string.IsNullOrWhiteSpace(job.AssistantPrefix)))
            {
                var history = await conversation.GetHistoryAsync(job.UserId, job.ChatId, false, null, taskToken);
                modelPrompt = ResolveReplayPrompt(history, displayPrompt, modelPrompt);
            }

            var context = new ConversationContext(
                TaskId: job.TaskId,
                ChatId: job.ChatId,
                UserId: job.UserId,
                // PRODUCT_KNOWLEDGE / USER_CONTEXT / CONTENT_POLICY: чат-режимам дописываем описание самого
                // продукта (что умеет, какие тарифы), кто именно сейчас говорит с моделью и контент-политику
                // (базовую + кризисный блок с телефонами).
                // TOKEN_ECONOMY: агентские режимы (Coder/Cowork) идут автономным циклом и платят за каждый
                // блок на КАЖДОМ шаге. ContentPolicy/ProductKnowledge им не нужны — вместо них только
                // короткая строка про тариф пользователя (для честных ответов про лимиты).
                SystemPrompt: (phoneChat
                    ? BuildPhoneChatSystemPrompt(scope.ServiceProvider, job)
                    : isAgent
                    ? (smallTalk ? PromptEconomy.SmallTalkAgentPrompt : runner.GetSystemPrompt(job.ModelType))
                        + "\n\n" + Prompts.PromptFragments.AgentSafetyLine
                        + (smallTalk ? string.Empty : "\n\n" + Prompts.PromptFragments.AgentWorkStyle)
                        + "\n\n" + Prompts.PromptFragments.AudienceLine(job.IsAdmin, job.Tier)
                        + DesktopEnvironmentBlock(scope.ServiceProvider, job)
                        + PhoneEnvironmentBlock(scope.ServiceProvider, job)
                        + IslandBlock(job, smallTalk)
                    : BuildChatSystemPrompt(job)
                        + "\n\n" + Prompts.PromptFragments.ContentPolicy
                        + "\n\n" + Prompts.PromptFragments.ContentPolicyCrisis
                        + "\n\n" + Prompts.PromptFragments.ProductKnowledge
                        + "\n\n" + Prompts.PromptFragments.AudienceContext(job.IsAdmin, job.Tier))
                        + "\n\n" + BuildTariffBlock(scope.ServiceProvider),
                UserMessage: modelPrompt,
                DisplayUserMessage: string.Equals(displayPrompt, modelPrompt, StringComparison.Ordinal) ? null : displayPrompt,
                Incognito: job.Incognito,
                Attachments: job.Attachments,
                AssistantPrefix: job.AssistantPrefix,
                // CHAT_KIND_SYNC: добавлено 2026-09-23 — режим чата доезжает до записи истории.
                ChatKind: job.ChatKind,
                // HISTORY_REPLAY: добавлено 2026-09-24 — ревью M5.
                Regenerate: job.Regenerate,
                // TOKEN_ECONOMY: короткая реплика без личного запроса (и без вложений) идёт без
                // дорогих блоков контекста — персонализации, памяти и других чатов. На «привет»
                // агент больше не платит за них. См. PromptEconomy.
                PodDelegation: job.PodDelegation,
                AuxiliaryContext: !job.PodDelegation && (job.Attachments is { Count: > 0 }
                    || PromptEconomy.NeedsAuxiliaryContext(job.Prompt)));

            var outcome = TurnOutcome.Completed;
            var result = string.Empty;
            // WEB_DEVICE: diff ПК для истории, если ход упал.
            var failedDeviceDiff = string.Empty;

            try
            {
                // COWORK_REQUESTS: единица квоты Cowork — ЗАПУСК агента, поэтому запрос списывается
                // ЗДЕСЬ, до старта прогона, и атомарно с проверкой лимита. Раньше RecordRequestAsync
                // вызывался только для чата, и квота Cowork не расходовалась вообще; списание после
                // прогона было бы неверным (отмена/падение уже потратили бы запуск, а второй раз
                // списывать нельзя). Coder/Worker и legacy-токенный Cowork запросов не тратят.
                if (isAgent)
                {
                    var admission = await subscriptionService.AdmitAgentRunAsync(job.UserId, job.ModelType, taskToken);
                    if (admission.Kind == UsageDecisionKind.LimitExceeded)
                        throw new SafeUserFacingException(CoworkAdmissionLimitMessage);
                }

                // Materialize non-graphical attachments into the sandbox before the loop.
                // ATTACHMENT_ERRORS: failures are reported instead of being swallowed.
                // INCOGNITO_CHAT: изменено 2026-09-24 — ревью M7: только для агентов. У чат-моделей нет
                // инструментов, файлы на диске им не нужны (текст вложений уже в сообщении), а для
                // инкогнито-чатов эти файлы оставались на диске навсегда.
                IReadOnlyList<string> failedAttachments = isAgent
                    ? await _workspaceService.SaveAttachmentsAsync(job.ChatId, job.Attachments, taskToken)
                    : Array.Empty<string>();
                if (failedAttachments.Count > 0)
                {
                    await _hubContext.Clients.Group($"task_{job.TaskId}").SendAsync(
                        HubEvents.OnLog,
                        $"[Attachments] Не удалось сохранить в рабочую область: {string.Join(", ", failedAttachments)}. Файлы не будут доступны агенту.",
                        taskToken);
                }

                if (isAgent)
                {
                    // conexy-coder / conexy-cowork -> autonomous agent pipeline (tools; Maker-Checker for code).
                    var connection = job.UseDevice && job.RemoteApprovals
                        ? scope.ServiceProvider.GetService<Device.IDeviceToolBridge>()?.ActiveConnectionId(job.UserId) : null;
                    async Task DiagnosticsAsync(string? names)
                    {
                        if (connection == null) return;
                        try
                        {
                            using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(2));
                            await _hubContext.Clients.Client(connection).SendAsync(HubEvents.TaskDiagnostics,
                                job.TaskId, names, timeout.Token);
                        }
                        catch (Exception ex) { _logger.LogDebug(ex, "Desktop diagnostic lifecycle unavailable"); }
                    }
                    if (connection != null)
                        await DiagnosticsAsync(ConexyAI.Shared.DiagnosticFiles.ProtectedNames(job.Prompt));
                    try { result = await runner.RunLoopAsync(job, context, taskToken); }
                    finally { await DiagnosticsAsync(null); }

                    // WEB_DEVICE: добавлено 2026-10-18 — итоговый diff с ПК: в веб (OnDeviceDiff до OnCompleted) и в историю.
                    // PRESENTATION_SPLIT: в сохранённый ответ попадает только КОРОТКАЯ сводка (заголовок +
                    // список путей), полный патч остаётся в живом событии OnDeviceDiff. Текст модели не
                    // переписывается: сводка просто дописывается в конец (result — ответ раннера как есть).
                    result += await Device.DeviceTurnDiff.CollectAsync(scope.ServiceProvider, _hubContext, job, _logger, taskToken);

                    // GOAL: итог раунда запоминается для следующего раунда; на лимите цель блокируется.
                    if (job.GoalId is { } goalId && scope.ServiceProvider.GetService<IGoalService>() is { } goalService)
                    {
                        try
                        {
                            await goalService.FinalizeRoundAsync(goalId, result, taskToken);
                        }
                        catch (Exception ex)
                        {
                            _logger.LogWarning(ex, "Goal round finalization failed for {GoalId}.", goalId);
                        }
                    }

                    // PHONE_AGENT: ход чата через агентский цикл всё равно считается запросом чата.
                    if (phoneChat)
                        await subscriptionService.RecordRequestAsync(job.UserId, job.ModelType, taskToken);
                }
                else
                {
                    // Flash/Pro -> streaming dialog (Pro is the reasoning chat model and
                    // also powers the Socratic Students mode).
                    result = await StreamCompletionAsync(llmClient, conversation, context, webSearch, webPageFetcher, job, buffer, taskToken);

                    // SUBSCRIPTION_TIERS: добавлено 2026-09-17
                    // INCOGNITO_CHAT: limits still apply — incognito hides history, it is not a free pass.
                    await subscriptionService.RecordRequestAsync(job.UserId, job.ModelType, taskToken);
                }

                // Отмена до фиксации сохраняет привычный частичный ход. Сама фиксация уже
                // принятого результата не должна прерываться отключением клиента.
                taskToken.ThrowIfCancellationRequested();
            }
            catch (OperationCanceledException) when (workerToken.IsCancellationRequested)
            {
                outcome = TurnOutcome.Stopped;
                _logger.LogInformation("Task {TaskId} aborted due to host shutdown.", job.TaskId);

                // TASK_ORPHAN_RECOVERY: добавлено 2026-09-23 — раньше эта ветка только писала лог, и
                // строка задачи оставалась Running навсегда. Закрываем её здесь; жёсткое убийство
                // процесса (SIGKILL/OOM) эту ветку не пройдёт — его подбирает RecoverOrphanedTasksAsync.
                if (scope.ServiceProvider.GetService<AgentRestartStore>()?.Read(job.TaskId) != null)
                {
                    entity.Status = ConexyStatus.Pending;
                    await repository.SaveChangesAsync(CancellationToken.None);
                    return;
                }
                entity.Status = ConexyStatus.Failed;
                entity.Result = InterruptedByRestartMessage;
                entity.FinishedAt = DateTime.UtcNow;
                await repository.SaveChangesAsync(CancellationToken.None);

                try
                {
                    await _hubContext.Clients.Group($"task_{job.TaskId}").SendAsync(HubEvents.OnError, InterruptedByRestartMessage);
                }
                catch (Exception notifyEx)
                {
                    // Connections are usually already closed at this point; the client's watchdog
                    // reads the status from the task record after it reconnects.
                    _logger.LogDebug(notifyEx, "Could not notify task {TaskId} about the shutdown.", job.TaskId);
                }
            }
            catch (OperationCanceledException) when (taskToken.IsCancellationRequested)
            {
                // User-initiated stop. Partial content already streamed to the client stays
                // as-is; we only mark the entity stopped and notify the group.
                outcome = TurnOutcome.Stopped;
                _logger.LogInformation("Task {TaskId} stopped by user.", job.TaskId);

                entity.Status = ConexyStatus.Cancelled;
                entity.Result ??= "Generation stopped.";
                entity.FinishedAt = DateTime.UtcNow;
                await repository.SaveChangesAsync(CancellationToken.None);

                await _hubContext.Clients.Group($"task_{job.TaskId}").SendAsync(HubEvents.OnStopped, job.TaskId);
            }
            catch (Exception ex)
            {
                outcome = TurnOutcome.Failed;
                _logger.LogError(ex, "Failed to execute task {TaskId}", job.TaskId);
                var safeError = UserFacingError.From(ex);

                // WEB_DEVICE: и при ошибке веб должен увидеть, что уже изменено на ПК. В историю упавшего
                // хода тоже дописывается только короткая сводка (полный diff — в событии), а частичный
                // текст модели не обрезается.
                if (isAgent)
                    failedDeviceDiff = await Device.DeviceTurnDiff.CollectAsync(scope.ServiceProvider, _hubContext, job, _logger, CancellationToken.None);

                entity.Status = ConexyStatus.Failed;
                entity.Result = safeError;
                entity.FinishedAt = DateTime.UtcNow;
                await repository.SaveChangesAsync(CancellationToken.None);

                await _hubContext.Clients.Group($"task_{job.TaskId}").SendAsync(HubEvents.OnError, safeError);
            }
            finally
            {
                // CONVERSATION_SERVICE: сердце рефакторинга. Запись хода живёт ЗДЕСЬ, а не в каждой
                // ветке по отдельности, поэтому любой исход — завершение, остановка, ошибка —
                // сохраняет диалог, и любая будущая catch-ветка унаследует это автоматически.
                // Именно асимметрия «в одной ветке пишем, в другой забыли» дважды ломала контекст.
                try
                {
                    if (outcome == TurnOutcome.Completed)
                        await CommitSuccessfulTurnAsync(job, context, result, entity, repository);
                    else if (entity.Status != ConexyStatus.Pending)
                        await conversation.PersistTurnAsync(context, PartialAssistantText(runner, buffer) + failedDeviceDiff, outcome, CancellationToken.None);
                }
                catch (Exception persistEx)
                {
                    // Сбой записи истории не должен подменять исходную ошибку или остановку.
                    _logger.LogError(persistEx, "Failed to persist conversation turn for task {TaskId}.", job.TaskId);
                }
            }
        }
        catch (OperationCanceledException) when (workerToken.IsCancellationRequested)
        {
            // Cancellation arrived before the run path was entered (e.g. during setup).
        }
        catch (OperationCanceledException) when (taskToken.IsCancellationRequested)
        {
            // Stop requested before processing started — close the row and tell the client.
            _logger.LogInformation("Task {TaskId} stopped before processing started.", job.TaskId);
            await MarkStoppedBeforeStartAsync(job);
        }
        catch (Exception ex)
        {
            _logger.LogError(ex, "Failed to process task {TaskId}", job.TaskId);
            try { await _hubContext.Clients.Group($"task_{job.TaskId}").SendAsync(HubEvents.OnError, UserFacingError.From(ex)); } catch { }
        }
        finally
        {
            _cancellations.Release(job.TaskId);
            // Release the dedup guard once the task is fully processed (success, failure
            // or skipped) so a later request for the same session can enqueue again.
            _queueGuard.MarkCompleted(job.TaskId);
            // Drop the transient todo state so it does not accumulate on the long-lived worker.
            _todoService.Clear(job.TaskId);
            // COMMAND_CONFIRM: добавлено 2026-09-20
            // "Allow all for this session" must not survive into the next agent task — a fresh
            // run always starts by asking for confirmation again.
            _pendingActions.SetTaskAutoApproval(job.TaskId, false);
        }
    }

    private async Task CommitSuccessfulTurnAsync(ConexyJob job, ConversationContext context, string result,
        ConexyEntity entity, IConexyRepository repository)
    {
        // Отдельный DbContext: если запись истории упадёт, сломанная tracked-строка не
        // должна сорвать сохранение ответа в самой задаче. Не повторяем частично записанный ход.
        using var historyScope = _scopeFactory.CreateScope();
        var history = historyScope.ServiceProvider.GetRequiredService<IConversationService>();
        var storedResult = ConversationService.ComposeStoredText(job.AssistantPrefix, result).Replace("\0", string.Empty);
        var completed = false;
        try
        {
            await history.PersistTurnAsync(context, result, TurnOutcome.Completed, CancellationToken.None, async () =>
            {
                entity.Result = job.Incognito ? ConexyService.IncognitoPromptPlaceholder : storedResult;
                entity.Status = ConexyStatus.Completed;
                entity.FinishedAt = DateTime.UtcNow;
                await repository.SaveChangesAsync(CancellationToken.None);
                completed = true;

                _logger.LogInformation("Task {TaskId} committed with history; notifying clients.", job.TaskId);
                try
                {
                    await _hubContext.Clients.Group($"task_{job.TaskId}").SendAsync(HubEvents.OnCompleted,
                        new { TaskId = job.TaskId, Result = storedResult }, CancellationToken.None);
                }
                catch (Exception ex)
                {
                    // Reconnecting clients can read the durable result. Never downgrade it.
                    _logger.LogWarning(ex, "Completion event for task {TaskId} could not be delivered.", job.TaskId);
                }
                // PHONE_AGENT: «запустил задачу и выключил телефон»: push, если приложение не на экране.
                // Без ожидания: сбой push не должен задерживать или ронять уже закрытую задачу.
                var notifier = historyScope.ServiceProvider.GetService<Phone.IPhoneNotifier>();
                if (notifier is not null)
                {
                    var notifyJob = job;
                    var notifyText = result;
                    _ = Task.Run(async () =>
                    {
                        try
                        {
                            await notifier.NotifyCompletedAsync(
                                notifyJob.UserId, notifyJob.TaskId, notifyJob.ChatId, notifyText, notifyJob.Incognito, CancellationToken.None);
                        }
                        catch (Exception pushEx)
                        {
                            _logger.LogWarning("Completion push for task {TaskId} failed: {Error}.", notifyJob.TaskId, pushEx.GetType().Name);
                        }
                    }, CancellationToken.None);
                }
            });
        }
        catch (Exception ex) when (completed)
        {
            // Only auxiliary work (memory/title scheduling) can remain after this point.
            _logger.LogWarning(ex, "Post-completion work failed for task {TaskId}.", job.TaskId);
        }
        catch (Exception ex)
        {
            _logger.LogError(ex, "Failed to commit conversation for task {TaskId}.", job.TaskId);
            const string historyError = "Не удалось подтвердить сохранение диалога.";
            entity.Status = ConexyStatus.Failed;
            entity.FinishedAt = DateTime.UtcNow;
            entity.Result = job.Incognito ? historyError : historyError + "\n\n" + storedResult;
            await repository.SaveChangesAsync(CancellationToken.None);
            await _hubContext.Clients.Group($"task_{job.TaskId}").SendAsync(HubEvents.OnError, historyError);
        }
    }

    // STOP_CONFIRM: добавлено 2026-09-24 — задача остановлена до старта: строка закрывается как
    // Cancelled (раньше оставалась Pending навсегда), клиент получает OnStopped.
    private async Task MarkStoppedBeforeStartAsync(ConexyJob job)
    {
        try
        {
            using var scope = _scopeFactory.CreateScope();
            var repository = scope.ServiceProvider.GetRequiredService<IConexyRepository>();
            var entity = await repository.GetByIdAsync(job.TaskId, CancellationToken.None);
            if (entity is not null && entity.Status is ConexyStatus.Pending or ConexyStatus.Running)
            {
                entity.Status = ConexyStatus.Cancelled;
                entity.Result ??= "Generation stopped.";
                entity.FinishedAt = DateTime.UtcNow;
                await repository.SaveChangesAsync(CancellationToken.None);
            }
        }
        catch (Exception ex)
        {
            _logger.LogWarning(ex, "Could not close task {TaskId} stopped before it started.", job.TaskId);
        }

        try { await _hubContext.Clients.Group($"task_{job.TaskId}").SendAsync(HubEvents.OnStopped, job.TaskId); } catch { }
    }

    private async Task<string> StreamCompletionAsync(
        IConexyLlmClient llmClient,
        IConversationService conversation,
        ConversationContext context,
        IWebSearchService webSearch,
        IWebPageFetcher webPageFetcher,
        ConexyJob job,
        TurnBuffer buffer,
        CancellationToken ct)
    {
        // web_search is available to flash/pro only when the Smart Search toggle is on.
        // USER_LINKS: ссылка в сообщении включает чтение страниц даже с выключенным умным поиском —
        // пользователь не должен включать тумблер, чтобы агент посмотрел присланный адрес.
        IReadOnlyList<string> links = job.ModelType.IsAgent() ? [] : WebLinks.Extract(job.Prompt);
        var linkReading = links.Count > 0;
        var searchEnabled = (!job.ModelType.IsAgent() && job.SmartSearch) || linkReading;

        // CONVERSATION_SERVICE: system prompt, memory facts, prior turns, the current user message
        // and the resumed-answer prefix are all assembled by the shared service now. This method
        // no longer knows how history works — which is what keeps it from drifting again.
        var messages = await conversation.BuildRequestAsync(context, ct);
        if (!job.ModelType.IsAgent() && job.SmartSearch)
        {
            messages.Insert(1, new("system", Prompts.PromptFragments.SmartSearch));
        }
        if (linkReading)
        {
            messages.Insert(1, new("system", Prompts.PromptFragments.UserLinks(links)));
        }

        // Flash never reasons. Pro reasons only when the Thinking toggle is on — in students mode too:
        // study mode now exposes the same toggle, so it must actually drive the depth instead of being
        // forced on. STUDENTS_REASONING: previously this read `job.Thinking || job.StudentsMode`, which
        // hard-coded "high" for every students request and made the toggle a no-op there.
        var reasoningEffort = job.ModelType == ConexyModelType.ConexyV1Pro && job.Thinking
            ? "high"
            : null;

        var group = _hubContext.Clients.Group($"task_{job.TaskId}");

        // Smart Search (flash/pro only): give the model the web_search tool and run a small
        // tool-calling loop. conexy-coder already has web_search unconditionally via the runner.
        string result;
        if (searchEnabled)
        {
            result = await SearchAwareCompletionAsync(llmClient, webSearch, webPageFetcher, job, messages, reasoningEffort, links, group, ct);
        }
        else
        {
            var builder = new StringBuilder();
            var truncated = false;

            // PARTIAL_TURN_PERSIST: добавлено 2026-09-22 — если пользователь остановит генерацию,
            // исключение разматывает стек и локальный builder теряется. Сохраняем то, что уже
            // успело прийти, чтобы ход всё равно попал в историю чата.
            try
            {
                // USER_QUESTIONS: чат тоже умеет спрашивать человека (ask_user с вариантами): карточка
                // та же, что у агента, ответ возвращается tool-результатом в том же ходу.
                var chatTools = new List<object> { AgentToolCatalog.AskUserSchema };
                for (var round = 0; round < MaxChatQuestionRounds; round++)
                {
                    var roundStart = builder.Length;
                    // LENGTH_CONTINUE: обрыв по лимиту вывода дописывается продолжением внутри helper'а.
                    var (toolCalls, roundTruncated, _) = await StreamWithLengthContinuationAsync(
                        llmClient, messages, job, reasoningEffort, chatTools, toolChoice: null, builder, group, ct);
                    truncated = roundTruncated;
                    if (toolCalls is null || toolCalls.Count == 0)
                        break;

                    var roundText = builder.ToString(roundStart, builder.Length - roundStart);
                    messages.Add(new ChatMessage("assistant", roundText.Length > 0 ? roundText : null, toolCalls));
                    foreach (var call in toolCalls)
                        messages.Add(new ChatMessage(Role: "tool", Content: await AnswerChatToolAsync(job, call, ct), ToolCallId: call.Id));
                }
            }
            catch (OperationCanceledException)
            {
                buffer.PartialChatText = builder.ToString();
                throw;
            }

            // Surface a truncation instead of silently returning an empty/partial answer.
            if (truncated)
            {
                var note = "\n\n[Ответ оборван: достигнут лимит токенов модели]";
                builder.Append(note);
                await group.SendAsync(HubEvents.OnContentToken, note, ct);
            }

            result = builder.ToString();
        }

        // Persist the completed turn so the next message in this chat includes it.
        // CONVERSATION_SERVICE: the history is written by the caller's finally, once, for every
        // outcome — this method only produces the text.
        return result;
    }

    // USER_QUESTIONS: сколько раундов «вопрос → ответ человека» разрешено одному ходу чата.
    private const int MaxChatQuestionRounds = 4;

    // USER_QUESTIONS: ответ на вызов ask_user из чата: вопрос уходит в общий стор, ответ человека
    // возвращается модели tool-результатом. Прочие вызовы в чате недоступны.
    private async Task<string> AnswerChatToolAsync(ConexyJob job, LlmToolCall call, CancellationToken ct)
    {
        if (call.Function.Name != "ask_user")
            return "Этот инструмент в этом режиме недоступен.";
        if (_userQuestions is null)
            return "ask_user сейчас недоступен.";

        string? question = null;
        var options = Array.Empty<string>();
        try
        {
            using var document = System.Text.Json.JsonDocument.Parse(
                string.IsNullOrWhiteSpace(call.Function.Arguments) ? "{}" : call.Function.Arguments);
            if (document.RootElement.TryGetProperty("question", out var q) && q.ValueKind == System.Text.Json.JsonValueKind.String)
                question = q.GetString();
            if (document.RootElement.TryGetProperty("options", out var o) && o.ValueKind == System.Text.Json.JsonValueKind.Array)
                options = o.EnumerateArray()
                    .Where(e => e.ValueKind == System.Text.Json.JsonValueKind.String)
                    .Select(e => e.GetString()!)
                    .Take(6)
                    .ToArray();
        }
        catch (System.Text.Json.JsonException)
        {
            return "ask_user requires valid JSON arguments with 'question'.";
        }

        if (string.IsNullOrWhiteSpace(question))
            return "ask_user requires 'question'.";
        var answer = await _userQuestions.AskAsync(job.UserId, job.TaskId, question, options, ct);
        return answer is null
            ? "Пользователь не ответил. Заверши ход, описав, что нужно уточнить."
            : $"Ответ пользователя: {answer}";
    }

    // LENGTH_CONTINUE: добавлено 2026-12-15 — единая догенерация ответа, оборванного лимитом вывода
    // модели, для всех чат-путей (обычный чат, раунды умного поиска, финальный раунд). Каждая промежуточная
    // попытка кладётся в историю целиком как assistant-ход, затем модель получает инструкцию продолжить
    // ровно с места обрыва. content — общий буфер хода: при отмене пользователем в нём остаётся всё
    // уже написанное (PARTIAL_TURN_PERSIST).
    private async Task<(List<LlmToolCall>? ToolCalls, bool Truncated, string Reasoning)> StreamWithLengthContinuationAsync(
        IConexyLlmClient llmClient,
        List<ChatMessage> messages,
        ConexyJob job,
        string? reasoningEffort,
        List<object>? tools,
        string? toolChoice,
        StringBuilder content,
        IClientProxy group,
        CancellationToken ct)
    {
        for (var attempt = 0; ; attempt++)
        {
            var attemptText = new StringBuilder();
            var reasoning = new StringBuilder();
            List<LlmToolCall>? toolCalls = null;
            var truncated = false;

            await foreach (var delta in llmClient.StreamChatAsync(
                messages, job.ModelType, reasoningEffort, tools, toolChoice, job.TaskId, ct))
            {
                // FLASH_NO_THINKING: reasoning пересылаем только когда режим реально рассуждает
                // (Pro с включённым тумблером). Flash не думает — даже если апстрим пришлёт
                // reasoning-токены, пользователь их не увидит.
                if (reasoningEffort is not null && !string.IsNullOrEmpty(delta.Reasoning))
                {
                    reasoning.Append(delta.Reasoning);
                    await group.SendAsync(HubEvents.OnThinkingToken, delta.Reasoning, ct);
                }

                if (!string.IsNullOrEmpty(delta.Content))
                {
                    attemptText.Append(delta.Content);
                    content.Append(delta.Content);
                    await group.SendAsync(HubEvents.OnContentToken, delta.Content, ct);
                }

                if (delta.ToolCalls is { Count: > 0 })
                {
                    toolCalls = delta.ToolCalls;
                }

                if (delta.FinishReason == "length")
                {
                    truncated = true;
                }
            }

            // Оборванный ход с вызовами инструментов текстом не продолжаем: аргументы вызова обрезаны,
            // их обработает обычный путь ошибок инструментов. Бюджет продолжений исчерпан — отдаём
            // как есть, вызывающий покажет приписку об обрыве.
            if (!truncated || toolCalls is { Count: > 0 } || attempt >= Prompts.PromptFragments.MaxLengthContinuations)
            {
                return (toolCalls, truncated, reasoning.ToString());
            }

            messages.Add(new ChatMessage("assistant", attemptText.ToString()));
            messages.Add(new ChatMessage("system", Prompts.PromptFragments.LengthContinue));
            _logger.LogWarning(
                "Chat turn truncated by output limit; continuing generation {Attempt}/{Max}. task={TaskId}",
                attempt + 1, Prompts.PromptFragments.MaxLengthContinuations, job.TaskId);
            await group.SendAsync(HubEvents.OnLog,
                $"[Length] Ответ оборван лимитом вывода — дописываю продолжение ({attempt + 1}/{Prompts.PromptFragments.MaxLengthContinuations}).", ct);
        }
    }

    // CONVERSATION_SERVICE: добавлено 2026-09-23
    //
    // Здесь раньше жили два метода записи истории: PersistTurnAsync (только успешный путь) и
    // PersistInterruptedTurnAsync (стоп/ошибка). Оба удалены — запись теперь ОДНА и находится в
    // finally вызывающего, внутри ConversationService. Именно это дублирование и породило два
    // инцидента с потерей контекста: ветки расходились, и одна из них забывала запись.

    /// <summary>
    /// System prompt for the dialog paths (chat / students). The coder path takes its prompt from
    /// the agent runner instead. The durable-memory block is appended by
    /// <see cref="IConversationService.BuildRequestAsync"/>, so it is not added here.
    /// </summary>
    /// <summary>
    /// ATTACHMENTS_ON_DEVICE: куда положены вложения этого хода. Для десктоп-прогона файлы пишутся на
    /// ПК через мост устройства (файловые инструменты работают там), для серверного — остаются в рабочей
    /// папке чата (их сохраняет вызывающий код). Возвращает текст для модели с точными именами.
    /// </summary>
    private async Task<string?> PrepareAttachmentNoteAsync(IServiceProvider services, ConexyJob job, CancellationToken ct)
    {
        // ATTACHMENT_MEDIA: картинки идут модели отдельными image-блоками, а не как файлы для
        // read_document_file; раньше фото без image-MIME (Android: application/octet-stream) попадало
        // в эту заметку как документ, и агент пытался читать его текстом.
        var files = job.Attachments?.Where(a =>
            !string.IsNullOrWhiteSpace(a.FileName) && !AttachmentMedia.IsImage(a)).ToList();
        if (files is not { Count: > 0 }) return null;

        var placed = new List<string>();
        if (job.UseDevice)
        {
            var bridge = services.GetService<Device.IDeviceToolBridge>();
            if (bridge?.IsOnline(job.UserId) != true)
                return null; // устройство не подключено — серверный сценарий останется как есть

            foreach (var file in files)
            {
                if (string.IsNullOrWhiteSpace(file.ContentBase64)) continue;
                var name = System.IO.Path.GetFileName(file.FileName!);
                try
                {
                    var args = System.Text.Json.JsonSerializer.Serialize(new
                    {
                        path = name,
                        content_base64 = file.ContentBase64,
                        overwrite = true,
                    });
                    var saved = await bridge.ExecuteAsync(job.UserId, job.TaskId, "file_write_bytes", args, ct,
                        job.DeviceProjectId, job.RemoteApprovals);
                    if (saved.IsError)
                    {
                        _logger.LogWarning("Attachment {Name} was not written to the device: {Error}", name, saved.Output);
                        continue;
                    }
                    placed.Add(name);
                }
                catch (Exception ex) when (ex is not OperationCanceledException || !ct.IsCancellationRequested)
                {
                    _logger.LogWarning(ex, "Attachment {Name} was not written to the device.", name);
                }
            }
        }
        else
        {
            placed.AddRange(files.Select(f => System.IO.Path.GetFileName(f.FileName!)));
        }

        if (placed.Count == 0) return null;
        return "Вложения пользователя уже лежат в рабочей папке под исходными именами: " +
               string.Join(", ", placed.Select(n => "«" + n + "»")) +
               ". Читай их сразу по этим именам (file_read, read_document_file или \"view\"). " +
               "Не ищи файл по системе (glob/workspace_list_files по всему диску), не спрашивай путь и не проси прислать заново.";
    }

    private static string BuildChatSystemPrompt(ConexyJob job)
    {
        var systemPrompt = job.StudentsMode
            ? StudentsSystemPrompt
            : ChatSystemPrompt;

        // ARTIFACTS: добавлено 2026-09-24 — ТЗ 2, §1–2: интерактивные артефакты, Mermaid и LaTeX
        // рендерятся на клиенте во всех режимах чата, поэтому модель знает об этих форматах и здесь.
        systemPrompt += "\n\n" + Prompts.PromptFragments.Artifacts + "\n\n" + Prompts.PromptFragments.RichFormatting;

        // PREFIX_CACHE: текущую дату сюда НЕ добавляем — она волатильна и живёт в изменяемом system-блоке
        // (ConversationService.BuildRequestAsync), чтобы стабильный устав и схемы инструментов кэшировались.
        return systemPrompt;
    }

    /// <summary>
    /// The assistant text to store for a turn that did not complete: the chat path keeps its
    /// buffer in a field, the agent path exposes everything it streamed on the runner.
    /// </summary>
    private static string PartialAssistantText(IConexyAgentRunner runner, TurnBuffer buffer) =>
        string.IsNullOrWhiteSpace(buffer.PartialChatText) ? runner.PartialOutput : buffer.PartialChatText;

    private async Task<string> SearchAwareCompletionAsync(
        IConexyLlmClient llmClient,
        IWebSearchService webSearch,
        IWebPageFetcher webPageFetcher,
        ConexyJob job,
        List<ChatMessage> messages,
        string? reasoningEffort,
        IReadOnlyList<string> links,
        IClientProxy group,
        CancellationToken ct)
    {
        var tools = new List<object> { WebSearchTool.Schema() };
        if (links.Count > 0)
            tools.Add(FetchWebPageTool.Schema());
        // USER_QUESTIONS: умный поиск тоже может уточнить у человека, а не угадывать.
        tools.Add(AgentToolCatalog.AskUserSchema);

        // SMART_SEARCH_FORCE: если вопрос про свежие/версионные/рыночные факты — первый раунд
        // принудительно ищет, чтобы модель не ответила из памяти (и не отрицала существование новинки).
        var forceSearch = Prompts.PromptFragments.RequiresFreshInfo(job.Prompt);
        // USER_LINKS: если сообщение — это в основном ссылка, первый раунд обязан открыть её.
        var forceLink = links.Count > 0 && WebLinks.IsLinkFocused(job.Prompt);
        if (forceSearch)
        {
            _logger.LogInformation("Smart search: forcing web_search on the first round [task {TaskId}].", job.TaskId);
        }
        else if (forceLink)
        {
            _logger.LogInformation("User links: forcing a page fetch on the first round [task {TaskId}].", job.TaskId);
        }

        for (var round = 0; round < MaxSearchRounds; round++)
        {
            ct.ThrowIfCancellationRequested();
            var toolChoice = round == 0 && (forceSearch || forceLink) ? "required" : "auto";

            var content = new StringBuilder();

            // Stream the round so answer tokens reach the client incrementally (and
            // reasoning stays streamed), while still capturing any tool_calls the model
            // requests. Tool-call turns produce no content — only a ToolCalls delta.
            // LENGTH_CONTINUE: обрыв по лимиту вывода дописывается продолжением внутри helper'а.
            var (toolCalls, truncated, reasoningText) = await StreamWithLengthContinuationAsync(
                llmClient, messages, job, reasoningEffort, tools, toolChoice, content, group, ct);

            _logger.LogInformation(
                "SearchAware round {Round} [task {TaskId}]: toolCalls={ToolCallCount} textLen={TextLen}",
                round, job.TaskId, toolCalls?.Count ?? 0, content.Length);

            // Record the assistant turn (content and/or tool calls) for the next round.
            messages.Add(new ChatMessage(
                Role: "assistant",
                Content: content.Length > 0 ? content.ToString() : null,
                ToolCalls: toolCalls,
                ReasoningContent: reasoningText.Length > 0 ? reasoningText : null));

            if (truncated)
            {
                var note = "\n\n[Ответ оборван: достигнут лимит токенов модели]";
                content.Append(note);
                await group.SendAsync(HubEvents.OnContentToken, note, ct);
            }

            if (toolCalls is null || toolCalls.Count == 0)
            {
                return content.ToString();
            }

            foreach (var toolCall in toolCalls)
            {
                if (toolCall.Function.Name == WebSearchTool.Name)
                {
                    var query = ParseSearchQuery(toolCall.Function.Arguments);
                    // H3: the query is the user's text — only its length is logged.
                    _logger.LogInformation("SearchAware tool_call [task {TaskId}]: name={Name} queryChars={QueryChars}", job.TaskId, toolCall.Function.Name, query.Length);

                    await group.SendAsync(HubEvents.SearchStatus, new SearchStatusEvent { Status = "searching", Query = query }, ct);
                    var result = await webSearch.SearchAsync(query, ct);
                    await group.SendAsync(HubEvents.SearchStatus, new SearchStatusEvent { Status = "completed", Query = query }, ct);
                    _logger.LogInformation("SearchAware search result [task {TaskId}]: success={Success} outputLen={OutputLen}", job.TaskId, result.Success, result.Output?.Length ?? 0);

                    messages.Add(new ChatMessage(Role: "tool", Content: result.Output, ToolCallId: toolCall.Id));
                    continue;
                }

                if (toolCall.Function.Name == FetchWebPageTool.Name)
                {
                    var url = ParseStringArgument(toolCall.Function.Arguments, "url");
                    var maxChars = ParseIntArgument(toolCall.Function.Arguments, "max_chars");
                    await group.SendAsync(HubEvents.SearchStatus, new SearchStatusEvent { Status = "searching", Query = url }, ct);
                    var page = string.IsNullOrWhiteSpace(url)
                        ? new WebPageFetchResult(WebPageFetchStatus.PageError, "fetch_web_page requires a 'url'.", "bad_url")
                        : await webPageFetcher.FetchAsync(url, maxChars, ct);
                    await group.SendAsync(HubEvents.SearchStatus, new SearchStatusEvent { Status = "completed", Query = url }, ct);
                    _logger.LogInformation("SearchAware fetch [task {TaskId}]: success={Success} outputLen={OutputLen}", job.TaskId, page.Success, page.Output?.Length ?? 0);

                    messages.Add(new ChatMessage(Role: "tool", Content: page.Output, ToolCallId: toolCall.Id));
                    continue;
                }

                // USER_QUESTIONS: вопрос человека обслуживает общий стор (карточка в вебе/приложении).
                if (toolCall.Function.Name == "ask_user")
                {
                    messages.Add(new ChatMessage(Role: "tool", Content: await AnswerChatToolAsync(job, toolCall, ct), ToolCallId: toolCall.Id));
                    continue;
                }

                // Неизвестный вызов всё равно должен получить ответ, иначе следующий раунд
                // падает на несогласованном наборе tool_calls/tool-сообщений.
                messages.Add(new ChatMessage(Role: "tool", Content: "Этот инструмент в этом режиме недоступен.", ToolCallId: toolCall.Id));
            }
        }

        // The model kept searching without finalising; force a final answer (streamed).
        messages.Add(new ChatMessage("system", "Stop searching and answer the user with what you have."));
        var finalBuilder = new StringBuilder();
        // LENGTH_CONTINUE: финальный ответ тоже дописывается, если оборван лимитом вывода.
        var (_, finalTruncated, _) = await StreamWithLengthContinuationAsync(
            llmClient, messages, job, reasoningEffort, tools, "auto", finalBuilder, group, ct);
        if (finalTruncated)
        {
            var note = "\n\n[Ответ оборван: достигнут лимит токенов модели]";
            finalBuilder.Append(note);
            await group.SendAsync(HubEvents.OnContentToken, note, ct);
        }
        return finalBuilder.ToString();
    }

    private static string ParseSearchQuery(string argumentsJson) =>
        ParseStringArgument(argumentsJson, "query");

    private static string ParseStringArgument(string argumentsJson, string name)
    {
        try
        {
            using var doc = System.Text.Json.JsonDocument.Parse(argumentsJson);
            if (doc.RootElement.TryGetProperty(name, out var value) && value.ValueKind == System.Text.Json.JsonValueKind.String)
                return value.GetString() ?? string.Empty;
        }
        catch (System.Text.Json.JsonException)
        {
            // Best-effort; the service rejects an empty value downstream.
        }
        return string.Empty;
    }

    private static int? ParseIntArgument(string argumentsJson, string name)
    {
        try
        {
            using var doc = System.Text.Json.JsonDocument.Parse(argumentsJson);
            if (doc.RootElement.TryGetProperty(name, out var value) && value.ValueKind == System.Text.Json.JsonValueKind.Number
                && value.TryGetInt32(out var number))
                return number;
        }
        catch (System.Text.Json.JsonException)
        {
            // Ignore malformed optional arguments; the fetcher applies its default.
        }
        return null;
    }
}