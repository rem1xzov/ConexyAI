using System.Text;
using ConexyAI.Configuration;
using ConexyAI.DbContext;
using ConexyAI.Extensions;
using ConexyAI.Hub;
using ConexyAI.Repository;
using ConexyAI.Service;
using ConexyAI.Service.Auth;
// EMAIL_VERIFICATION: добавлено 2026-09-24
using ConexyAI.Service.Email;
// YOOKASSA: добавлено 2026-09-27 — приём платежей.
using ConexyAI.Service.Payments;
using Microsoft.AspNetCore.Authentication.JwtBearer;
using Microsoft.AspNetCore.SignalR;
using Microsoft.EntityFrameworkCore;
using Microsoft.IdentityModel.Tokens;
using Microsoft.Extensions.Options;
using Microsoft.OpenApi.Models;

var builder = WebApplication.CreateBuilder(args);

// ATTACHMENT_SIZE_LIMIT: добавлено 2026-09-22 — base64-вложения едут в JSON-теле /api/conexy/run,
// поэтому несколько фото упираются в дефолтные 30MB Kestrel раньше, чем сработает
// [RequestSizeLimit] на экшене. Держать в синхроне с атрибутом контроллера (55MB) и с
// client_max_body_size в frontend/nginx.conf.
const long MaxUploadBodyBytes = 60_000_000;
builder.WebHost.ConfigureKestrel(options =>
{
    options.Limits.MaxRequestBodySize = MaxUploadBodyBytes;
});

builder.Services.AddControllers();
builder.Services.AddEndpointsApiExplorer();
// SIGNALR_KEEPALIVE: добавлено 2026-09-22 — параметры заданы явно и согласованы с таймаутами
// прокси (nginx.conf: proxy_read_timeout 3600s для /hubs/). Причина: во время долгой
// задачи агента соединение рвалось само по себе. Две конкретные причины:
//   * дефолтный ClientTimeoutInterval = 30s — если вкладка браузера в фоне, JS-таймеры, включая
//     клиентский keep-alive, троттлятся до ~1 раза в минуту, и сервер считал клиента мёртвым;
//   * 15s keep-alive гарантирует, что ни nginx, ни сеть не увидят idle-соединение.
builder.Services.AddSignalR(options =>
{
    options.KeepAliveInterval = TimeSpan.FromSeconds(15);
    // Must stay >= 2x KeepAliveInterval; 120s tolerates background-tab timer throttling.
    options.ClientTimeoutInterval = TimeSpan.FromSeconds(120);
    // DESKTOP_AGENT: десктоп возвращает результаты инструментов (вывод bash до 30 тыс. символов, файлы, скриншоты)
    // через хаб. С дефолтным лимитом 32 КБ любой большой вывод рвал соединение — «bash отваливается».
    options.MaximumReceiveMessageSize = 16 * 1024 * 1024;
    // SIGNALR_LIVE_REVOCATION: фильтр обязан быть добавлен в HubOptions. Обычная DI-регистрация
    // IHubFilter (AddSingleton<IHubFilter, …>) SignalR НЕ видит — тогда пер-вызовная проверка отзыва
    // молча не работает и остаётся только 30-секундный сторож соединения.
    options.AddFilter<ConexyHubFilter>();
});
// SIGNALR_LIVE_REVOCATION: реестр живых соединений для logout/revoke; сам фильтр — в HubOptions.
builder.Services.AddSingleton<ConexyHubConnections>();
// STREAM_SCOPE_TAG: добавлено 2026-09-24 — ревью H6: каждое событие группы task_{id} несёт {id}
// последним аргументом, чтобы клиент раскладывал поток по своим ходам (см. ScopeTaggingHubContext).
builder.Services.AddSingleton<Microsoft.AspNetCore.SignalR.IHubContext<ConexyHub>, ScopeTaggingHubContext>();

// CORS: the production frontend is served from https://conexyai.ru and https://conexy.ru
// (both, plus www — see ProductDomains) by nginx and calls the API same-origin via the /api +
// /hubs proxy, so CORS mainly matters for the local Vite dev server. We intentionally avoid
// AllowAnyOrigin() + AllowCredentials() (insecure).
builder.Services.AddCors(options =>
{
    options.AddPolicy("AllowFrontend", policy =>
    {
        policy.SetIsOriginAllowed(origin =>
        {
            // Production origins: both domains are first-class hosts of the same app.
            if (ProductDomains.IsKnownOrigin(origin))
                return true;

            // Local development only: allow any localhost/127.0.0.1 origin (Vite dev server).
            return builder.Environment.IsDevelopment()
                && (origin.StartsWith("http://localhost:", StringComparison.OrdinalIgnoreCase)
                    || origin.StartsWith("http://127.0.0.1:", StringComparison.OrdinalIgnoreCase));
        })
        .AllowAnyHeader()
        .AllowAnyMethod()
        .AllowCredentials();
    });
});

// Swagger (OpenAPI) with JWT bearer support for interactive testing.
builder.Services.AddSwaggerGen(options =>
{
    options.SwaggerDoc("v1", new OpenApiInfo
    {
        Title = "ConexyAI API",
        Version = "v1",
        Description = "Autonomous AI agent platform. Authenticate via the Authorize button using a JWT from /api/auth/dev-token (development only)."
    });

    options.AddSecurityDefinition("Bearer", new OpenApiSecurityScheme
    {
        Name = "Authorization",
        Type = SecuritySchemeType.Http,
        Scheme = "bearer",
        BearerFormat = "JWT",
        In = ParameterLocation.Header,
        Description = "Enter 'Bearer' [space] and then your token."
    });

    options.AddSecurityRequirement(new OpenApiSecurityRequirement
    {
        {
            new OpenApiSecurityScheme
            {
                Reference = new OpenApiReference
                {
                    Type = ReferenceType.SecurityScheme,
                    Id = "Bearer"
                }
            },
            Array.Empty<string>()
        }
    });
});

builder.Services.AddDbContext<DbConexy>(options =>
        options.UseNpgsql(builder.Configuration.GetConnectionString("DefaultConnection")));

