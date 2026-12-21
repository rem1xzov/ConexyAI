using ConexyAI.Model;

namespace ConexyAI.Contract;

// ATTACHMENTS_ON_DEVICE: заметка о том, где уже лежат вложения пользователя (имена файлов в рабочей
// папке текущего прогона). Без неё агент в десктоп-режиме искал файл по всему диску: на сервере он лежал
// в одной папке, а инструменты чтения работали в другой.
public record ConexyJob(
    Guid TaskId,
    Guid ChatId,
    Guid UserId,
    ConexyModelType ModelType,
    string Prompt,
    string? GitHubToken = null,
    string? GitHubRepo = null,
    List<TaskAttachment>? Attachments = null,
    bool Thinking = false,
    string? ReasoningEffort = null,
    bool StudentsMode = false,
    bool SmartSearch = false,
    // INCOGNITO_CHAT: добавлено 2026-09-20
    // Ephemeral turn: keeps its context in memory only, never in the DB, and is excluded
    // from long-term memory both as a source and as a target.
    bool Incognito = false,
    // CONTINUE_GENERATION: добавлено 2026-09-21
    // Partial answer to resume from. The model receives it as its own truncated turn plus a
    // continue instruction, so it finishes the sentence instead of regenerating the reply.
    string? AssistantPrefix = null,
    // CHAT_KIND_SYNC: добавлено 2026-09-23 — режим чата ("chat" | "projects" | "students");
    // едет в ConversationContext и записывается вместе с ходом в историю.
    string? ChatKind = null,
    // HISTORY_REPLAY: добавлено 2026-09-24 — ход заменяет последний ход чата (ревью M5).
    bool Regenerate = false,
    // USER_CONTEXT: добавлено 2026-09-27 — воркер обогащает задачу перед сборкой промпта, чтобы
    // модель видела, кто перед ней (админ/тариф) и что ей доступно. Значения по умолчанию
    // оставлены нейтральными: тесты конструируют ConexyJob без этих полей.
    bool IsAdmin = false,
    string? Tier = null,
    bool CoworkAvailable = false,
    // ORCHESTRA: добавлено 2026-09-28 — «Оркестр агентов»: несколько агентов-помощников на одну
    // задачу. Доступен только Max и только в режиме Coder (см. OrchestraEligibility); воркер
    // снимает флаг, если тариф его не позволяет.
    bool Orchestra = false,
    // SUBAGENT_AUTONOMY: добавлено 2026-11-19 — ведущий сам решает, когда звать помощников. Право
    // определяется сервером (агентские режимы), а не клиентским /team и не веб-переключателем.
    bool CanSpawnAgents = false,
    // MCP: добавлено 2026-10-04 — личные MCP-серверы пользователя (URL + токен). В БД не хранятся,
    // едут только в памяти с запросом: агент вызывает внешние сервисы под аккаунтом пользователя.
    List<McpServerInput>? McpServers = null,
    // DESKTOP_AGENT: добавлено 2026-10-15 — файлы и команды выполняет десктопный клиент на ПК
    // пользователя, а не серверная песочница.
    bool UseDevice = false,
    // LOCAL_MCP: добавлено 2026-10-17 — инструменты локальных MCP-серверов десктопа (уже провалидированы).
    List<DeviceToolSpec>? DeviceTools = null,
    // WEB_DEVICE: добавлено 2026-10-18 — проект на ПК (уходит устройству событием ToolProject) и признак
    // запуска из веба: подтверждения и вопросы устройства идут через веб (событие ToolRemote).
    string? DeviceProjectId = null,
    bool RemoteApprovals = false,
    // PHONE_AGENT: добавлено 2026-10-29 — агент работает с телефоном пользователя (инструменты phone_*).
    bool UsePhone = false,
    // ATTACHMENTS_ON_DEVICE: где уже лежат вложения этого хода (см. комментарий к записи).
    string? AttachmentsNote = null,
    // GOAL: добавлено 2026-11-20 — ход запущен раунд-драйвером как раунд долгоживущей цели. Раннер
    // получает цель в контексте, а инструменты goal_complete/goal_block закрывают её.
    Guid? GoalId = null,
    int GoalRound = 0,
    // ISLAND: добавлено 2026-12-10 — запрос пришёл из узкого окна-островка Conexy (Windows).
    bool Island = false,
    bool PodDelegation = false,
    string? RestartSummary = null
);