// Options bound from appsettings.json (single source of truth for upstream mapping).
builder.Services.Configure<AiUpstreamOptions>(builder.Configuration.GetSection(AiUpstreamOptions.SectionName));
// AGENT_PROXY: исходящий прокси для чтения страниц и браузера агента (AgentProxy__Url / AGENT_PROXY_URL).
builder.Services.Configure<ConexyAI.Configuration.AgentProxyOptions>(builder.Configuration.GetSection(ConexyAI.Configuration.AgentProxyOptions.SectionName));
builder.Services.Configure<JwtOptions>(builder.Configuration.GetSection(JwtOptions.SectionName));
builder.Services.Configure<GitHubOptions>(builder.Configuration.GetSection(GitHubOptions.SectionName));
// GITHUB_OAUTH: добавлено 2026-09-19
builder.Services.Configure<GitHubOAuthOptions>(options =>
{
    builder.Configuration.GetSection(GitHubOAuthOptions.SectionName).Bind(options);
    // Client credentials are injected via environment variables (never committed).
    options.ClientId = builder.Configuration[GitHubOAuthOptions.ClientIdEnvVar] ?? options.ClientId;
    options.ClientSecret = builder.Configuration[GitHubOAuthOptions.ClientSecretEnvVar] ?? options.ClientSecret;
});
builder.Services.Configure<WorkspaceOptions>(builder.Configuration.GetSection(WorkspaceOptions.SectionName));
builder.Services.Configure<WebSearchOptions>(builder.Configuration.GetSection(WebSearchOptions.SectionName));
builder.Services.Configure<AgentOptions>(builder.Configuration.GetSection(AgentOptions.SectionName));
// MCP: добавлено 2026-10-04 — удалённые MCP-серверы (Streamable HTTP).
builder.Services.Configure<McpOptions>(builder.Configuration.GetSection(McpOptions.SectionName));
builder.Services.Configure<SpeechKitOptions>(builder.Configuration.GetSection(SpeechKitOptions.SectionName));
// LOCAL_STT: добавлено 2026-12-07 — self-hosted STT (Whisper.net) на случай, когда SpeechKit-ключей нет.
builder.Services.Configure<LocalSpeechOptions>(builder.Configuration.GetSection(LocalSpeechOptions.SectionName));
// DANGEROUS_CMD_CONFIRM: добавлено 2026-09-17
builder.Services.Configure<DangerousCommandOptions>(builder.Configuration.GetSection(DangerousCommandOptions.SectionName));
// SUBSCRIPTION_TIERS: добавлено 2026-09-17
builder.Services.Configure<SubscriptionLimitsOptions>(builder.Configuration.GetSection(SubscriptionLimitsOptions.SectionName));
builder.Services.PostConfigure<SubscriptionLimitsOptions>(options => MaxPlanConfiguration.Apply(builder.Configuration, options));
builder.Services.Configure<MemoryOptions>(builder.Configuration.GetSection(MemoryOptions.SectionName));
// CONVERSATION_SERVICE: добавлено 2026-09-23 — глубина истории — одна настройка на все пути.
builder.Services.Configure<ConversationOptions>(builder.Configuration.GetSection(ConversationOptions.SectionName));
// RAG: добавлено 2026-09-17
builder.Services.Configure<RagOptions>(builder.Configuration.GetSection(RagOptions.SectionName));
// SANDBOX: добавлено 2026-09-17
builder.Services.Configure<SandboxOptions>(builder.Configuration.GetSection(SandboxOptions.SectionName));
builder.Services.Configure<PreviewOptions>(builder.Configuration.GetSection(PreviewOptions.SectionName));
// EMAIL_VERIFICATION: добавлено 2026-09-24 — SMTP для писем с кодом подтверждения. Пароль
// приложения приходит ТОЛЬКО из окружения (SMTP_PASSWORD), в appsettings.json его нет и не должно
// быть: конфиг лежит в репозитории и в образе.
builder.Services.Configure<SmtpOptions>(options =>
{
    builder.Configuration.GetSection(SmtpOptions.SectionName).Bind(options);
    // EMAIL_VERIFICATION: пароль приходит одним из двух путей — напрямую переменной SMTP_PASSWORD
    // либо как Smtp__Password (именно так его передаёт docker-compose.prod.yml, где он биндится в
    // Smtp:Password). Раньше эта строка безусловно затирала уже привязанное значение пустой строкой,
    // потому что в контейнере переменной SMTP_PASSWORD нет — и почта навсегда считалась
    // ненастроенной (регистрация отвечала 503 email_not_configured). Берём то, что реально задано.
    if (string.IsNullOrWhiteSpace(options.Password))
        options.Password = builder.Configuration[SmtpOptions.PasswordEnvVar] ?? "";
});
// LEGAL_DOCS: добавлено 2026-09-26 — реквизиты оператора для публичных правовых документов.
// Приходят из окружения (Operator__Name, Operator__Inn, …), чтобы не попадать в репозиторий, образ
// и JS-бандл сайта; в appsettings.json лежат только пустые значения.
builder.Services.Configure<OperatorSettings>(builder.Configuration.GetSection(OperatorSettings.SectionName));
// LEGAL_DOCS: даты публикации/обновления документов не являются персональными данными, поэтому пустые
// Operator__PublishedAt / Operator__UpdatedAt заполняем версией документов (LegalPolicy.CurrentVersion):
// сайт всегда показывает актуальную дату, а на сервере не нужно держать ещё две переменные. Явно
// заданное в окружении значение по-прежнему имеет приоритет и при пересборке правовых текстов
// должно быть синхронизировано с LegalPolicy.CurrentVersion.
builder.Services.PostConfigure<OperatorSettings>(options =>
{
    if (string.IsNullOrWhiteSpace(options.PublishedAt)) options.PublishedAt = LegalPolicy.CurrentVersion;
    if (string.IsNullOrWhiteSpace(options.UpdatedAt)) options.UpdatedAt = LegalPolicy.CurrentVersion;
});
// YOOKASSA: добавлено 2026-09-27 — приём платежей. shopId и секретный ключ приходят из окружения
// (YooKassa__ShopId / YooKassa__SecretKey); в appsettings.json они пустые, потому что конфиг лежит
// в репозитории и в образе. Каталог тарифов и цены — наоборот, серверный: сумму платежа клиент
// прислать не может.
builder.Services.Configure<YooKassaSettings>(builder.Configuration.GetSection(YooKassaSettings.SectionName));
builder.Services.Configure<PaymentPlansOptions>(builder.Configuration.GetSection(PaymentPlansOptions.SectionName));
builder.Services.PostConfigure<PaymentPlansOptions>(options => MaxPlanConfiguration.Apply(builder.Configuration, options));
// EMAIL_AUTH: добавлено 2026-09-19
builder.Services.Configure<AdminAccountsOptions>(options =>
{
    var raw = builder.Configuration[AdminAccountsOptions.EnvVar];
    if (string.IsNullOrWhiteSpace(raw)) return;
    foreach (var item in raw.Split(',', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries))
    {
        options.Accounts.Add(item);
    }
});

// JWT Bearer authentication. The user id is always taken from the token claims.
var jwtSection = builder.Configuration.GetSection(JwtOptions.SectionName);
// JWT_KEY_GUARD (L12) + TOKEN_REVOCATION (M19) + AUTH_RATE_LIMIT (M20): 2026-09-24, see AuthSecurityExtensions.
var signingKey = JwtSigningKeyGuard.Validate(jwtSection["SigningKey"], builder.Environment);
builder.AddConexyAuthSecurity();

builder.Services.AddAuthentication(JwtBearerDefaults.AuthenticationScheme)
    .AddJwtBearer(options =>
    {
        options.TokenValidationParameters = new TokenValidationParameters
        {
            ValidateIssuer = true,
            ValidateAudience = true,
            ValidateLifetime = true,
            ValidateIssuerSigningKey = true,
            ValidIssuer = jwtSection["Issuer"],
            ValidAudience = jwtSection["Audience"],
            IssuerSigningKey = new SymmetricSecurityKey(Encoding.UTF8.GetBytes(signingKey))
        };

        // SignalR clients send the token via the query string ("access_token").
        options.Events = new JwtBearerEvents
        {
            OnMessageReceived = context =>
            {
                var accessToken = context.Request.Query["access_token"];
                if (!string.IsNullOrEmpty(accessToken) &&
                    context.HttpContext.Request.Path.StartsWithSegments(HubProtocol.Path))
                {
                    context.Token = accessToken;
                }
                return Task.CompletedTask;
            },
            OnTokenValidated = async context =>
            {
                await AuthSecurityExtensions.OnTokenValidatedAsync(context);
                // HUB_TICKET: в query string допустим только короткоживущий hub-ticket. Долгоживущий
                // account-JWT в URL попадает в логи прокси/APM, поэтому старые клиенты
                // должны обновиться: веб и десктоп уже берут ticket в /api/auth/hub-ticket.
                if (context.Principal is not null
                    && !string.IsNullOrEmpty(context.Request.Query["access_token"])
                    && !context.Principal.HasClaim(ITokenService.HubScopeClaim, ITokenService.HubScopeValue))
                {
                    context.Fail("hub_ticket_required");
                }
            }
        };
    });

builder.Services.AddAuthorization();

// Application services.
builder.Services.AddScoped<IConexyRepository, ConexyRepository>();
builder.Services.AddScoped<IChatHistoryRepository, ChatHistoryRepository>();
// GITHUB_OAUTH: добавлено 2026-09-19
builder.Services.AddScoped<IUserRepository, UserRepository>();
builder.Services.AddScoped<IGitHubOAuthService, GitHubOAuthService>();
builder.Services.AddScoped<GitHubSignupTickets>();
// EMAIL_AUTH: добавлено 2026-09-19
builder.Services.AddScoped<IEmailAuthService, EmailAuthService>();
// EMAIL_VERIFICATION: добавлено 2026-09-24
builder.Services.AddScoped<IEmailVerificationRepository, EmailVerificationRepository>();
builder.Services.AddSingleton<IEmailSender, SmtpEmailSender>();
builder.Services.AddScoped<IEmailVerificationService, EmailVerificationService>();
// HANDOFF_PERSIST: добавлено 2026-11-29 — одноразовые коды передачи сессии (mobile/deep link и
// DOMAIN_SSO) хранятся в БД с атомарным одноразовым обменом, поэтому перезапуск API и вторая
// реплика больше не теряют код. Срок жизни кода — по-прежнему две минуты.
builder.Services.AddScoped<IHandoffCodeRepository, HandoffCodeRepository>();
builder.Services.AddScoped<IHandoffCodeService, HandoffCodeService>();
// EMAIL_VERIFICATION: код живёт по своему таймеру (срок годности и кулдаун повторной отправки),
// поэтому часы берём из DI — в тестах их подменяет ManualTime.
builder.Services.AddSingleton(TimeProvider.System);
builder.Services.AddScoped<IConexyService, ConexyService>();
// ISLAND: добавлено 2026-12-10 — генерация JSON-виджетов островка (flash-модель).
builder.Services.AddScoped<IIslandWidgetService, IslandWidgetService>();
builder.Services.AddScoped<IConexyAgentRunner, ConexyAgentRunner>();
// CONVERSATION_SERVICE: добавлено 2026-09-23 — единая сборка контекста и запись хода.
builder.Services.AddDataProtection();
builder.Services.AddSingleton<DialogueArchive>();
builder.Services.AddSingleton<AgentRestartStore>();
builder.Services.AddScoped<IConversationService, ConversationService>();
builder.Services.AddScoped<IConexyEditorService, ConexyEditorService>();
// DESKTOP_AGENT: добавлено 2026-10-15 — ключи десктопа и выполнение инструментов на ПК пользователя.
builder.Services.AddScoped<ConexyAI.Service.Device.IDeviceKeyService, ConexyAI.Service.Device.DeviceKeyService>();
builder.Services.AddSingleton<ConexyAI.Service.Device.IDeviceToolBridge, ConexyAI.Service.Device.DeviceToolBridge>();
// WEB_DEVICE: добавлено 2026-10-18 — очередь задач до подключения ПК и подтверждения/вопросы устройства через веб.
builder.Services.AddSingleton<ConexyAI.Service.Device.IDeviceTaskQueue, ConexyAI.Service.Device.DeviceTaskQueue>();
builder.Services.AddSingleton<ConexyAI.Service.Device.IDeviceRemoteInteractionService, ConexyAI.Service.Device.DeviceRemoteInteractionService>();
// VISUAL_DESKTOP: исход диалога добавления рабочей области с ПК (опрос из веб-окна без таймаутов).
builder.Services.AddSingleton<ConexyAI.Service.Device.IDeviceWorkspaceResults, ConexyAI.Service.Device.DeviceWorkspaceResults>();
// PHONE_AGENT: добавлено 2026-10-29 — агент телефона: мост к приложению, подтверждения, push (FCM; без конфига — no-op).
builder.Services.Configure<ConexyAI.Configuration.PushOptions>(builder.Configuration.GetSection(ConexyAI.Configuration.PushOptions.SectionName));
builder.Services.PostConfigure<ConexyAI.Configuration.PushOptions>(options =>
{
    const string accountFile = "/run/conexy-fcm/service-account.json";
    if (File.Exists(accountFile)) options.Fcm.ServiceAccountJson = accountFile;
});
builder.Services.AddHttpClient(ConexyAI.Service.Push.FcmPushService.HttpClientName, c => c.Timeout = TimeSpan.FromSeconds(20));
builder.Services.AddSingleton<ConexyAI.Service.Push.IPushService>(sp =>
{
    var options = sp.GetRequiredService<Microsoft.Extensions.Options.IOptions<ConexyAI.Configuration.PushOptions>>().Value;
    if (options.Fcm.IsConfigured)
    {
        var fcm = ActivatorUtilities.CreateInstance<ConexyAI.Service.Push.FcmPushService>(sp);
        if (fcm.IsConfigured)
            return fcm;
    }
    return ActivatorUtilities.CreateInstance<ConexyAI.Service.Push.NoopPushService>(sp);
});
// USER_QUESTIONS: добавлено 2026-12-15 — общий стор вопросов ask_user для чата, песочницы и телефона.
builder.Services.AddSingleton<ConexyAI.Service.IUserQuestionService, ConexyAI.Service.UserQuestionService>();
builder.Services.AddSingleton<ConexyAI.Service.Phone.IPhoneToolBridge, ConexyAI.Service.Phone.PhoneToolBridge>();
builder.Services.AddSingleton<ConexyAI.Service.Phone.IPhoneApprovalService, ConexyAI.Service.Phone.PhoneApprovalService>();
builder.Services.AddSingleton<ConexyAI.Service.Phone.IPhoneNotifier, ConexyAI.Service.Phone.PhoneNotifier>();
// ADMIN_ALERTS: добавлено 2026-11-09 — push владельцу об оплате и обращениях в поддержку.
builder.Services.AddSingleton<ConexyAI.Service.Admin.IAdminNotifier, ConexyAI.Service.Admin.AdminNotifier>();
builder.Services.AddScoped<IMobilePushTokenRepository, MobilePushTokenRepository>();
builder.Services.AddScoped<IConexyBashService, ConexyBashService>();
// TEST_RUNNER: добавлено 2026-10-04 — структурированный прогон тестов (run_tests).
builder.Services.AddScoped<ITestRunnerService, ConexyTestRunnerService>();
// DIAGNOSTICS: добавлено 2026-10-04 — структурированные ошибки компиляции/типов (get_diagnostics).
builder.Services.AddScoped<IDiagnosticsService, ConexyDiagnosticsService>();
// LSP_LITE: добавлено 2026-10-05 — Outline, go-to-definition, hover и подсказки по символам IDE.
builder.Services.AddScoped<ISymbolService, ConexySymbolService>();
// DEBUG_TRACE: добавлено 2026-10-05 — точки останова и трассировка выполнения Python в песочнице.
builder.Services.AddScoped<IDebugService, ConexyDebugService>();
// SEARCH_REPLACE: добавлено 2026-10-05 — глобальный поиск/замена по проекту.
builder.Services.AddScoped<IProjectSearchService, ConexyProjectSearchService>();
// AGENT_HOOKS: добавлено 2026-10-04 — хуки проекта из .conexy/hooks.json.
builder.Services.AddScoped<IAgentHooksService, ConexyAgentHooksService>();
// DANGEROUS_CMD_CONFIRM: добавлено 2026-09-17
builder.Services.AddScoped<IPendingActionRepository, PendingActionRepository>();
builder.Services.AddSingleton<IDangerousCommandClassifier, DangerousCommandClassifier>();
// COMMAND_APPROVAL: добавлено 2026-09-22 — read-only команды выполняются без подтверждения.
builder.Services.AddSingleton<ICommandApprovalClassifier, CommandApprovalClassifier>();
builder.Services.AddSingleton<IPendingActionService, PendingActionService>();
// SUBSCRIPTION_TIERS: добавлено 2026-09-17
builder.Services.AddScoped<IUserMemoryRepository, UserMemoryRepository>();
builder.Services.AddScoped<IUsageRepository, UsageRepository>();
builder.Services.AddScoped<ISubscriptionService, SubscriptionService>();
// YOOKASSA: добавлено 2026-09-27 — платежи: локальные записи, создание платежа и выдача тарифа.
builder.Services.AddScoped<IPaymentRepository, PaymentRepository>();
builder.Services.AddScoped<IPaymentService, PaymentService>();
builder.Services.AddHostedService<AdminPaymentPushWorker>();
builder.Services.AddScoped<NpdReceiptService>();
builder.Services.AddSingleton<INpdReceiptMailer, NpdReceiptMailer>();
builder.Services.AddScoped<IUserMemoryService, UserMemoryService>();
builder.Services.AddSingleton<IMemoryExtractionQueue, MemoryExtractionQueue>();
// CHAT_TITLE_TOPIC: очередь названий чатов (генерация идёт воркером ниже).
builder.Services.AddSingleton<IChatTitleQueue, ChatTitleQueue>();
// INCOGNITO_CHAT: добавлено 2026-09-20
builder.Services.AddSingleton<IIncognitoChatStore, IncognitoChatStore>();
// INCOGNITO_CHAT: добавлено 2026-09-24 — ревью M7: файлы просроченных инкогнито-тредов удаляются.

builder.Services.AddHttpClient<PodGitHub>(c => c.MaxResponseContentBufferSize = 8 * 1024 * 1024)
    .RemoveAllLoggers()
    .ConfigurePrimaryHttpMessageHandler(() => new HttpClientHandler { AllowAutoRedirect = false, UseCookies = false });
builder.Services.AddHttpClient<PodSources>(c => { c.MaxResponseContentBufferSize = 2 * 1024 * 1024; c.Timeout = TimeSpan.FromSeconds(15); })
    .RemoveAllLoggers().ConfigurePrimaryHttpMessageHandler(() => new HttpClientHandler { AllowAutoRedirect = false, UseCookies = false });
builder.Services.AddScoped<PodAssistant>();
builder.Services.AddScoped<PodProjectRunner>();
builder.Services.AddHostedService<PodProjectWorker>();
builder.Services.AddHostedService<PersonalPodWorker>();
builder.Services.AddScoped<PodJobs>();
builder.Services.AddScoped<PodGitHubCheckJobs>();
builder.Services.AddScoped<PodGitHubCheckAdmission>();
builder.Services.AddHostedService<PodWorker>();
builder.Services.AddHostedService<IncognitoCleanupService>();
// CHAT_OWNERSHIP: добавлено 2026-09-24 — ревью C1: владелец каждого chat id.
builder.Services.AddScoped<IChatAccessService, ChatAccessService>();
// SHARE_TO_ADMIN: добавлено 2026-11-19 — жалобы «поделиться чатом с админом» (диалог + действия
// агента + скриншот) и журнал действий агента для разбора багов.
builder.Services.AddScoped<ConexyAI.Service.IChatShareService, ConexyAI.Service.ChatShareService>();
builder.Services.AddScoped<ConexyAI.Service.IChatAgentLog, ConexyAI.Service.ChatAgentLog>();
// ADMIN_TOKEN_CREDIT: добавлено 2026-11-19 — ручное начисление токенов админом из админ-панели.
builder.Services.AddScoped<ConexyAI.Service.IAdminTokenService, ConexyAI.Service.AdminTokenService>();
// REPO_MAP: добавлено 2026-11-19 — harness строит карту проекта и отдаёт её агенту (экономия токенов).
builder.Services.Configure<ConexyAI.Configuration.RepoMapOptions>(
    builder.Configuration.GetSection(ConexyAI.Configuration.RepoMapOptions.SectionName));
builder.Services.AddScoped<ConexyAI.Service.IRepoMapService, ConexyAI.Service.RepoMapService>();
// GOAL: добавлено 2026-11-20 — долгоживущие цели чата.
builder.Services.AddScoped<ConexyAI.Service.IGoalService, ConexyAI.Service.GoalService>();
// LOCAL_WORKER: добавлено 2026-11-19 — маршруты моделей: облачная ведущая + локальная как субагент.
builder.Services.AddSingleton<ConexyAI.Service.ILlmRouteResolver, ConexyAI.Service.LlmRouteResolver>();
// AGENT_CURSOR: добавлено 2026-11-19 — курсоры агентов и аренда ввода на один ПК.
builder.Services.AddSingleton<ConexyAI.Service.ComputerCursorRegistry>();
builder.Services.AddSingleton<ConexyAI.Service.ComputerInputLease>();
// USER_PREFERENCES: добавлено 2026-09-24 — пользовательские инструкции и переключатель памяти.
builder.Services.AddScoped<IUserPreferencesService, UserPreferencesService>();
// USER_INTEGRATIONS: добавлено 2026-10-10 — серверное хранение кредов агента (GitHub PAT, MCP).
builder.Services.AddSingleton<ISecretProtector, AesSecretProtector>();
builder.Services.AddScoped<IUserIntegrationsService, UserIntegrationsService>();
// USER_DATA_CLEANUP: добавлено 2026-09-24 — ревью M9: файлы пользователя удаляются вместе с ним.
builder.Services.AddScoped<IUserDataCleanupService, UserDataCleanupService>();
// RAG: добавлено 2026-09-17
builder.Services.AddScoped<IDocumentRepository, DocumentRepository>();
builder.Services.AddScoped<IDocumentService, DocumentService>();
// SANDBOX: добавлено 2026-09-17
builder.Services.AddSingleton<DockerSandboxRunner>();
builder.Services.AddSingleton<IDockerSandboxRunner>(sp => sp.GetRequiredService<DockerSandboxRunner>());
builder.Services.AddSingleton<IDockerServiceRunner>(sp => sp.GetRequiredService<DockerSandboxRunner>());
// BACKGROUND_JOB: добавлено 2026-11-20 — фоновые задачи серверной песочницы (bash run_in_background).
builder.Services.AddSingleton<ConexyAI.Service.IBackgroundJobService, ConexyAI.Service.BackgroundJobService>();
// PREVIEW: долгоживущие сервисы агента (start_service) + шлюз превью.
builder.Services.AddSingleton<IDockerPreviewRunner>(sp => sp.GetRequiredService<DockerSandboxRunner>());
builder.Services.AddSingleton<PreviewService>();
builder.Services.AddSingleton<IPreviewService>(sp => sp.GetRequiredService<PreviewService>());
builder.Services.AddHostedService<PreviewMaintenanceService>();
builder.Services.AddHttpClient("preview", c => c.Timeout = TimeSpan.FromSeconds(60))
    .ConfigurePrimaryHttpMessageHandler(() => new HttpClientHandler { AllowAutoRedirect = false, UseCookies = false });
// SANDBOX_SESSIONS: добавлено 2026-09-23 — состояние песочницы на сессию + автоочистка по простою.
builder.Services.AddSingleton<ISandboxSessionStore, SandboxSessionStore>();
builder.Services.AddHostedService<SandboxIdleCleanupService>();
// SUPPORT: добавлено 2026-09-19
builder.Services.AddScoped<ISupportRepository, SupportRepository>();
builder.Services.AddScoped<ISupportService, SupportService>();
// AGENT_SKILLS: добавлено 2026-10-18
builder.Services.AddScoped<ISkillService, SkillService>();

// WORKSPACE_JAIL: добавлено 2026-09-24 — ревью C2: общий слот команды песочницы на воркспейс.
builder.Services.AddSingleton<ISandboxActivity, SandboxActivity>();
builder.Services.AddSingleton<IConexyWorkspaceService, ConexyWorkspaceService>();
// SANDBOX_TERMINAL: добавлено 2026-09-24 — ТЗ 2, §6: построчный терминал в песочнице.
builder.Services.AddSingleton<ISandboxTerminalService, SandboxTerminalService>();
builder.Services.AddSingleton<IWorkspacePathValidator, WorkspacePathValidator>();
builder.Services.AddSingleton<IConexyEditorStateService, ConexyEditorStateService>();
builder.Services.AddSingleton<IIdeTerminalService, IdeTerminalService>();
builder.Services.AddSingleton<IIdeFileService, IdeFileService>();
builder.Services.AddSingleton<IConexyVisionService, ConexyVisionService>();
// BROWSER_AUTOMATION: один Chromium на процесс (скриншоты + браузерные инструменты) и DOM-автоматизация.
builder.Services.AddSingleton<IChromiumHost, ChromiumHost>();
builder.Services.AddSingleton<IConexyBrowserService, ConexyBrowserService>();
builder.Services.AddSingleton<IConexyGitHubService, ConexyGitHubService>();
builder.Services.AddSingleton<IConexyQueue, ConexyQueue>();
builder.Services.AddSingleton<IConexyQueueGuard, ConexyQueueGuard>();
builder.Services.AddSingleton<IConexyCancellationRegistry, ConexyCancellationRegistry>();
// ORCHESTRA_STATE: реестр живых команд — синглтон на процесс. Сам TeamExecution принадлежит
// конкретному прогону и освобождается при его завершении (успех/ошибка/отмена), поэтому
// долгоживущий сервер не копит состояние команд, а параллельные прогоны не видят чужого.
builder.Services.AddSingleton<ConexyAI.Service.ITeamExecutionRegistry, ConexyAI.Service.TeamExecutionRegistry>();
builder.Services.AddSingleton<IConexyTodoService, ConexyTodoService>();
builder.Services.AddSingleton<ITokenService, JwtTokenService>();

builder.Services.AddHostedService<ConexyBackgroundWorker>();
// GOAL: добавлено 2026-11-20 — раунд-драйвер долгоживущих целей.
builder.Services.AddHostedService<ConexyAI.Service.GoalRoundDriver>();
// SUBSCRIPTION_TIERS: добавлено 2026-09-17
builder.Services.AddHostedService<MemoryExtractionWorker>();
// CHAT_TITLE_TOPIC: фоновое название чата по теме (flash-модель, лимиты пользователя не тратит).
builder.Services.AddHostedService<ChatTitleWorker>();
builder.Services.AddHttpClient<IConexyLlmClient, ConexyLlmClient>();
// MCP: отдельный HttpClient для удалённых MCP-серверов; фабрика создаёт реестр на прогон (с личными серверами пользователя).
// AGENT_PROXY: MCP-серверы (и операторские, и личные) ходят через тот же исходящий прокси, что и чтение
// страниц, — иначе Figma/Slack/Notion из РФ не открываются.
var mcpProxy = new ConexyAI.Configuration.AgentProxyOptions
{
    Url = builder.Configuration[ConexyAI.Configuration.AgentProxyOptions.SectionName + ":Url"] ?? string.Empty,
}.CreateWebProxy();
builder.Services.AddHttpClient(McpRegistryFactory.OperatorHttpClientName, client => client.Timeout = Timeout.InfiniteTimeSpan)
    .ConfigurePrimaryHttpMessageHandler(() => mcpProxy is null
        ? new SocketsHttpHandler { AllowAutoRedirect = false }
        : McpRegistryFactory.CreateProxiedHandler(mcpProxy));
// SEC_MCP_SSRF: личные MCP-серверы пользователя — URL недоверенный. Без редиректов и с пиннингом
// проверенного публичного IP в ConnectCallback: иначе http://docker-socket-proxy:2375/... из настроек
// пользователя превращался в POST в Docker API изнутри бэкенда.
// Keep operator tools and web browsing on their existing route. An empty override
// selects the direct, address-pinned transport for personal MCP and its OAuth calls.
var userMcpProxy = builder.Configuration["Mcp:UserProxyUrl"] is { } userProxyUrl
    ? new ConexyAI.Configuration.AgentProxyOptions { Url = userProxyUrl }.CreateWebProxy()
    : mcpProxy;
builder.Services.AddHttpClient(McpRegistryFactory.UserHttpClientName, client => client.Timeout = Timeout.InfiniteTimeSpan)
    .ConfigurePrimaryHttpMessageHandler(sp =>
        McpRegistryFactory.CreateUserHandler(sp.GetRequiredService<ConexyAI.Service.Web.PublicUrlGuard>(), userMcpProxy));
builder.Services.AddSingleton<IMcpRegistryFactory, McpRegistryFactory>();
// MCP_OAUTH: добавлено 2026-11-03 — авторизация MCP-сервера в браузере (OAuth 2.1 + PKCE).
// Публичный адрес сайта для redirect_uri: MCP_OAUTH_PUBLIC_BASE_URL или McpOAuth:PublicBaseUrl.
builder.Services.Configure<ConexyAI.Configuration.McpOAuthOptions>(options =>
{
    builder.Configuration.GetSection(ConexyAI.Configuration.McpOAuthOptions.SectionName).Bind(options);
    options.PublicBaseUrl = builder.Configuration[ConexyAI.Configuration.McpOAuthOptions.PublicBaseUrlEnvVar]
                            ?? options.PublicBaseUrl;
});
builder.Services.AddSingleton<McpOAuthStateStore>();
builder.Services.AddScoped<IMcpOAuthDiscovery>(sp => new McpOAuthDiscovery(
    sp.GetRequiredService<IHttpClientFactory>().CreateClient(McpRegistryFactory.UserHttpClientName),
    sp.GetRequiredService<ConexyAI.Service.Web.PublicUrlGuard>(),
    sp.GetRequiredService<ILogger<McpOAuthDiscovery>>()));
builder.Services.AddScoped<IMcpOAuthService, McpOAuthService>();
// DEEPSEEK_SEARCH: поиск и чтение страниц идут через встроенный Search/Fetch API DeepSeek (тот же ключ).
// WebSearch:Provider=jsonseo возвращает прежний поиск через JSON SEO.
var useJsonSeo = string.Equals(builder.Configuration["WebSearch:Provider"], "jsonseo", StringComparison.OrdinalIgnoreCase);
if (useJsonSeo)
    builder.Services.AddHttpClient<IWebSearchService, JsonSeoSearchService>();
else
    builder.Services.AddHttpClient<IWebSearchService, ConexyAI.Service.Web.DeepSeekSearchService>();
// AGENT_WEB_TOOLS: добавлено 2026-09-24 — начало блока агентских инструментов (ws/be-agent).
// SSRF-гард (DNS-резолвер как шов для тестов) нужен fetch_web_page и take_screenshot; у
// WebPageFetcher свой SocketsHttpHandler с пиннингом проверенного IP, поэтому не AddHttpClient.
builder.Services.AddSingleton<ConexyAI.Service.Web.IHostAddressResolver, ConexyAI.Service.Web.DnsHostAddressResolver>();
builder.Services.AddSingleton<ConexyAI.Service.Web.PublicUrlGuard>();
builder.Services.AddSingleton<ConexyAI.Service.Web.WebPageFetcher>();
if (useJsonSeo)
    builder.Services.AddSingleton<ConexyAI.Service.Web.IWebPageFetcher>(sp => sp.GetRequiredService<ConexyAI.Service.Web.WebPageFetcher>());
else
{
    builder.Services.AddHttpClient(nameof(ConexyAI.Service.Web.DeepSeekPageFetcher));
    builder.Services.AddSingleton<ConexyAI.Service.Web.IWebPageFetcher, ConexyAI.Service.Web.DeepSeekPageFetcher>();
}
// SEARCH_USER_CHATS: поиск по прошлым чатам пользователя для search_user_chats (только чтение).
builder.Services.AddScoped<IChatSearchRepository, ChatSearchRepository>();
// AGENT_WEB_TOOLS: конец блока.
builder.Services.AddHttpClient<ISpeechKitService, SpeechKitService>((sp, client) =>
{
    var options = sp.GetRequiredService<IOptions<SpeechKitOptions>>().Value;
    client.Timeout = TimeSpan.FromSeconds(options.TimeoutSeconds > 0 ? options.TimeoutSeconds : 30);
});
// LOCAL_STT: добавлено 2026-12-07 — отдельный HttpClient для скачивания ggml-модели. Общий таймаут
// здесь бесконечный: загрузку ограничивает LocalSpeech:DownloadTimeoutSeconds через свой CancellationToken,
// а дефолтные 100 секунд HttpClient оборвали бы первую загрузку base-модели на медленном канале.
// Сервис — singleton: он держит загруженную модель в памяти на весь процесс.
builder.Services.AddHttpClient(LocalSpeechService.HttpClientName, client => client.Timeout = Timeout.InfiniteTimeSpan);
builder.Services.AddSingleton<ILocalSpeechService>(sp => new LocalSpeechService(
    sp.GetRequiredService<IHttpClientFactory>().CreateClient(LocalSpeechService.HttpClientName),
    sp.GetRequiredService<IOptions<LocalSpeechOptions>>(),
    sp.GetRequiredService<ILogger<LocalSpeechService>>()));
// YOOKASSA: таймаут обращения к API платёжного провайдера.
builder.Services.AddHttpClient<IYooKassaClient, YooKassaClient>((sp, client) =>
{
    var options = sp.GetRequiredService<IOptions<YooKassaSettings>>().Value;
    client.Timeout = TimeSpan.FromSeconds(options.TimeoutSeconds > 0 ? options.TimeoutSeconds : 30);
});

var app = builder.Build();

// TOOL_CATALOG_CHECK: схема инструментов — контракт для модели. Если он разъехался (нет описания
// параметра, лишний ключ разрешён, дубль имени), модель начнёт ошибаться в вызовах — говорим об этом
// при старте, а не после живого прогона.
foreach (var problem in ConexyAI.Service.AgentToolCatalog.Validate())
    app.Logger.LogWarning("Tool catalog: {Problem}", problem);

await using (var scope = app.Services.CreateAsyncScope())
{
    var dbContext = scope.ServiceProvider.GetRequiredService<DbConexy>();
    await dbContext.Database.MigrateAsync();
}

// LEGAL_DOCS: добавлено 2026-09-26 — реквизиты оператора приходят из окружения, и пустые значения
// не ломают старт, а просто превращают политику, оферту и политику возврата в документы без ФИО и
// ИНН. Это легко не заметить на живой странице, поэтому о пропущенных настройках предупреждаем в логах.
var operatorSettings = app.Services.GetRequiredService<IOptions<OperatorSettings>>().Value;
if (string.IsNullOrWhiteSpace(operatorSettings.Name) || string.IsNullOrWhiteSpace(operatorSettings.Inn))
{
    app.Logger.LogWarning(
        "Legal pages: Operator__Name / Operator__Inn (и остальные Operator__*) не заданы — " +
        "правовые документы будут опубликованы без реквизитов оператора.");
}

// LEGAL_POLICY_VERSION: версия согласия (LegalPolicy.CurrentVersion) должна совпадать с датой
// последней редакции документов (Operator__UpdatedAt). Если .env остался на прошлой редакции, а
// версия в коде выросла, пользователи соглашаются с одной редакцией, а на сайте показана другая.
// Расхождение легко пропустить, поэтому предупреждаем на старте.
if (!string.Equals(operatorSettings.UpdatedAt, LegalPolicy.CurrentVersion, StringComparison.Ordinal))
{
    app.Logger.LogWarning(
        "Legal pages: Operator__UpdatedAt ({Updated}) не совпадает с LegalPolicy.CurrentVersion ({Version}) — " +
        "версия согласия и дата редакции документов разошлись.",
        string.IsNullOrWhiteSpace(operatorSettings.UpdatedAt) ? "не задана" : operatorSettings.UpdatedAt,
        LegalPolicy.CurrentVersion);
}

// YOOKASSA: добавлено 2026-09-27
var yooKassaSettings = app.Services.GetRequiredService<IOptions<YooKassaSettings>>().Value;
if (!yooKassaSettings.IsConfigured)
{
    app.Logger.LogWarning(
        "Payments: YooKassa__ShopId / YooKassa__SecretKey не заданы — кнопки покупки тарифов " +
        "будут отвечать ошибкой 503, оплата недоступна.");
}
else if (string.IsNullOrWhiteSpace(yooKassaSettings.NotificationIpRanges))
{
    app.Logger.LogWarning(
        "Payments: YooKassa__NotificationIpRanges не задан — проверка источника вебхука по IP " +
        "ОТКЛЮЧЕНА. Платёж всё равно подтверждается через API ЮKassa, но список подсетей лучше задать.");
}

// Force the workspace service to initialize once at startup: it resolves the
// (isolated) root path, creates the directory, and migrates any legacy sandbox
// out of the repository. Its constructor logs the resolved absolute path.
_ = app.Services.GetRequiredService<IConexyWorkspaceService>();

LogEnvironmentPrerequisites(app);

app.UseConexyForwardedHeaders();

// PREVIEW: запросы на {id}.{Preview:Domain} проксируются в контейнер сервиса до остального конвейера.
app.UseMiddleware<ConexyAI.Service.PreviewGatewayMiddleware>();

// ATTACHMENT_SIZE_LIMIT: Kestrel обрывает чтение тела на лимите и бросает BadHttpRequestException
// со статусом 413. Без этого клиент видит только пустое "413 Request Entity Too Large", поэтому
// отдаём понятный JSON-маркер, по которому SPA показывает человеческое сообщение.
app.Use(async (context, next) =>
{
    try
    {
        await next();
    }
    catch (BadHttpRequestException ex)
        when (ex.StatusCode == StatusCodes.Status413PayloadTooLarge && !context.Response.HasStarted)
    {
        context.Response.Clear();
        context.Response.StatusCode = StatusCodes.Status413PayloadTooLarge;
        context.Response.ContentType = "application/json";
        await context.Response.WriteAsJsonAsync(
            new { error = "PAYLOAD_TOO_LARGE" }, context.RequestAborted);
    }
});

app.UseHttpsRedirection();
app.UseCors("AllowFrontend");
app.UseAuthentication();
// SEC_DEVICE_SCOPE: токен из обмена ключа десктопа не даёт админку и правку настроек аккаунта.
app.UseConexyDeviceSessionGuard();
app.UseAuthorization();
app.UseConexyRateLimiter();

if (app.Environment.IsDevelopment())
{
    app.UseSwagger();
    app.UseSwaggerUI();
}

app.MapControllers();
app.MapHub<ConexyHub>(HubProtocol.Path);

app.Run();

static void LogEnvironmentPrerequisites(WebApplication app)
{
    var logger = app.Logger;

    // GITHUB_PAT_PER_USER: серверный PAT больше НЕ нужен для github_action — каждый пользователь
    // вводит свой токен в настройках, и коммиты идут от его аккаунта. Проверка/предупреждение убраны,
    // чтобы не путать: без личного токена инструмент просто откажет с подсказкой.

    // GITHUB_ACTION_HOST_GIT: github_action запускает git НА ХОСТЕ бэкенда (клонирование, ветки,
    // commit+push). Runtime-образ dotnet/aspnet не содержит git, а без него инструмент падал с
    // невнятным «Could not read the repository configuration» — это просто "git не найден".
    // Проверяем и говорим прямо, вместо того чтобы молча ломаться у каждого пользователя.
    try
    {
        var psi = new System.Diagnostics.ProcessStartInfo("git", "--version")
        {
            RedirectStandardOutput = true,
            RedirectStandardError = true,
            UseShellExecute = false,
            CreateNoWindow = true,
        };
        using var git = System.Diagnostics.Process.Start(psi);
        if (git is not null && git.WaitForExit(5000) && git.ExitCode == 0)
            logger.LogInformation("git is available on the backend host: github_action can clone, branch and push.");
        else
            logger.LogWarning("git is NOT available on the backend host: github_action will fail for every user. Install git in the runtime image (see ConexyAI/Dockerfile).");
    }
    catch (Exception ex)
    {
        logger.LogWarning(ex, "git is NOT available on the backend host: github_action will fail for every user. Install git in the runtime image (see ConexyAI/Dockerfile).");
    }

    // Playwright Chromium — required for take_screenshot.
    // AGENT_TOOL_FAILURES: добавлено 2026-09-23. Раньше здесь утверждалось, что Chromium «ставится при
    // первом использовании» через npx — но runtime-образ это dotnet/aspnet без node/npm/npx, то есть
    // в проде установить его изнутри контейнера невозможно. Теперь мы честно проверяем окружение и
    // сообщаем, будет ли инструмент вообще предложен агенту (см. ConexyAgentRunner.ResolveToolsAsync).
    try
    {
        var vision = app.Services.GetRequiredService<IConexyVisionService>();
        if (vision.IsAvailableAsync().GetAwaiter().GetResult())
        {
            logger.LogInformation("Playwright Chromium is available: take_screenshot is offered to the agent.");
        }
        else
        {
            logger.LogWarning(
                "Playwright Chromium is NOT available: take_screenshot and the browser_* tools are hidden " +
                "from the agent. Install a Chromium in the runtime image (see ConexyAI/Dockerfile) and point " +
                "PLAYWRIGHT_CHROMIUM_EXECUTABLE_PATH at it, or ship the Playwright browser.");
        }
    }
    catch (Exception ex)
    {
        logger.LogWarning(ex, "Could not probe Playwright Chromium availability; take_screenshot stays hidden.");
    }
}
