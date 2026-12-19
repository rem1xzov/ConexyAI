import { pendingSetupPod, clearSetupPod, takePodGoogleState } from './utils/podCloudConnect';
import { useCallback, useEffect, useMemo, useRef, useState } from 'react';
import { useTranslation } from 'react-i18next';
import podHttp, { setAuthToken } from './api/client';
import { getChats, getChat, getChatTranscript, deleteChat, renameChat, setChatPinned, setChatHidden, getSubscriptionUsage, resetLimits, getTaskStatus, runTask, generateIslandWidget, createChatShareLink, shareChatWithAdmin, type VerificationChallenge } from './api/conexyApi';
// YOOKASSA: добавлено 2026-09-27 — создание платежа и окно возврата после оплаты.
import { CheckoutReferenceError, CheckoutStorageError, createPayment } from './api/paymentsApi';
import { receiptErrorCode } from './api/receiptsApi';
// USER_NAME: имя из персонализации подписывает приветствие на стартовом экране.
import { getPreferences, DEFAULT_UI_PREFERENCES, type UiPreferences, type UserPreferences } from './api/userApi';
import { PaymentReturnModal } from './components/PaymentReturnModal';
import { isForbiddenJoinError, signalrService } from './services/signalrService';
// HUB_PROTOCOL: event labels in diagnostics come from the generated protocol constants.
import { HubEvents } from './types/hubProtocol';
// TURN_SCOPE: добавлено 2026-09-24 (H6/H7)
import { TurnRegistry, type TurnContext } from './services/turnRegistry';
import { useAuth } from './hooks/useAuth';
// GITHUB_PAT_PER_USER: личный токен пользователя для git-операций агента.
import { readGitHubToken, clearGitHubToken } from './utils/githubToken';
// VISUAL_DESKTOP: в окне визуального десктопа путь `/desktop`, но ссылки «Поделиться» должны
// вести на обычный корень сайта — поэтому pathname пропускаем через publicPath. Там же живёт
// кнопка «В консоль», которую показываем только в этом окне.
import { isIslandDocument, isVisualDesktopDocument, publicPath } from './utils/desktopMode';
import { useIsMobile } from './hooks/useMediaQuery';
// FILE_DROP: добавлено 2026-09-24 (L11)
import { useFileDropZone, usePreventWindowFileDrop } from './hooks/useFileDrop';
// MOBILE_DRAWER / MOBILE_KEYBOARD: добавлено 2026-09-24
import { useDrawerSwipe } from './hooks/useDrawerSwipe';
import { hasPodsEntitlement } from './utils/podsEntitlement';
import { useKeyboardInset } from './hooks/useKeyboardInset';
import { useKeyboardRestore } from './hooks/useKeyboardRestore';
// MOBILE_BACK: системная кнопка «назад» в Android-приложении.
import { isMobileApp, isPlayConsumptionOnly, listenForAppBack, minimizeApp } from './utils/mobile';
// PHONE_AGENT: агент телефона (нативный плагин PhoneAgent, только Android-приложение).
import {
  cancelPhoneNotification,
  phoneAgentSignOut,
  setPhoneAuth,
  setPhoneNotificationHandler,
  shouldUsePhone,
} from './services/phoneAgent';
// VISUAL_DESKTOP: добавлено 2026-11-27 — кнопка «В консоль» в шапке окна `/desktop`.
import { VisualDesktopConsoleButton } from './components/VisualDesktopConsoleButton';
// VISUAL_DESKTOP: пилюля режима доступа в композере окна («Запись в рабочей области» / «Полный доступ»).
import { AccessModeChip } from './components/ComposerAccessMode';
// VISUAL_DESKTOP: переключатель «что открывать при запуске» прямо в шапке окна.
import { DesktopDefaultMenu } from './components/DesktopDefaultMenu';
import { Sidebar } from './components/Sidebar';
import { ChatFeed } from './components/ChatFeed';
// SHARE_PUBLIC: публичная страница чата открывается по #/shared/<token> без входа в аккаунт.
import { SharedChatPage } from './components/SharedChatPage';
import { ChatHeaderActions } from './components/ChatHeaderActions';
import { InputBar } from './components/InputBar';
import { ModelPicker } from './components/ModelPicker';
import { WorkspacePanel } from './components/WorkspacePanel';
import { StatusBar, type AgentStatus } from './components/StatusBar';
import { ConnectionBanner } from './components/ConnectionBanner';
// LIVE_VOICE_DISABLED: закомментировано временно, см. 2026-09-17
// import { LiveVoiceModal } from './components/LiveVoiceModal';
import { MenuLinesIcon, PanelRightCloseIcon, PanelRightOpenIcon, GhostIcon, EditIcon } from './components/Icons';
// LOGO_SWEEP / CLAUDE_LAYOUT: добавлено 2026-09-20
import { ConexyLogo } from './components/ConexyLogo';
import { ChatLayout, type ChatQuickChip } from './components/ChatLayout';
import { ChatOptions } from './components/ChatOptions';
// CURSOR_TRAIL: след из фирменных стрелок за курсором на пустом стартовом экране (только ПК).
// CHAT_EXTRAS / UI_EXTRAS: источники и подсказки под ответом, прогресс плана, онбординг,
// мобильная навигация, библиотека промптов и палитра быстрых действий.
import { PlanProgress } from './components/ChatExtras';
import {
  OnboardingChecklist,
  PromptLibrary,
  QuickActionsPalette,
  type QuickAction,
} from './components/UiExtras';
import { CursorTrail } from './components/CursorTrail';
import { duration } from './motion/motionConfig';
import { usePresence } from './motion/usePresence';
import { closeTopSheet } from './motion/sheetBackStack';
import { triggerHaptic } from './utils/haptics';
// GUEST_HERO: добавлено 2026-09-20
import { GuestHero } from './components/GuestHero';
// LEGAL_DOCS: добавлено 2026-09-25 — публичные правовые документы (`#/privacy`, `#/offer`, `#/refund`).
import { LegalPage, legalDocFromHash } from './components/legal/LegalPage';
// SUBSCRIPTION_TIERS: добавлено 2026-09-17
import { UsageIndicator } from './components/UsageIndicator';
import { UpgradeModal } from './components/UpgradeModal';
// LIMIT_LOCK: экран и плашка «лимит закончился» для всех пулов (Flash, Pro, Coder, Cowork).
import { LimitLockHero, LimitNotice } from './components/LimitLock';
import { isInfiniteLimit, isLimitPoolExhausted, limitPoolForModel, type LimitPoolKey } from './utils/limitPools';
import { assistantPhase } from './utils/assistantPhase';
import { ConexyIsland, type IslandPhase, type WidgetSpec } from './components/island/ConexyIsland';
import { openArtifact } from './components/artifacts/store';
// ADMIN_PANEL: добавлено 2026-09-19
import { AdminPanel } from './components/AdminPanel';
// ADMIN_ERROR_BOUNDARY: добавлено 2026-09-23
import { ErrorBoundary } from './components/ErrorBoundary';
// SUPPORT: добавлено 2026-09-19
import { SupportChat } from './components/SupportChat';
// SHARE_ADMIN: диалог передачи чата администратору (комментарий + скриншот).
import { ShareWithAdminDialog } from './components/ShareWithAdminDialog';
import { GoalDialog } from './components/GoalDialog';
// EMAIL_AUTH: добавлено 2026-09-19
import { AuthModal } from './components/AuthModal';
import type { AuthMode } from './components/AuthModal';
import { SettingsModal } from './components/SettingsModal';
import type { SettingsSection } from './components/SettingsModal';
// WORKSPACE_DIRTY: добавлено 2026-09-24
import { ConfirmDialog } from './components/Dialog';
// DEVICE_APPROVAL: карточка подтверждения для команд, выполняемых на ПК (в ленте её нет).
import { CommandConfirmCard } from './components/CommandConfirmCard';
// WEB_DEVICE: добавлено 2026-10-18
import { DeviceTargetBar } from './components/DeviceTargetBar';
// VISUAL_DESKTOP: в окне `/desktop` вместо «Песочница / Мой ПК» — рабочая область на ПК.
import { WorkspaceChip, WorkspaceSection } from './components/WorkspacePicker';
import { DeviceTurnContext, DeviceQuestionDock, type DeviceTurnActions } from './components/DeviceTurnExtras';
import { useDeviceStatus } from './hooks/useDeviceStatus';
import { addWorkspace, cancelQueuedTask, getWorkspaceAddResult, runQueuedTaskInSandbox, setDesktopDefault, setDeviceFullControl, type DeviceStatus, type WorkspaceAddResultState } from './api/deviceApi';
import {
  readDeviceProject,
  readExecutionTarget,
  resolveDesktopExecutionChoice,
  resolveExecutionChoice,
  writeDeviceProject,
  writeExecutionTarget,
  type ExecutionTarget,
} from './utils/deviceTarget';
import { getStoredTheme, setTheme, type Theme } from './theme';
import { setLanguage } from './i18n';
import { saveBlobFile } from './utils/download';
import type { ChatSummary, ConexyModel, ConexyRequest, ConexyResponse, DeviceOfflinePolicy, LimitExceededInfo, ReasoningEffort, SendOutcome, ShareToAdminRequest, SubscriptionUsage, TaskAttachment } from './types/api';
import type { ChatMessage, ChatSession, ChatSessionKind, AgentStep, TurnBlock, AgentAction, TeamAgent, MessageAttachment } from './types/chat';
import type { PendingActionPayload, SignalrCallbacks, ToolActionEvent, WorkspaceAddResultPayload } from './types/signalr';
// ATTACHMENTS_IN_BUBBLE: добавлено 2026-09-21
import { attachmentsFromMessage, toMessageAttachment } from './utils/attachments';
import { draftAttachmentPreview } from './utils/attachmentDraftPreview';
// INTERLEAVED_STREAM: добавлено 2026-09-24
import {
  appendTextBlock,
  appendThoughtBlock,
  applyFinalAnswer,
  applyPlanBlock,
  applyToolEvent,
  closeFeedBlocks,
  resolveFinalContent,
} from './utils/turnBlocks';
// DEPLOY_WINDOW_GRACEFUL_ERRORS: добавлено 2026-09-23
import { deviceErrorCode, humanError } from './utils/humanError';
// SESSION_ISOLATION / CHAT_STORAGE: добавлено 2026-09-24 (H10, M22, L13)
import { userIdFromToken } from './utils/authToken';
import {
  ChatPersistence,
  chatIdFromStorageKey,
  clearUserSessions,
  loadUserSessions,
  parseStoredSession,
  takeLegacySessions,
} from './utils/chatStorage';
import {
  isAgentModel,
  isSessionStreaming,
  kindFromServer,
  mapLimit,
  mergeTranscript,
  messagesFromTranscript,
  modelFromServer,
  sessionFromServer,
  uid,
} from './utils/chatSession';

// CHAT_DELETE: маршрут удаления объявлен как {chatId:guid}, поэтому запрос на не-UUID id чата
// смысла не имеет (старые локальные сессии).
const GUID_LIKE = /^[0-9a-f]{8}-[0-9a-f]{4}-[0-9a-f]{4}-[0-9a-f]{4}-[0-9a-f]{12}$/i;

// SMOOTH_STREAM: tokens arrive in network-sized bursts, so writing each one straight into state made
// the answer grow in visible steps. They are queued and released a few characters per frame instead.
// 2-4 characters is the calm, steady pace; a backlog above the threshold is flushed faster so
// smoothing never holds a fast answer back.
const MIN_TOKEN_CHARS_PER_FRAME = 2;
const MAX_TOKEN_CHARS_PER_FRAME = 4;
const TOKEN_BACKLOG_ACCELERATE = 40;
// STREAM_FLICKER_FIX: потолок ускорения поднят — Flash/Pro выдают тысячи символов в секунду, и
// прежние 16 символов/кадр (~960/с) копили отставание, которое в конце выливалось скачком.
const FAST_TOKEN_CHARS_PER_FRAME = 48;

// CHAT_LIST_COMPLETE: добавлено 2026-09-24 (H8, C-3) — сколько последних чатов просить у сервера.
// Полный набор id приходит отдельно (allChatIds), поэтому лимит больше не определяет, что удалять.
const CHAT_LIST_LIMIT = 200;
// Сколько новых (незнакомых этому устройству) чатов загружать сразу вместе с перепиской; остальные
// догружаются при открытии — первая синхронизация на новом устройстве не делает 200 запросов.
const EAGER_TRANSCRIPTS = 10;
const TRANSCRIPT_CONCURRENCY = 4;
// SESSION_ISOLATION: токен без читаемого `sub` (не должно случаться) всё равно получает свой ключ.
const UNKNOWN_USER = 'unknown';

// AGENT_TIMELINE: добавлено 2026-09-22
/**
 * Closes the still-running reasoning step. Called when the run finishes, fails or is stopped, so
 * the step's timer freezes at its real duration instead of ticking forever.
 */
function closeSteps(steps?: AgentStep[]): AgentStep[] | undefined {
  if (!steps || steps.length === 0) return steps;
  const last = steps[steps.length - 1];
  if (last.endedAt !== undefined) return steps;
  const now = Date.now();
  return steps.map((s) => (s.id === last.id ? { ...s, endedAt: now } : s));
}

function updateMessage(
  sessions: ChatSession[],
  sessionId: string,
  messageId: string,
  updater: (m: ChatMessage) => ChatMessage,
): ChatSession[] {
  return sessions.map((s) =>
    s.id !== sessionId
      ? s
      : { ...s, messages: s.messages.map((m) => (m.id !== messageId ? m : updater(m))) },
  );
}

function updateSession(
  sessions: ChatSession[],
  sessionId: string,
  updater: (s: ChatSession) => ChatSession,
): ChatSession[] {
  return sessions.map((s) => (s.id !== sessionId ? s : updater(s)));
}

function defaultTitle(kind: ChatSessionKind, t: (key: string) => string): string {
  if (kind === 'students') return t('sidebar.newStudentSession');
  if (kind === 'projects') return t('sidebar.newAgentTask');
  return t('sidebar.newChat');
}

// CHAT_SHARE: `#/chat/<id>` — ссылка, которую выдаёт «Поделиться». Это hash-маршрут, поэтому он не
// требует правил переписывания на сервере, и открыть чат по нему может только его владелец:
// история читается строго по UserId, у остальных просто нет такого чата.
function chatIdFromHash(hash: string): string | null {
  const match = /^#\/chat\/([0-9a-fA-F-]{36})$/.exec(hash);
  return match ? match[1] : null;
}

function chatLink(id: string): string {
  // VISUAL_DESKTOP: из окна `/desktop` ссылка должна вести на корень сайта, а не на служебный путь.
  return `${window.location.origin}${publicPath(window.location.pathname)}#/chat/${id}`;
}

// SHARE_PUBLIC: добавлено 2026-10-01
/** Публичная ссылка на чат. Токен выдаёт сервер; он же служит разрешением на чтение. */
function publicShareUrl(token: string): string {
  // VISUAL_DESKTOP: публичный адрес не должен содержать `/desktop`.
  return `${window.location.origin}${publicPath(window.location.pathname)}#/shared/${token}`;
}

function sharedTokenFromHash(hash: string): string | null {
  const match = /^#\/shared\/([A-Za-z0-9_-]{8,128})$/.exec(hash);
  return match ? match[1] : null;
}

// LOGO_SWEEP: добавлено 2026-09-20 — time-of-day greeting for the start screen.
// TABS_UNIFIED: each tab has its own full sentence, so translators get a complete string
// instead of a concatenation.
function greetingKey(kind: ChatSessionKind): string {
  const hour = new Date().getHours();
  const time = hour >= 5 && hour < 12
    ? 'Morning'
    : hour >= 12 && hour < 18
      ? 'Afternoon'
      : hour >= 18 && hour < 23
        ? 'Evening'
        : 'Night';

  const scope = kind === 'projects' ? 'agent' : kind === 'students' ? 'students' : 'chat';
  return `${scope}.good${time}`;
}

// TURN_SCOPE: добавлено 2026-09-24
/** Where a turn's final state is written: its chat, its assistant message and (if known) its task. */
interface TurnTarget {
  sessionId: string;
  messageId: string;
  taskId?: string;
}

type TurnOutcome = 'complete' | 'stopped' | 'error';

interface FinalizeOptions {
  /** Full stored answer (OnCompleted payload / task record). */
  result?: string;
  error?: string;
  /** Also rewrite a message the user already stopped locally (the server knows better). */
  allowFromStopped?: boolean;
}

function httpStatus(e: unknown): number | undefined {
  return (e as { response?: { status?: number } } | null)?.response?.status;
}

function errorCode(e: unknown): string | undefined {
  const data = (e as { response?: { data?: { error?: unknown } } } | null)?.response?.data;
  return typeof data?.error === 'string' ? data.error : undefined;
}

// REGENERATE_REPLACES_TURN: добавлено 2026-09-24 (C-10)
/** True when this answer's turn is stored on the server (accepted by `POST /run`, or synced from it). */
function turnPersisted(answer: ChatMessage | undefined): boolean {
  if (!answer || answer.role !== 'assistant') return false;
  if (answer.taskId) return true;
  // No task id: either a transcript row from the server (stored) or a send that never got through.
  return !answer.awaitingTaskId && answer.status !== 'error';
}

// BRANCHING: снимок ответа для неактивной ветки — переключение не должно делать запрос.
// VERSIONS_SNAPSHOT: снимок — это весь отрисованный ход, а не только текст. На агентской вкладке
// ответ рисуется из ленты `blocks`, поэтому без неё ветка/версия меняла лишь content (копирование,
// экспорт), а на экране оставался прежний ответ.
function snapshotAssistant(message: ChatMessage) {
  return {
    content: message.content,
    thinking: message.thinking,
    blocks: message.blocks,
    versions: message.versions,
    activeVersion: message.activeVersion,
  };
}

/**
 * Whether re-sending the user message at `userIndex` replaces the chat's LAST stored turn (C-10).
 * Only then may the request carry `regenerate: true` — for anything else the server would delete a
 * turn that has nothing to do with this one.
 */
function replacesLastTurn(messages: ChatMessage[], userIndex: number): boolean {
  if (userIndex < 0 || messages.slice(userIndex + 1).some((m) => m.role === 'user')) return false;
  const last = messages[messages.length - 1];
  return messages.length - 1 > userIndex && turnPersisted(last);
}

// ORCHESTRA: гарантирует, что карточка помощника есть на сообщении, получив его id/роль из события.
// Так лента не зависит от разового события AgentTeam (оно могло не дойти при переподключении).
function withWorkerAgent(
  agents: TeamAgent[] | undefined,
  agentId?: string,
  agentRole?: string,
): TeamAgent[] | undefined {
  if (!agentId || agentId === 'lead') return agents;
  const list = agents ?? [];
  if (list.some((a) => a.id === agentId)) return list;
  return [...list, { id: agentId, role: agentRole || agentId, brief: '', scope: [] }];
}

// LIMIT_LOCK: имена лимитов, которые бэкенд присылает в теле 429 (`limit`), сведены к пулам
// SubscriptionUsage. Неизвестное имя считаем общим отказом и блокируем текущий режим.
const EXCEEDED_POOL_KEY: Record<string, LimitPoolKey> = {
  flash: 'flash',
  pro: 'pro',
  cowork: 'cowork',
  cowork_plan: 'cowork',
  agent: 'coder',
  agent_daily: 'coder',
};

export default function App() {
  // EMAIL_AUTH: добавлено 2026-09-19
  const { token, user, initializing, profileFailed, reloadProfile, error: authError, login, register, confirmEmail, resendCode, requestPasswordReset, resetPassword, changePassword, logout } = useAuth();
  // SETTINGS: добавлено 2026-09-19
  const { t, i18n } = useTranslation();
  // MOBILE: добавлено 2026-09-19 — drives the responsive layout (sidebar overlay, agent tabs).
  const isMobile = useIsMobile();
  // SESSION_ISOLATION: добавлено 2026-09-24 (H10) — чей это экран. Обновление токена того же
  // пользователя его не меняет; вход другого пользователя (или выход) — меняет.
  const userId = token ? (userIdFromToken(token) ?? UNKNOWN_USER) : null;

  const [activeTab, setActiveTab] = useState<ChatSessionKind>('chat');
  const [model, setModel] = useState<ConexyModel>('ConexyV1-flash');
  const [thinking, setThinking] = useState(false);
  // ORCHESTRA: добавлено 2026-09-28 — «Оркестр агентов»: по умолчанию выключен.
  const [orchestra, setOrchestra] = useState(false);
  const [reasoningEffort, setReasoningEffort] = useState<ReasoningEffort>('high');
  // SMART_SEARCH_DEFAULT: умный поиск включён по умолчанию во всех обычных моделях (flash/pro).
  // Модель отвечает по своим знаниям и обращается к web_search только для факт-чекинга того, в чём
  // не уверена (см. PromptFragments.SmartSearch на сервере). Пользователь всегда может выключить его.
  const [smartSearch, setSmartSearch] = useState(true);
  // INCOGNITO_CHAT: добавлено 2026-09-20
  // Local-only switch for the plain chat tab. It is never persisted and is reset whenever the
  // user moves to another chat, so an incognito session can never be resumed or reused.
  const [incognito, setIncognito] = useState(false);
  const [search, setSearch] = useState('');
  const [podTarget, setPodTarget] = useState<string>();
  const [sidebarOpen, setSidebarOpen] = useState(() => !isMobile);
  // FOCUS_MODE: the start screen steps aside while the composer has focus (mobile layout only).
  const [composerFocused, setComposerFocused] = useState(false);
  const [workspaceWidth, setWorkspaceWidth] = useState(55); // % width of the IDE pane
  // IDE_PANEL: по умолчанию правая панель свёрнута — пустая IDE-обвязка не должна занимать треть
  // экрана до появления файлов (как у Trae/Antigravity: панель появляется с задачей).
  const [ideCollapsed, setIdeCollapsed] = useState(true);

  // SESSION_ISOLATION: чаты в памяти принадлежат `storeUser`; кеш на диске разложен по пользователям.
  const [storeUser, setStoreUser] = useState<string | null>(userId);
  const [sessions, setSessions] = useState<ChatSession[]>(() => loadUserSessions(userId));
  // Every visit starts on a fresh, empty chat with the default model instead of restoring
  // the last opened session. Previous chats stay available from the sidebar.
  const [activeId, setActiveId] = useState<string | null>(() => uid());
  const [toast, setToast] = useState<string | null>(null);
  const [fileCreatedEvent, setFileCreatedEvent] = useState<{ path: string; name: string } | null>(null);
  // AGENT_FEED_ZED: добавлено 2026-09-23 — запрос «открой этот файл» из ленты шагов агента.
  // Воркспейс владеет своими вкладками, поэтому лента не может открыть файл напрямую: она шлёт
  // запрос, а `WorkspacePanel` его отрабатывает. nonce нужен, чтобы повторный клик по тому же
  // пути снова запустил эффект (одинаковый объект React бы проигнорировал).
  const [openFileRequest, setOpenFileRequest] = useState<{ path: string; nonce: number } | null>(null);
  const openFileNonceRef = useRef(0);
  const [fileRefreshToken, setFileRefreshToken] = useState(0);
  const [agentFileChange, setAgentFileChange] = useState<{ path: string } | null>(null);
  const [cursorInfo, setCursorInfo] = useState<{ line: number; column: number; language: string } | null>(null);
  // COMMAND_CONFIRM: добавлено 2026-09-20
  // The command awaiting a decision, and the task (if any) whose commands run without asking.
  const [pendingAction, setPendingAction] = useState<PendingActionPayload | null>(null);
  const [allowAllTaskId, setAllowAllTaskId] = useState<string | null>(null);
  // DEVICE_APPROVAL: подтверждение команды на ПК приходит только событием OnPendingActionCreated
  // (ToolAction не эмитится), поэтому в ленте нет карточки и подтвердить нечего. Показываем карточку
  // поверх композера, если в текущих сообщениях для этого action id нет встроенной карточки.
  const pendingActionInFeed = pendingAction
    ? sessions.some((session) =>
        session.messages.some((message) =>
          (message.blocks ?? []).some((block) => 'actionId' in block && (block as { actionId?: string }).actionId === pendingAction.actionId),
        ),
      )
    : false;
  // AUTO_APPROVAL_GUARD: автоподтверждение включено для конкретной задачи — ожидающих решений по ней
  // больше нет. Если сервер всё же прислал такое действие (старый бэкенд или гонка с перерисовкой
  // состояния), карточку не показываем вовсе: пользователь ждёт выполнения команды, а не решения.
  // Бэкенд чинится отдельно (не эмитить событие), это — защита в UI на случай рассинхрона.
  const pendingActionAutoApproved = Boolean(
    pendingAction?.taskId &&
      allowAllTaskId &&
      pendingAction.taskId.toLowerCase() === allowAllTaskId.toLowerCase(),
  );
  const devicePendingEvent: ToolActionEvent | null = pendingAction
    ? {
        toolName: 'bash',
        command: pendingAction.command,
        path: '',
        status: 'pending_confirmation',
        description: pendingAction.description,
        workingDirectory: pendingAction.workingDirectory,
        pendingActionId: pendingAction.actionId,
        isDangerous: pendingAction.isDangerous,
      }
    : null;
  // DEVICE_APPROVAL: та же карточка (и только она), что рендерится слоем над композером ниже.
  const deviceConfirmVisible = Boolean(devicePendingEvent) && !pendingActionInFeed && !pendingActionAutoApproved;
  const deviceConfirmRef = useRef<HTMLDivElement | null>(null);

  // COMPOSER_GEOMETRY: единственный источник геометрии композерного блока для transient-слоёв
  // (карточка подтверждения, тост) и кнопки «вниз». Публикуем РЕАЛЬНЫЕ прямоугольники, а не
  // предполагаем «композер прижат к низу окна»: на стартовом экране он отцентрован, в агентских
  // вкладках под ним стоит statusbar, на телефоне — нижняя навигация. Из-за этих полос прежний
  // расчёт (высота обёртки InputBar + отступы) промахивался и карточка наезжала на визуальные чипы.
  // Всё, что двигает композер (лента, hero/tail, вложения, клавиатура), триггерит перезамер.
  useEffect(() => {
    const root = document.documentElement;
    let frame = 0;
    const apply = () => {
      frame = 0;
      const appEl = document.querySelector<HTMLElement>('.app');
      const composerEl = document.querySelector<HTMLElement>('.chat-stage__composer');
      const fieldEl = document.querySelector<HTMLElement>('.inputbar');
      if (!appEl || !composerEl || !fieldEl) return;
      const appRect = appEl.getBoundingClientRect();
      const composerRect = composerEl.getBoundingClientRect();
      const fieldRect = fieldEl.getBoundingClientRect();
      // От низа окна приложения до ВЕРХА композерного блока (чипы + поле + служебные строки).
      root.style.setProperty(
        '--composer-total-h',
        `${Math.max(0, Math.round(appRect.bottom - composerRect.top))}px`,
      );
      // Карточка центрируется над реальным полем ввода и не бывает шире него.
      root.style.setProperty('--composer-center-x', `${Math.round(fieldRect.left + fieldRect.width / 2)}px`);
      root.style.setProperty('--composer-field-w', `${Math.max(0, Math.round(fieldRect.width))}px`);
      const feedEl = document.querySelector<HTMLElement>('.chat-feed-wrap');
      if (feedEl) {
        const feedRect = feedEl.getBoundingClientRect();
        // Кнопка «вниз»: 20px внутрь правого края поля ввода (16–24px по макету) и на том же
        // зазоре над композером. `--scroll-bottom` — служебные строки между лентой и композером.
        root.style.setProperty(
          '--scroll-right',
          `${Math.max(16, Math.round(feedRect.right - fieldRect.right) + 20)}px`,
        );
        root.style.setProperty(
          '--scroll-bottom',
          `${Math.max(0, Math.round(feedRect.bottom - composerRect.top))}px`,
        );
      }
    };
    const schedule = () => {
      if (frame === 0) frame = window.requestAnimationFrame(apply);
    };
    apply();
    const observer = typeof ResizeObserver === 'undefined' ? null : new ResizeObserver(schedule);
    if (observer) {
      observer.observe(document.documentElement);
      for (const selector of [
        '.chat-stage',
        '.chat-stage__feed',
        '.chat-stage__hero',
        '.chat-stage__tail',
        '.chat-stage__composer',
        '.inputbar-wrap',
        '.inputbar',
        '.chat-feed-wrap',
      ]) {
        const el = document.querySelector<HTMLElement>(selector);
        if (el) observer.observe(el);
      }
    }
    // Лента и композер появляются/меняются позже (загрузка транскрипта, стартовый экран ->
    // активный чат, баннеры в слоте композера) — перезапускаем замер. Наблюдаем только прямых
    // детей и класс .chat-stage: без subtree, чтобы стриминг текста не дёргал перезамер на токен.
    const mo = typeof MutationObserver === 'undefined' ? null : new MutationObserver(schedule);
    if (mo) {
      const stageRoot = document.querySelector<HTMLElement>('.chat-stage');
      const feedSlot = document.querySelector<HTMLElement>('.chat-stage__feed');
      const composerSlot = document.querySelector<HTMLElement>('.chat-stage__composer');
      if (stageRoot) mo.observe(stageRoot, { childList: true, attributes: true, attributeFilter: ['class'] });
      if (feedSlot) mo.observe(feedSlot, { childList: true });
      if (composerSlot) mo.observe(composerSlot, { childList: true });
    }
    window.addEventListener('resize', schedule);
    window.visualViewport?.addEventListener('resize', schedule);
    window.visualViewport?.addEventListener('scroll', schedule);
    // ChatFeed сигналит, когда лента с сообщениями появилась/сменилась без изменения размеров
    // слота (загрузка транскрипта, смена чата) — см. GEOMETRY_SYNC в ChatFeed.tsx.
    window.addEventListener('dsh:composer-geometry', schedule);
    // Стартовый экран переезжает в активный анимацией flex-grow — финальный замер после переезда.
    document.addEventListener('transitionend', schedule, true);
    return () => {
      observer?.disconnect();
      mo?.disconnect();
      window.removeEventListener('resize', schedule);
      window.visualViewport?.removeEventListener('resize', schedule);
      window.visualViewport?.removeEventListener('scroll', schedule);
      window.removeEventListener('dsh:composer-geometry', schedule);
      document.removeEventListener('transitionend', schedule, true);
      if (frame) window.cancelAnimationFrame(frame);
      for (const name of [
        '--composer-total-h',
        '--composer-center-x',
        '--composer-field-w',
        '--scroll-right',
        '--scroll-bottom',
      ]) {
        root.style.removeProperty(name);
      }
    };
  }, []);

  // DEVICE_APPROVAL: координаты видимой карточки публикуются в CSS двумя токенами:
  //  `--transient-stack-h` — карточка + зазор, чтобы кнопка «вниз» вставала НАД карточкой;
  //  `--approval-reserve` — добавка к нижнему отступу ленты (`.chat-feed-wrap .feed`), чтобы
  //  последнее сообщение можно было прокрутить выше карточки, а не оставить под ней.
  //  Резерв считается по РЕАЛЬНЫМ прямоугольникам (низ скроллящейся ленты − верх видимого слоя
  //  карточки), поэтому сам подстраивается под вложения/развёрнутый композер, IDE-раскладку и
  //  телефон. Базовый отступ (84/88px под кнопку «вниз») остаётся в CSS: сюда попадает только его
  //  превышение. Карточки нет — резерв снимается в 0, постоянной дыры под лентой не остаётся.
  useEffect(() => {
    const root = document.documentElement;
    const layer = deviceConfirmRef.current;
    let frame = 0;
    const clear = () => {
      root.style.removeProperty('--transient-stack-h');
      root.style.removeProperty('--approval-reserve');
      // Лента могла стоять у хвоста: без резерва низ снова «обычный» — догоняем его.
      window.dispatchEvent(new Event('dsh:approval-reserve'));
    };
    if (!deviceConfirmVisible || !layer) {
      clear();
      return;
    }
    const apply = () => {
      frame = 0;
      if (!layer.isConnected) return;
      const gap = Number.parseFloat(getComputedStyle(root).getPropertyValue('--composer-gap')) || 16;
      const layerRect = layer.getBoundingClientRect();
      const height = Math.round(layerRect.height);
      root.style.setProperty('--transient-stack-h', `${height > 0 ? height + gap : 0}px`);
      const feed = document.querySelector<HTMLElement>('.chat-feed-wrap .feed');
      if (!feed) {
        // Стартовый экран: ленты нет — резервировать нечего, карточка висит над центрированным
        // композером и ничего не перекрывает.
        root.style.removeProperty('--approval-reserve');
        return;
      }
      const feedStyles = getComputedStyle(feed);
      const basePad = Number.parseFloat(feedStyles.getPropertyValue('--feed-pad-base')) || 84;
      const breathing = Number.parseFloat(feedStyles.getPropertyValue('--approval-reserve-gap')) || 12;
      // Столько нижнего отступа нужно, чтобы на дне прокрутки последнее сообщение оказалось выше
      // карточки. Вычитаем базу: в CSS стоит calc(база + резерв).
      const needed = Math.round(feed.getBoundingClientRect().bottom - layerRect.top) + breathing;
      root.style.setProperty('--approval-reserve', `${Math.max(0, needed - basePad)}px`);
      // Лента узнаёт, что свободного места внизу стало больше: если пользователь смотрел хвост,
      // она догоняет низ в том же кадре — последнее сообщение не остаётся под карточкой.
      window.dispatchEvent(new Event('dsh:approval-reserve'));
    };
    const schedule = () => {
      if (frame === 0) frame = window.requestAnimationFrame(apply);
    };
    apply();
    const observer = typeof ResizeObserver === 'undefined' ? null : new ResizeObserver(schedule);
    if (observer) {
      observer.observe(layer);
      // Всё, что двигает композер/ленту (вложения, баннеры, IDE-панель, клавиатура) — перезамер.
      for (const selector of [
        '.chat-stage',
        '.chat-stage__feed',
        '.chat-stage__composer',
        '.inputbar-wrap',
        '.inputbar',
        '.chat-feed-wrap',
      ]) {
        const el = document.querySelector<HTMLElement>(selector);
        if (el) observer.observe(el);
      }
    }
    window.addEventListener('resize', schedule);
    window.visualViewport?.addEventListener('resize', schedule);
    window.visualViewport?.addEventListener('scroll', schedule);
    window.addEventListener('dsh:composer-geometry', schedule);
    document.addEventListener('transitionend', schedule, true);
    return () => {
      observer?.disconnect();
      window.removeEventListener('resize', schedule);
      window.visualViewport?.removeEventListener('resize', schedule);
      window.visualViewport?.removeEventListener('scroll', schedule);
      window.removeEventListener('dsh:composer-geometry', schedule);
      document.removeEventListener('transitionend', schedule, true);
      if (frame) window.cancelAnimationFrame(frame);
      clear();
    };
  }, [deviceConfirmVisible]);

  // AUTO_APPROVAL_GUARD: состояние могло быть записано до того, как автоподтверждение стало активным
  // (гонка с перерисовкой). Карточка уже скрыта, но держать это состояние нельзя: при выключении
  // авторежима оно всплыло бы устаревшим окном.
  useEffect(() => {
    if (pendingActionAutoApproved) setPendingAction(null);
  }, [pendingActionAutoApproved]);

  // SUBSCRIPTION_TIERS: добавлено 2026-09-17
  const [usage, setUsage] = useState<SubscriptionUsage | null>(null);
  const [limitExceeded, setLimitExceeded] = useState<LimitExceededInfo | null>(null);
  // COMPOSER_EDIT: добавлено 2026-10-01 — сообщение, открытое на правку в композере (телефон).
  const [composerEdit, setComposerEditState] = useState<{ id: string; content: string } | null>(null);
  const composerEditRef = useRef(composerEdit);
  const setComposerEdit = useCallback((edit: typeof composerEdit) => {
    composerEditRef.current = edit;
    setComposerEditState(edit);
  }, []);
  // USER_NAME: имя из настроек персонализации — им подписывается приветствие. Пусто — берём из email.
  const [preferredName, setPreferredName] = useState<string | null>(null);
  // UI_EXTRAS: библиотека промптов и палитра быстрых действий (Ctrl+K / Ctrl+P).
  const [promptLibOpen, setPromptLibOpen] = useState(false);
  const [paletteOpen, setPaletteOpen] = useState(false);
  // UI_PREFERENCES: интерфейсные переключатели из «Персонализации» (эффект курсора и скрытие
  // элементов тулбара агента). По умолчанию всё выключено — до загрузки настроек ничего не мигает.
  const [uiPreferences, setUiPreferences] = useState<UiPreferences>(DEFAULT_UI_PREFERENCES);
  // MOBILE_KEYBOARD: на телефоне клавиатура открыта — прячем нижнюю навигацию и нижний отступ,
  // чтобы композер стоял вплотную над клавиатурой, как в Claude.
  const [keyboardOpen, setKeyboardOpen] = useState(false);
  useEffect(() => {
    const vv = window.visualViewport;
    if (!vv) return;
    const update = () => setKeyboardOpen(window.innerHeight - vv.height > 120 || vv.offsetTop > 120);
    update();
    vv.addEventListener('resize', update);
    vv.addEventListener('scroll', update);
    return () => {
      vv.removeEventListener('resize', update);
      vv.removeEventListener('scroll', update);
    };
  }, []);
  // Правка не должна «переезжать» на другой чат: при смене открытого чата режим сбрасывается.
  useEffect(() => {
    setComposerEdit(null);
  }, [activeId, setComposerEdit]);
  // EMAIL_AUTH: добавлено 2026-09-19
  const [authModal, setAuthModal] = useState<AuthMode | null>(null);
  // ADMIN_PANEL: добавлено 2026-09-19
  const [upgradeOpen, setUpgradeOpen] = useState(false);
  const [upgradeFromPods, setUpgradeFromPods] = useState(false);
  // YOOKASSA: добавлено 2026-09-27
  // Идёт создание платежа (кнопки тарифов блокируются) и id платежа, по которому мы вернулись
  // с оплаты — для него открывается окно статуса.
  const [paymentBusy, setPaymentBusy] = useState(false);
  const [paymentReviewId, setPaymentReviewId] = useState<string | null>(null);
  const [paymentReturnId, setPaymentReturnId] = useState<string | null>(null);
  const [route, setRoute] = useState(window.location.hash);
  // SUPPORT: добавлено 2026-09-19
  const [supportOpen, setSupportOpen] = useState(false);
  // SHARE_ADMIN: чат, который пользователь сейчас передаёт администратору (открыт диалог), и
  // состояние отправки — кнопки диалога блокируются, пока запрос в полёте.
  const [shareAdminSession, setShareAdminSession] = useState<ChatSession | null>(null);
  // GOAL: панель долгоживущей цели активного чата.
  const [goalOpen, setGoalOpen] = useState(false);
  const [shareAdminBusy, setShareAdminBusy] = useState(false);
  // SETTINGS: добавлено 2026-09-19
  const [theme, setThemeState] = useState<Theme>(getStoredTheme);
  const [language, setLanguageState] = useState<string>(i18n.language);
  const [settingsOpen, setSettingsOpen] = useState(false);
  // SETTINGS_PRESENCE: экран не исчезает за один кадр — exit-анимация перед размонтированием.
  const settingsPresence = usePresence(settingsOpen, duration.screen);
  const upgradePresence = usePresence(upgradeOpen, duration.screen);
  const supportPresence = usePresence(supportOpen, duration.screen);
  // GET_APP: раздел, с которого открываются настройки (кнопка «Скачать приложение» ведёт в «Десктоп»).
  const [settingsSection, setSettingsSection] = useState<SettingsSection>('general');
  // LOCAL_STORAGE_BUDGET: добавлено 2026-09-24 — переписка открытого чата догружается с сервера.
  const [transcriptLoad, setTranscriptLoad] = useState<{ id: string; failed: boolean } | null>(null);
  // FILE_DROP: добавлено 2026-09-24 (L11) — файлы, брошенные на колонку чата, уходят в композер.
  const [droppedFiles, setDroppedFiles] = useState<{ files: File[]; nonce: number } | null>(null);
  const dropNonceRef = useRef(0);
  // WORKSPACE_DIRTY: добавлено 2026-09-24 — в редакторе рабочей области есть несохранённые вкладки;
  // смена/создание/удаление открытого чата сначала спрашивает подтверждение.
  const [workspaceDirty, setWorkspaceDirty] = useState(false);
  const [pendingLeave, setPendingLeave] = useState<(() => void) | null>(null);
  // LIVE_VOICE_DISABLED: закомментировано временно, см. 2026-09-17
  // const [isLiveOpen, setIsLiveOpen] = useState(false);

  // SESSION_ISOLATION: добавлено 2026-09-24 (H10) — смена аккаунта (или выход) подменяет список
  // чатов ПРЯМО В РЕНДЕРЕ, до коммита: ни один кадр не показывает чаты прошлого пользователя, и
  // открытый чат не может «переехать» в чужой аккаунт. Побочные эффекты (чистка диска, хаба,
  // контекстов ходов) — в эффекте ниже.
  if (storeUser !== userId) {
    setStoreUser(userId);
    setSessions(loadUserSessions(userId));
    setActiveId(uid());
    setIncognito(false);
    setPendingAction(null);
    setAllowAllTaskId(null);
    setTranscriptLoad(null);
  }

  // CHAT_SYNC: добавлено 2026-09-23 — снимок списка чатов для синхронизации с сервером.
  const sessionsRef = useRef(sessions);
  sessionsRef.current = sessions;
  // CHAT_DELETE: тот же приём для активного чата — синхронизация должна знать, какой чат сейчас
  // открыт, чтобы не выдернуть его из-под пользователя при прунинге.
  const activeIdRef = useRef(activeId);
  activeIdRef.current = activeId;
  const storeUserRef = useRef(storeUser);
  storeUserRef.current = storeUser;
  const pendingTranscriptAttachments = useRef(new Map<string, Promise<MessageAttachment[]>>());
  const regeneratingSessions = useRef(new Set<string>());
  const replayAttachments = useCallback(async (message: ChatMessage) => {
    const pending = pendingTranscriptAttachments.current.get(message.id);
    return attachmentsFromMessage(pending ? { attachments: await pending } : message);
  }, []);

  const tokenRef = useRef(token);
  tokenRef.current = token;

  // SESSION_ISOLATION: обновлённый токен того же пользователя просто передаётся клиентам — без
  // переподключения хаба (раньше каждое обновление рвало соединение вместе с подписками хода).
  // Первый эффект компонента: всё, что ниже ходит в API, уже видит актуальный токен.
  useEffect(() => {
    setAuthToken(token);
    signalrService.setToken(token);
    // PHONE_AGENT: плагину — JWT для кнопок уведомления и регистрация push-токена (null — выход).
    setPhoneAuth(token);
  }, [token]);

  useEffect(() => {
    const link = new URL(location.href);
    const setup = pendingSetupPod(link);
    if (!token || !user) {
      // A regular browser opened from the Android app may not share its Conexy session.
      if (setup && !initializing) setAuthModal('login');
      return;
    }
    const podId = setup || link.searchParams.get('pod');
    if (podId && /^[a-f0-9-]{36}$/i.test(podId)) {
      link.searchParams.delete('pod');
      link.searchParams.delete('connectPod');
      window.history.replaceState(null, '', link);
      if (setup) clearSetupPod();
      setPodTarget('pod:' + podId + (setup ? ':plugins' : ''));
      setSidebarOpen(true);
    }
    if (!location.hash.startsWith('#pod-google=')) return;
    const params = new URLSearchParams(location.hash.slice(1));
    window.history.replaceState(null, '', location.pathname + location.search);
    const state = params.get('pod-google');
    const original = takePodGoogleState(state);
    if (!original || !params.get('code')) {
      if (original) { setPodTarget('pod:' + original + ':plugins'); setSidebarOpen(true); }
      showToast(t(params.has('canceled') ? 'pods.connectionCanceled' : 'pods.sourceError'));
      return;
    }
    void podHttp.post('/pods/google/finish', { state, code: params.get('code') })
      .then(({ data }) => {
        if (data.id !== original) throw new Error('Pod mismatch');
        setPodTarget('pod:' + data.id + ':plugins');
        setSidebarOpen(true);
        showToast(t('pods.verifyAccount'));
      }).catch(() => showToast(t('pods.sourceError')));
  }, [token, user, initializing]);

  // TURN_SCOPE: добавлено 2026-09-24 (H6/H7) — вместо одного глобального streamingRef: по контексту
  // на каждый идущий ход, с ключом taskId (и индексом по чату).
  const registryRef = useRef<TurnRegistry | null>(null);
  if (!registryRef.current) registryRef.current = new TurnRegistry();
  const registry = registryRef.current;
  // TASK_COMPLETION_DIAGNOSTICS: добавлено 2026-09-23 — номер тика сторожа для логов.
  const watchdogTickRef = useRef(0);

  // LIVE_VOICE_DISABLED: закомментировано временно, см. 2026-09-17
  // const liveRespondRef = useRef<{ resolve: (text: string) => void; reject: (err: Error) => void } | null>(null);
  const toastTimer = useRef<number | null>(null);
  const mainRef = useRef<HTMLElement | null>(null);
  const isDraggingRef = useRef(false);

  function showToast(message: string) {
    setToast(message);
    if (toastTimer.current) window.clearTimeout(toastTimer.current);
    toastTimer.current = window.setTimeout(() => setToast(null), 2200);
  }

  // EMAIL_AUTH / EMAIL_VERIFICATION: изменено 2026-09-24 — регистрация больше не заканчивается входом:
  // первый шаг возвращает задачу подтверждения, форма переходит к вводу кода, а модалка закрывается
  // уже после confirmEmail (сессия появляется там).
  async function handleAuthSubmit(
    email: string,
    password: string,
    acceptedPolicy: boolean,
    ageAttested: boolean,
  ): Promise<VerificationChallenge | void> {
    if (authModal === 'register') {
      // PRIVACY_POLICY: флаг доходит до бэкенда, который сам отклоняет регистрацию без согласия.
      return register(email, password, acceptedPolicy, ageAttested);
    }
    await login(email, password);
    setAuthModal(null);
  }

  // SESSION_ISOLATION: всё локальное состояние аккаунта чистится по смене userId (см. эффект ниже),
  // поэтому выход — это просто сброс токена.
  function handleLogout() {
    // GITHUB_PAT_PER_USER: личный токен не должен достаться следующему аккаунту в этом браузере.
    clearGitHubToken();
    // PHONE_AGENT: push-токен снимаем, пока JWT ещё действует (logout отзывает токен).
    const phoneSignOut = phoneAgentSignOut(token);
    void phoneSignOut.finally(() => logout());
  }

  // ADMIN_PANEL: добавлено 2026-09-19
  function handleOpenAdmin() {
    window.location.hash = '#/admin';
  }

  function handleUpgrade() {
    setUpgradeFromPods(false);
    setUpgradeOpen(true);
  }

  function handlePodsUpgrade() {
    setUpgradeFromPods(true);
    setLimitExceeded(null);
    if (isMobile) setSidebarOpen(false);
    setUpgradeOpen(true);
  }

  // COWORK_BUDGET: добавлено 2026-09-26 — Cowork доступен только на платных тарифах; признак берём
  // из снимка лимитов (нулевой бюджет = режим не входит в тариф), чтобы фронт не знал списка тарифов.
  // Пока снимок не приехал, ничего не блокируем: мигать замком на секунду хуже, чем показать режим,
  // который сервер всё равно откажет с понятной причиной.
  const coworkLocked = usage !== null && usage.coworkLimit <= 0;

  // ORCHESTRA: добавлено 2026-09-28 — «Оркестр агентов» есть только на Max (админ — как Max).
  // Признак берём из снимка тарифа, который приходит с сервера, чтобы не дублировать правила тарифов.
  // TIER_DISPLAY: профиль грузится один раз при входе, а снимок лимитов обновляется после каждого хода и
  // уже учитывает срок оплаты. Иначе подписка, истёкшая при открытом приложении, висела бы в виджете.
  const displayUser = useMemo(
    () => (user && usage?.tier ? { ...user, tier: usage.tier } : user),
    [user, usage?.tier],
  );

  const orchestraAvailable = ['max', 'promax', 'ultra', 'admin'].includes(
    (usage?.tier ?? '').toLowerCase(),
  );

  function handleOpenSupport() {
    setSupportOpen(true);
  }

  function handleUpgradeBuy(planId: string, receiptEmail: string) {
    if (paymentBusy || isPlayConsumptionOnly()) return;
    setPaymentBusy(true);
    void createPayment(planId, receiptEmail)
      .then((result) => {
        // Уходим на страницу оплаты ЮKassa; назад браузер вернётся на return_url (см. PaymentReturnModal).
        window.location.href = result.confirmationUrl;
      })
      .catch((e) => {
        setPaymentBusy(false);
        if (e instanceof CheckoutStorageError) {
          showToast(t('payment.storageRequired'));
          return;
        }
        if (e instanceof CheckoutReferenceError) {
          setUpgradeOpen(false);
          setPaymentReviewId(e.paymentId);
          setPaymentReturnId(e.paymentId);
          return;
        }
        const response = (e as { response?: { status?: number; data?: { error?: string; paymentId?: string } } })?.response;
        if (response?.status === 409 && response.data?.error === 'PAYMENT_REVIEW' && response.data.paymentId) {
          setUpgradeOpen(false);
          setPaymentReviewId(response.data.paymentId);
          setPaymentReturnId(response.data.paymentId);
          return;
        }
        if (receiptErrorCode(e) === 'RECEIPT_EMAIL_INVALID') {
          showToast(t('receipts.invalidEmail'));
          return;
        }
        showToast(response?.status === 503 ? t('payment.notConfigured') : t('payment.createFailed'));
      });
  }

  // SETTINGS: добавлено 2026-09-19 — theme/language changes apply immediately and persist.
  function handleThemeChange(next: Theme) {
    setThemeState(next);
    setTheme(next);
  }

  function handleLanguageChange(lang: string) {
    setLanguageState(lang);
    setLanguage(lang);
  }

  // ADMIN_PANEL: добавлено 2026-09-19 — hash-based routing for the admin page.
  useEffect(() => {
    const onHash = () => setRoute(window.location.hash);
    window.addEventListener('hashchange', onHash);
    return () => window.removeEventListener('hashchange', onHash);
  }, []);

  // YOOKASSA: добавлено 2026-09-27 — возврат с оплаты. ЮKassa редиректит на return_url с
  // ?payment=return&pid=<наш id платежа>; параметры сразу убираем из адресной строки, чтобы
  // перезагрузка страницы не открывала окно статуса заново.
  useEffect(() => {
    const params = new URLSearchParams(window.location.search);
    // Keep pid in the SSO destination until the initial session probe finishes.
    if (initializing || params.get('payment') !== 'return') return;

    const pid = params.get('pid');
    params.delete('payment');
    params.delete('pid');
    const query = params.toString();
    window.history.replaceState(
      {},
      '',
      `${window.location.pathname}${query ? `?${query}` : ''}${window.location.hash}`,
    );

    if (pid) setPaymentReturnId(pid);
  }, [initializing]);

  // ORCHESTRA: если тариф перестал позволять оркестр (например, истёк Max), тумблер сбрасываем —
  // иначе выключенная кнопка осталась бы включённой в состоянии и флаг уходил бы на сервер.
  useEffect(() => {
    if (!orchestraAvailable) setOrchestra(false);
  }, [orchestraAvailable]);

  const isAdminRoute = route.startsWith('#/admin');
  // LEGAL_DOCS: добавлено 2026-09-25 — правовые документы доступны и гостю, поэтому маршрут
  // проверяется независимо от профиля и токена.
  const legalDoc = legalDocFromHash(route);
  // SHARE_PUBLIC: публичный чат тоже доступен без входа.
  const sharedToken = sharedTokenFromHash(route);

  // ADMIN_PANEL_FIX: добавлено 2026-09-23 — маршрут админки решается ЯВНО.
  // Раньше при `user === null` (профиль ещё не приехал или /auth/me упал) не выполнялось ни одно из
  // условий: админка не рендерилась, авторедирект не срабатывал (он требует непустого user), и
  // клик по пункту меню выглядел как «ничего не произошло». Плюс авторедирект молча менял хеш, так
  // что пользователь не понимал, почему экран не открылся. Теперь на `#/admin` всегда есть
  // определённый исход: загрузка (пока профиль неизвестен), явное «нет доступа» или сама панель.
  // ADMIN_GUEST: изменено 2026-09-24 (L13) — гость видит приглашение войти, а не вечную «Загрузку…»,
  // и окончательно упавший /auth/me показывает ошибку с повтором.
  const adminView = (() => {
    if (!isAdminRoute) return null;

    const backToChat = (
      <button className="admin-btn" type="button" onClick={() => { window.location.hash = ''; }}>
        {t('admin.backToChat')}
      </button>
    );

    if (!user) {
      if (!token && !initializing) {
        return (
          <div className="route-fallback">
            <p className="route-fallback__text">{t('sync.adminSignIn')}</p>
            <button className="admin-btn" type="button" onClick={() => setAuthModal('login')}>
              {t('sidebar.login')}
            </button>
            {backToChat}
            {authModal && (
              <AuthModal
                mode={authModal}
                onSubmit={handleAuthSubmit}
                onConfirmCode={confirmEmail}
                onResendCode={resendCode}
                onRequestReset={requestPasswordReset}
                onResetPassword={resetPassword}
                onSwitchMode={() => setAuthModal(authModal === 'login' ? 'register' : 'login')}
                onClose={() => setAuthModal(null)}
              />
            )}
          </div>
        );
      }

      if (profileFailed) {
        return (
          <div className="route-fallback">
            <p className="route-fallback__text">{t('sync.profileFailed')}</p>
            <button className="admin-btn" type="button" onClick={reloadProfile}>
              {t('sync.retry')}
            </button>
            {backToChat}
          </div>
        );
      }

      return (
        <div className="route-fallback">
          <span className="route-fallback__spinner" aria-hidden="true" />
          <p className="route-fallback__text">{t('common.loading')}</p>
          {backToChat}
        </div>
      );
    }

    if (!user.isAdmin) {
      return (
        <div className="route-fallback">
          <p className="route-fallback__text">{t('admin.noAccess')}</p>
          {backToChat}
        </div>
      );
    }

    return null; // admin and authenticated -> the panel is rendered below
  })();

  // CHAT_SYNC: добавлено 2026-09-23
  // Список чатов раньше жил только в localStorage этого браузера — отсюда «разные чаты» на ПК и
  // телефоне под одним аккаунтом. Теперь список сверяется с сервером, и чаты, которых локально нет
  // (созданные на другом устройстве), подтягиваются вместе с историей.
  // Существующие локальные чаты НЕ перезаписываются: в них больше состояния (шаги агента, вложения,
  // todo), и они свежее, чем то, что успело доехать до истории.
  // CHAT_SYNC_FOCUS: добавлено 2026-09-23 — сверка вызывается не только при появлении токена, но и
  // при возвращении пользователя во вкладку (focus/visibilitychange), с debounce ниже.
  const chatSyncRef = useRef({ inFlight: false, lastStartedAt: 0, lastToken: null as string | null });
  // CHAT_RENAME: имена, переименованные локально, вместе со временем. Ответ синхронизации, ушедший
  // на сервер ДО переименования, содержит старое имя — без этой защиты он откатил бы только что
  // введённое название обратно.
  const recentRenamesRef = useRef(new Map<string, { title: string; at: number }>());
  // CHAT_PIN: то же самое для закрепления — иначе ответ синхронизации, ушедший до переключения,
  // вернул бы старый флаг и чат «отклеился» бы на глазах.
  const recentPinsRef = useRef(new Map<string, { isPinned: boolean; at: number }>());
  // CHAT_HIDE: время последнего скрытия/показа — синхронизация, ушедшая раньше, его не отменяет.
  const recentHidesRef = useRef(new Map<string, number>());
  // CHAT_PIN_PENDING: закрепления, которые сервер ещё не знает (у чата нет ни одной строки истории:
  // `remote` ставится сразу после отправки задачи, а история пишется в конце хода). Такой пин
  // остаётся локальным и повторяется при следующей сверке — иначе сервер вернул бы false и
  // закрепление молча пропадало бы.
  const pendingPinsRef = useRef(new Map<string, boolean>());
  // LOCAL_STORAGE_BUDGET: чаты, чья переписка прямо сейчас грузится с сервера.
  const transcriptLoadingRef = useRef(new Set<string>());
  // CHAT_SHARE: см. эффект открытия ссылки ниже.
  const openedLinkRef = useRef<string | null>(null);
  // CHAT_SHARE_LINK: id чата, который уже запрашивали у сервера по ссылке (один запрос на ссылку).
  const linkFetchRef = useRef<string | null>(null);
  // ISLAND_ARTIFACT_DEEPLINK: /desktop?chat=<id>&artifact=<identifier> — ссылка из кнопки «Открыть»
  // у артефакта в островке. Целевой чат и id артефакта держим в refs, пока не откроем сессию.
  const deepLinkChatRef = useRef<string | null>(null);
  const deepLinkArtifactRef = useRef<string | null>(null);
  const deepLinkFetchRef = useRef<string | null>(null);
  // TURN_SCOPE (H7): для какого пользователя уже подхвачены ходы, оставшиеся после перезагрузки.
  const adoptedForRef = useRef<string | null>(null);

  // CHAT_STORAGE: добавлено 2026-09-24 (M22, L13) — кеш чатов на диске: по ключу на чат, только
  // изменённые, не чаще раза в 500 мс (раньше — весь список на КАЖДЫЙ токен стрима).
  const persistenceRef = useRef<ChatPersistence | null>(null);
  useEffect(() => {
    if (!storeUser) return;
    const persistence = new ChatPersistence(storeUser, (chatId) =>
      chatId === activeIdRef.current ||
      Boolean(registry.bySession(chatId)) ||
      isSessionStreaming(sessionsRef.current.find((s) => s.id === chatId)),
    );
    persistence.seed(sessionsRef.current);
    persistenceRef.current = persistence;
    return () => {
      persistence.dispose(true);
      if (persistenceRef.current === persistence) persistenceRef.current = null;
    };
  }, [storeUser, registry]);

  useEffect(() => {
    // INCOGNITO_CHAT: добавлено 2026-09-20 — incognito chats stay in memory for the current
    // visit only; the persistence layer never writes them.
    const persistence = persistenceRef.current;
    if (!persistence || persistence.userId !== storeUser) return;
    persistence.schedule(sessions);
  }, [sessions, storeUser]);

  // TWO_TABS: добавлено 2026-09-24 (L13) — другая вкладка того же пользователя изменила чат: берём её
  // версию. Раньше каждая вкладка записывала свой снимок ВСЕГО списка и затирала чужие изменения.
  // Чат, в котором эта вкладка сама ведёт генерацию, не трогаем: её копия свежее.
  useEffect(() => {
    if (!storeUser) return;
    const onStorage = (e: StorageEvent) => {
      if (e.storageArea !== window.localStorage) return;
      const chatId = chatIdFromStorageKey(e.key, storeUser);
      if (!chatId || registry.bySession(chatId)) return;
      const incoming = parseStoredSession(e.newValue);
      setSessions((prev) => {
        const index = prev.findIndex((s) => s.id === chatId);
        if (!incoming) {
          // Removed in the other tab (deleted or pruned). The chat open here stays on screen.
          if (index < 0 || chatId === activeIdRef.current) return prev;
          persistenceRef.current?.acknowledge(chatId, null);
          return prev.filter((s) => s.id !== chatId);
        }
        const current = index >= 0 ? prev[index] : undefined;
        // The other tab only evicted its cached messages to save space; ours are still good.
        const next = current && incoming.needsTranscript && current.messages.length > 0
          ? { ...incoming, messages: current.messages, needsTranscript: current.needsTranscript, createdAt: current.createdAt }
          : incoming;
        persistenceRef.current?.acknowledge(chatId, next);
        if (index < 0) return [next, ...prev];
        const copy = prev.slice();
        copy[index] = next;
        return copy;
      });
    };
    window.addEventListener('storage', onStorage);
    return () => window.removeEventListener('storage', onStorage);
  }, [storeUser, registry]);

  // SESSION_ISOLATION: добавлено 2026-09-24 (H10) — выход или вход другого пользователя. Раньше
  // logout чистил только токен: следующий человек за этим браузером видел чужие чаты и мог
  // продолжить чужой агентский чат (в чужой рабочей области).
  const prevUserRef = useRef(userId);
  useEffect(() => {
    const previous = prevUserRef.current;
    if (previous === userId) return;
    prevUserRef.current = userId;

    registry.clear();
    recentRenamesRef.current.clear();
    recentPinsRef.current.clear();
    pendingPinsRef.current.clear();
    transcriptLoadingRef.current.clear();
    openedLinkRef.current = null;
    adoptedForRef.current = null;
    chatSyncRef.current.lastToken = null;
    setUsage(null);
    if (previous) clearUserSessions(previous);
    console.info('[Session] account changed; local state of the previous account cleared', {
      hadPreviousAccount: Boolean(previous),
      signedIn: Boolean(userId),
    });
  }, [userId, registry]);

  // SUBSCRIPTION_TIERS: добавлено 2026-09-17
  async function refreshUsage() {
    if (!tokenRef.current) return;
    try {
      setUsage(await getSubscriptionUsage());
    } catch {
      // Best-effort; the indicator simply stays unchanged on transient failures.
    }
  }

  // LIMIT_RESET: сброс всех лимитов (акция Pro+) — берём обновлённый расход прямо из ответа.
  async function handleLimitsReset() {
    try {
      setUsage(await resetLimits());
      showToast(t('limits.resetDone'));
    } catch {
      showToast(t('limits.resetError'));
    }
  }

  useEffect(() => {
    void refreshUsage();
    // eslint-disable-next-line react-hooks/exhaustive-deps
  }, [token]);

  // USAGE_SYNC: счётчики на сервере общие для сайта, приложения и десктопа, но сайт перечитывал их
  // только после своих ответов — расход с десктопа не был виден до перезагрузки. Теперь обновляем
  // при возврате в окно и раз в минуту, пока вкладка видна.
  useEffect(() => {
    if (!token) return;
    const onVisible = () => {
      if (document.visibilityState === 'visible') void refreshUsage();
    };
    const timer = window.setInterval(onVisible, 60_000);
    window.addEventListener('focus', onVisible);
    document.addEventListener('visibilitychange', onVisible);
    return () => {
      window.clearInterval(timer);
      window.removeEventListener('focus', onVisible);
      document.removeEventListener('visibilitychange', onVisible);
    };
    // eslint-disable-next-line react-hooks/exhaustive-deps
  }, [token]);

  // BUGFIX_PERF: добавлено 2026-09-21
  // MessageBubble is memoised, which only helps if the callbacks it receives keep one identity
  // for the whole session. The handlers below therefore read the mutable inputs through this
  // latest-values ref instead of closing over state that changes on every streamed token.
  const activeSession = sessions.find((s) => s.id === activeId) ?? null;
  const students = activeTab === 'students';
  const isAgent = activeTab === 'projects';
  const chatTab = !isAgent && !students;
  const incognitoActive = incognito && chatTab;

  // LIMIT_LOCK: изменено 2026-11-17 — блокировка работает для ВСЕХ пулов: Flash, Pro, Coder и Cowork.
  // Для чата это запросы выбранной модели, для агента — токены Coder/Cowork. Раньше здесь были только
  // агентские пулы, поэтому у Flash/Pro лимит обнаруживался лишь ответом 429 посреди генерации.
  const currentPool = limitPoolForModel(usage, model);
  const limitReached = isLimitPoolExhausted(currentPool);
  // Сервер мог отказать раньше, чем обновился снимок расхода: держим экран, пока отказ не снят.
  // Отказ привязан к своему пулу: лимит Flash не должен запирать Pro после смены модели.
  const exceededKey = limitExceeded ? EXCEEDED_POOL_KEY[limitExceeded.limit] : undefined;
  const serverLocked =
    limitExceeded !== null && (exceededKey === undefined || currentPool === null || exceededKey === currentPool.key);
  const limitsLocked = limitReached || serverLocked;

  const liveRef = useRef({} as {
    token: string | null;
    sessions: ChatSession[];
    activeId: string | null;
    activeTab: ChatSessionKind;
    model: ConexyModel;
    thinking: boolean;
    reasoningEffort: ReasoningEffort;
    smartSearch: boolean;
    // ORCHESTRA: пожелание клиента; сервер сам решает, разрешён ли оркестр на тарифе.
    orchestra: boolean;
    students: boolean;
    incognitoActive: boolean;
    sessionIncognito: boolean;
    sessionTaskId: string | undefined;
    pendingAction: PendingActionPayload | null;
    // AUTO_APPROVAL_GUARD: задача, для которой включено автоподтверждение (событие должно её видеть).
    allowAllTaskId: string | null;
    showToast: (message: string) => void;
    refreshUsage: () => Promise<void>;
    t: typeof t;
  });
  liveRef.current = {
    token,
    sessions,
    activeId,
    activeTab,
    model,
    thinking,
    reasoningEffort,
    smartSearch,
    orchestra,
    students,
    incognitoActive,
    sessionIncognito: activeSession?.incognito ?? false,
    sessionTaskId: activeSession?.taskId,
    pendingAction,
    allowAllTaskId,
    showToast,
    refreshUsage,
    t,
  };

  // ---------------------------------------------------------------------------------------------
  // TURN_SCOPE: добавлено 2026-09-24 (H6/H7/M17, контракты C-1/C-5/C-6) — жизненный цикл хода.
  // Функции ниже пересоздаются на каждый рендер; долгоживущие обработчики (SignalR, сторож,
  // мемоизированные колбэки пузырей) зовут их через opsRef, поэтому всегда видят свежие значения.
  // ---------------------------------------------------------------------------------------------

  /** The turn an event belongs to, by its scope id (C-1). */
  function resolveTurn(scopeId?: string): TurnContext | undefined {
    if (scopeId) return registry.byTask(scopeId) ?? registry.bySession(scopeId);
    // An older backend sends no scope id: that is only unambiguous with exactly one live turn.
    const all = registry.all();
    return all.length === 1 ? all[0] : undefined;
  }

  /** The chat an event belongs to: its turn's chat, or a chat-scoped (workspace) event's chat. */
  function resolveChatId(scopeId?: string): string | null {
    const ctx = resolveTurn(scopeId);
    if (ctx) return ctx.sessionId;
    if (!scopeId) return null;
    const lower = scopeId.toLowerCase();
    return sessionsRef.current.find((s) => s.id.toLowerCase() === lower)?.id ?? null;
  }

  function dropEvent(event: string, scopeId?: string) {
    // Not a warning: late tokens of a turn the user already stopped land here by design.
    console.debug('[signalr] dropped an event without a matching turn', { event, scopeId });
  }

  function patchTurn(ctx: TurnContext, updater: (m: ChatMessage) => ChatMessage) {
    setSessions((prev) =>
      updateMessage(prev, ctx.sessionId, ctx.messageId, (m) => (m.status === 'streaming' ? updater(m) : m)),
    );
  }

  // INTERLEAVED_STREAM: the block feed exists for the agent tabs only — the plain chat and students
  // paths keep rendering from `content` alone, exactly as before.
  function isAgentSession(sessionId: string): boolean {
    return sessionsRef.current.find((s) => s.id === sessionId)?.kind === 'projects';
  }

  /** Answer text: into the flat field (copy, export, persistence) and into the chronological feed. */
  function appendTurnText(m: ChatMessage, sessionId: string, slice: string): ChatMessage {
    return {
      ...m,
      content: m.content + slice,
      currentAction: null,
      blocks: isAgentSession(sessionId) ? appendTextBlock(m.blocks ?? [], slice) : m.blocks,
    };
  }

  // SMOOTH_STREAM: queue one network chunk for the given turn and make sure a frame is scheduled.
  function enqueueContentToken(ctx: TurnContext, delta: string) {
    const key = `${ctx.sessionId}:${ctx.messageId}`;
    const entry = tokenQueueRef.current.get(key);
    if (entry) entry.text += delta;
    else tokenQueueRef.current.set(key, { ctx, text: delta, thinking: '' });
    scheduleTokenFrame();
  }

  // STREAM_FLICKER_FIX: reasoning-токены тоже идут через покадровую очередь. Раньше каждый чанк
  // сразу писался в state — текст размышления рос сетевыми рывками, а на мобильном каждая пачка
  // токенов вызывала отдельный ре-рендер ленты.
  function enqueueThinkingToken(ctx: TurnContext, delta: string) {
    const key = `${ctx.sessionId}:${ctx.messageId}`;
    const entry = tokenQueueRef.current.get(key);
    if (entry) entry.thinking += delta;
    else tokenQueueRef.current.set(key, { ctx, text: '', thinking: delta });
    scheduleTokenFrame();
  }

  function scheduleTokenFrame() {
    if (tokenFrameRef.current === null) {
      tokenFrameRef.current = window.requestAnimationFrame(releaseContentTokens);
    }
  }

  /** How many buffered characters one frame releases: calm pace, faster when a backlog builds up. */
  function tokenSliceSize(backlog: number): number {
    return backlog > TOKEN_BACKLOG_ACCELERATE
      ? Math.min(FAST_TOKEN_CHARS_PER_FRAME, Math.ceil(backlog / 4))
      : Math.min(MAX_TOKEN_CHARS_PER_FRAME, Math.max(MIN_TOKEN_CHARS_PER_FRAME, Math.ceil(backlog / 8)));
  }

  /**
   * SMOOTH_STREAM: one frame's worth of text, for every turn still buffering. A small backlog is
   * released a couple of characters at a time (smooth); a large one is flushed faster so the answer
   * never lags behind the network by more than a few frames. Answer AND reasoning are released in
   * the same frame — one state update per turn per frame; steps and statuses still go straight
   * through.
   */
  function releaseContentTokens() {
    tokenFrameRef.current = null;
    for (const [key, entry] of tokenQueueRef.current) {
      if (entry.text.length === 0 && entry.thinking.length === 0) {
        tokenQueueRef.current.delete(key);
        continue;
      }
      const take = tokenSliceSize(entry.text.length);
      const takeThinking = tokenSliceSize(entry.thinking.length);
      const slice = entry.text.slice(0, take);
      const thinkingSlice = entry.thinking.slice(0, takeThinking);
      entry.text = entry.text.slice(take);
      entry.thinking = entry.thinking.slice(takeThinking);
      patchTurn(entry.ctx, (m) => {
        // Hide the live action badge as soon as the final answer starts streaming.
        let next = slice ? appendTurnText(m, entry.ctx.sessionId, slice) : m;
        if (thinkingSlice) {
          next = {
            ...next,
            thinking: (next.thinking ?? '') + thinkingSlice,
            // ATTACHMENT_PILL: модель начала рассуждать — «обрабатываю вложение» больше не актуально.
            currentAction: next.currentAction?.stage === 'processing' ? null : next.currentAction,
            blocks: isAgentSession(entry.ctx.sessionId)
              ? appendThoughtBlock(next.blocks ?? [], thinkingSlice)
              : next.blocks,
          };
        }
        return next;
      });
      if (entry.text.length === 0 && entry.thinking.length === 0) tokenQueueRef.current.delete(key);
    }
    if (tokenQueueRef.current.size > 0) {
      tokenFrameRef.current = window.requestAnimationFrame(releaseContentTokens);
    }
  }

  /** Text still waiting in the frame queue for one turn, removed from it. */
  function drainContentTokens(sessionId: string, messageId: string): { text: string; thinking: string } {
    const key = `${sessionId}:${messageId}`;
    const entry = tokenQueueRef.current.get(key);
    if (!entry) return { text: '', thinking: '' };
    tokenQueueRef.current.delete(key);
    return { text: entry.text, thinking: entry.thinking };
  }

  /** Finds the assistant message of a task that is no longer (or never was) tracked here. */
  function findMessageByTask(taskId: string, includeStopped: boolean): TurnTarget | null {
    const lower = taskId.toLowerCase();
    for (const s of sessionsRef.current) {
      for (let i = s.messages.length - 1; i >= 0; i -= 1) {
        const m = s.messages[i];
        if (m.role !== 'assistant' || m.taskId?.toLowerCase() !== lower) continue;
        const eligible = m.status === 'streaming' || (includeStopped && m.status === 'stopped');
        return eligible ? { sessionId: s.id, messageId: m.id, taskId: m.taskId } : null;
      }
      // Data cached before 2026-09-24: the turn id lived only on the session.
      if (s.taskId?.toLowerCase() === lower) {
        const last = s.messages[s.messages.length - 1];
        if (last?.role === 'assistant' && last.status === 'streaming' && !last.taskId && !last.awaitingTaskId) {
          return { sessionId: s.id, messageId: last.id, taskId };
        }
      }
    }
    return null;
  }

  /** Writes the final state of a turn into its own message (never "the current" one). */
  function finalizeTurn(target: TurnTarget, outcome: TurnOutcome, opts: FinalizeOptions = {}) {
    const translate = liveRef.current.t;
    // SMOOTH_STREAM: whatever the frame queue still holds belongs to this answer. Drained here —
    // outside the state updater, which must stay pure — so a stopped turn keeps every character
    // that the server already sent, instead of losing the last few frames of it.
    const drained = drainContentTokens(target.sessionId, target.messageId);
    const buffered = drained.text;
    const bufferedThinking = drained.thinking;
    // INTERLEAVED_STREAM: the feed is closed in the same step as the flat fields — the buffered text
    // first, then (for a finished turn) the server's answer over the streamed one. Read from the same
    // snapshot the updater below works on, so both stay in agreement. Buffered reasoning lands in
    // its thought block before the feed closes, so no thinking token is lost on stop/finish.
    const snapshotBlocks =
      sessionsRef.current.find((s) => s.id === target.sessionId)?.messages.find((m) => m.id === target.messageId)
        ?.blocks ?? [];
    const closedBlocks = isAgentSession(target.sessionId)
      ? closeFeedBlocks(
          bufferedThinking ? appendThoughtBlock(snapshotBlocks, bufferedThinking) : snapshotBlocks,
          buffered,
          outcome === 'complete' ? opts.result : undefined,
        )
      : undefined;
    setSessions((prev) => {
      let changed = false;
      // VERSIONS: the finished answer replaces the placeholder of its own version, so switching
      // versions later never shows an empty variant. VERSIONS_SNAPSHOT: кроме текста фиксируем ленту
      // и размышления — иначе переключение версии на агентской вкладке оставляло бы на экране чужой ход.
      const stampVersion = (m: ChatMessage): ChatMessage => {
        if (!m.versions?.length || m.activeVersion == null) return m;
        return {
          ...m,
          versions: m.versions.map((v, i) =>
            i === m.activeVersion ? { ...v, content: m.content, thinking: m.thinking, blocks: m.blocks } : v,
          ),
        };
      };
      const next = updateMessage(prev, target.sessionId, target.messageId, (m) => {
        const eligible = m.status === 'streaming' || (opts.allowFromStopped === true && m.status === 'stopped');
        if (!eligible) return m;
        changed = true;
        const base: ChatMessage = {
          ...m,
          content: buffered ? m.content + buffered : m.content,
          thinking: bufferedThinking ? (m.thinking ?? '') + bufferedThinking : m.thinking,
          blocks: closedBlocks ?? m.blocks,
          steps: closeSteps(m.steps),
          awaitingTaskId: undefined,
        };
        if (outcome === 'complete') {
          // H7: the stored result is the FULL answer. The streamed text can miss tokens that went by
          // while the socket or the page was down, so it no longer wins over the result.
          // ONCOMPLETED_NO_CLOBBER: но пустой или более короткий результат не имеет права стирать
          // уже показанный ответ — бэкенд раньше собирал итог из последнего пустого хода, и payload
          // состоял из одних приписок + Change Summary. Для агентской ленты результат ДОПОЛНЯЕТ
          // живой текст (приписки и Change Summary), для чата — заменяет, если он не короче.
          return stampVersion({
            ...base,
            status: 'complete',
            content: resolveFinalContent(base.content, opts.result, isAgentSession(target.sessionId)),
            error: undefined,
          });
        }
        if (outcome === 'stopped') return stampVersion({ ...base, status: 'stopped' });
        return stampVersion({ ...base, status: 'error', error: opts.error || translate('agent.taskFailed') });
      });
      if (!changed) return prev;
      const status = outcome === 'complete' ? 'Completed' : outcome === 'stopped' ? 'Stopped' : 'Failed';
      return updateSession(next, target.sessionId, (s) => ({ ...s, status }));
    });
  }

  // COMMAND_CONFIRM: a finished task never auto-approves, and the backend drops the flag in its own
  // finally block. Only the task that finished is cleared — another chat's card stays.
  function clearTaskApprovals(taskId?: string) {
    const lower = taskId?.toLowerCase();
    setPendingAction((p) => (p && (!lower || p.taskId?.toLowerCase() === lower) ? null : p));
    setAllowAllTaskId((id) => (id && (!lower || id.toLowerCase() === lower) ? null : id));
  }

  /** A terminal event (OnCompleted / OnError / OnStopped) finalizes ONLY its own turn. */
  function finishFromServer(taskId: string | undefined, outcome: TurnOutcome, opts: FinalizeOptions) {
    const ctx = taskId ? registry.byTask(taskId) : resolveTurn(undefined);
    const effectiveTaskId = taskId ?? ctx?.taskId;
    // TASK_COMPLETION_WATCHDOG: a turn this page no longer tracks is still found by its task id, so a
    // finished run can never leave the transcript stuck in "streaming".
    const target: TurnTarget | null = ctx
      ? { sessionId: ctx.sessionId, messageId: ctx.messageId, taskId: ctx.taskId }
      : effectiveTaskId
        ? findMessageByTask(effectiveTaskId, outcome === 'complete')
        : null;

    clearTaskApprovals(effectiveTaskId);
    // The turn is over either way: its task group is not needed any more (and is not re-joined
    // after every reconnect).
    if (effectiveTaskId) void signalrService.leaveTask(effectiveTaskId).catch(() => undefined);
    if (!target) {
      dropEvent(`terminal:${outcome}`, taskId);
      return;
    }
    if (ctx) registry.end(ctx);
    // A run the user stopped that still completed on the server shows the stored answer.
    finalizeTurn(target, outcome, { ...opts, allowFromStopped: outcome === 'complete' && !ctx });
    // SUBSCRIPTION_TIERS: добавлено 2026-09-17
    if (outcome !== 'stopped') void refreshUsage();
  }

  // CHAT_OWNERSHIP: добавлено 2026-09-24 (C-2 403 / C-6) — чат принадлежит другому аккаунту.
  function markChatForbidden(chatId: string) {
    const translate = liveRef.current.t;
    const ctx = registry.bySession(chatId);
    if (ctx) registry.end(ctx);
    setSessions((prev) =>
      updateSession(prev, chatId, (s) => ({
        ...s,
        forbidden: true,
        status: isSessionStreaming(s) ? 'Failed' : s.status,
        messages: s.messages.map((m) =>
          m.status === 'streaming'
            ? { ...m, status: 'error', error: translate('sync.chatForbidden'), steps: closeSteps(m.steps), awaitingTaskId: undefined }
            : m,
        ),
      })),
    );
    if (chatId === activeIdRef.current) showToast(translate('sync.chatForbidden'));
  }

  /** Joins the turn's task group and its chat's workspace group; a refusal is final (C-6). */
  async function joinTurnGroups(target: { sessionId: string; taskId?: string }) {
    // AGENT_EVENT_GROUPS: добавлено 2026-09-22 — бэкенд вещает в ДВЕ разные группы:
    //   * task_{taskId}  — раннер и воркер (OnAgentStatus, pending_confirmation, OnCompleted…);
    //   * task_{chatId}  — сервисы bash и редактора (started/completed/failed, TerminalOutput,
    //                      BuildProblems), потому что для них этот id — ещё и ключ воркспейса.
    // DEPLOY_WINDOW_GRACEFUL_ERRORS: подписка на группы не должна ронять отправку. Задача на
    // бэкенде УЖЕ принята, а событий мы не увидим только до того, как связь вернётся — сторож
    // (resyncTurn → joinTurnGroups) дозальёт группы сам.
    const ids = [target.taskId, target.sessionId].filter((id): id is string => Boolean(id));
    for (const id of ids) {
      try {
        await signalrService.ensureGroup(id);
      } catch (e) {
        // onJoinForbidden already marked the chat; retrying would just loop.
        if (isForbiddenJoinError(e)) return;
        console.warn('[signalr] joining the turn groups failed; the watchdog will retry', { id, error: String(e) });
      }
    }
  }

  // SIGNALR_RESILIENCE: добавлено 2026-09-22
  /**
   * Сверяет ход выполнения с сервером после обрыва связи (или перезагрузки страницы). События,
   * прошедшие пока сокет лежал, потеряны навсегда, поэтому единственный источник правды — сама
   * запись задачи. Без этого UI продолжал крутить спиннер по уже завершившейся задаче.
   */
  async function resyncTurn(target: TurnTarget & { taskId: string }, tick = 0, allowFromStopped = false): Promise<void> {
    const translate = liveRef.current.t;
    try {
      const res = await getTaskStatus(target.taskId);
      const status = (res.status ?? '').toLowerCase();
      const ctx = registry.byTask(target.taskId);

      // TASK_COMPLETION_WATCHDOG: добавлено 2026-09-22
      // TASK_COMPLETION_DIAGNOSTICS: расширено 2026-09-23 — при следующем воспроизведении
      // «висит генерация» по этой строке видно ЦЕЛИКОМ решение сторожа.
      console.info('[Watchdog] poll', { taskId: target.taskId, tick, status, resultChars: res.result?.length ?? 0 });

      if (status === 'running' || status === 'pending') {
        // Задача жива: гарантируем членство в её группах, чтобы поток событий возобновился.
        if (ctx) void joinTurnGroups(ctx);
        return;
      }

      // TASK_COMPLETION_WATCHDOG: терминальный статус на сервере означает, что мы больше не в стриме.
      if (ctx) registry.end(ctx);
      const session = sessionsRef.current.find((s) => s.id === target.sessionId);
      const outcome: TurnOutcome = status === 'completed' ? 'complete' : status === 'cancelled' ? 'stopped' : 'error';
      finalizeTurn(target, outcome, {
        // An incognito task record keeps only a placeholder instead of the answer.
        result: session?.incognito ? undefined : (res.result ?? undefined),
        error: res.result || translate('agent.taskFailed'),
        allowFromStopped,
      });
      clearTaskApprovals(target.taskId);
      void signalrService.leaveTask(target.taskId).catch(() => undefined);

      console.info('[Watchdog] finalizing turn from server state', {
        sessionId: target.sessionId,
        taskId: target.taskId,
        tick,
        status,
        wasStreaming: Boolean(ctx),
      });
    } catch (err) {
      if (httpStatus(err) === 404) {
        // The task record does not exist for this account: polling it again cannot help.
        const ctx = registry.byTask(target.taskId);
        if (ctx) registry.end(ctx);
        finalizeTurn(target, 'error', { error: translate('agent.taskFailed'), allowFromStopped });
        console.warn('[Watchdog] task not found; turn closed', { taskId: target.taskId, tick });
        return;
      }
      // Недоступная задача не фатальна — транскрипт остаётся как есть. Но молчать нельзя:
      // именно проглатывание ошибки опроса делало баг невидимым (502 от прокси = вечный спиннер).
      console.warn('[Watchdog] could not read task state', { taskId: target.taskId, tick, error: String(err) });
    }
  }

  // H7: ход, начатый до перезагрузки (или в другой вкладке), «усыновляется»: получает контекст,
  // подписку на обе группы, опрос сторожем и рабочую кнопку «Стоп».
  function adoptTurn(target: TurnTarget & { taskId: string }) {
    if (registry.bySession(target.sessionId)) return;
    const ctx: TurnContext = { ...target, adopted: true, startedAt: Date.now() };
    registry.begin(ctx);
    setSessions((prev) => updateSession(prev, target.sessionId, (s) => (s.status === 'Running' ? s : { ...s, status: 'Running' })));
    console.info('[Resync] adopting a turn left running before the reload', { sessionId: target.sessionId, taskId: target.taskId });
    void (async () => {
      // Join FIRST, then read the record: a turn that finished before the join is finalized from
      // the server's result instead of spinning forever; one that finishes after it sends OnCompleted.
      await joinTurnGroups(ctx);
      if (!registry.isActive(ctx)) return;
      await resyncTurn(target, 0);
    })();
  }

  // STOP_CONFIRM: добавлено 2026-09-24 (M17, C-5) — ответ хаба больше не игнорируется.
  async function stopOnServer(target: TurnTarget & { taskId: string }) {
    const translate = liveRef.current.t;
    try {
      const result = await signalrService.stopGeneration(target.taskId);
      console.info('[Stop] server answered', { taskId: target.taskId, result });
      // `stopping`: OnStopped follows. `cancelled` (the turn never ran) / `not_found` (it had already
      // finished): nothing more will come — the task record is the final truth.
      if (result !== 'stopping') await resyncTurn(target, 0, true);
    } catch (err) {
      console.warn('[Stop] StopGeneration failed', { taskId: target.taskId, error: String(err) });
      showToast(translate('sync.stopFailed'));
      // The turn most likely keeps running: show it as running again so Stop can be pressed again.
      reattachTurn(target);
    }
  }

  function reattachTurn(target: TurnTarget & { taskId: string }) {
    if (registry.bySession(target.sessionId)) return;
    const session = sessionsRef.current.find((s) => s.id === target.sessionId);
    const message = session?.messages.find((m) => m.id === target.messageId);
    if (!message || message.status !== 'stopped') return;
    setSessions((prev) =>
      updateSession(prev, target.sessionId, (s) => ({
        ...s,
        status: 'Running',
        messages: s.messages.map((m) => (m.id === target.messageId ? { ...m, status: 'streaming' } : m)),
      })),
    );
    const ctx: TurnContext = { ...target, adopted: true, startedAt: Date.now() };
    registry.begin(ctx);
    void joinTurnGroups(ctx);
  }

  const opsRef = useRef({
    resyncTurn,
    adoptTurn,
    finalizeTurn,
    joinTurnGroups,
    stopOnServer,
    markChatForbidden,
    clearTaskApprovals,
  });
  opsRef.current = {
    resyncTurn,
    adoptTurn,
    finalizeTurn,
    joinTurnGroups,
    stopOnServer,
    markChatForbidden,
    clearTaskApprovals,
  };

  // SMOOTH_STREAM: tokens are buffered here per turn and released on animation frames (see
  // releaseContentTokens). The queue lives in a ref because it is written from the SignalR handler
  // and read by the frame callback — neither of which should re-render on its own.
  const tokenQueueRef = useRef(new Map<string, { ctx: TurnContext; text: string; thinking: string }>());
  const tokenFrameRef = useRef<number | null>(null);

  // MOBILE_DRAWER: the drawer transform is written directly to these nodes during a swipe.
  const sidebarPanelRef = useRef<HTMLElement | null>(null);
  const sidebarBackdropRef = useRef<HTMLDivElement | null>(null);
  // PUSH_DRAWER: the menu button floats outside <main>, so it is pushed separately.
  const mobileMenuBtnRef = useRef<HTMLButtonElement | null>(null);

  // STREAM_SCOPE: добавлено 2026-09-24 (H6, C-1) — каждое событие маршрутизируется по scopeId в
  // СВОЙ ход; то, что сопоставить нельзя, отбрасывается, а не пишется в «текущее» сообщение.
  const eventsRef = useRef<SignalrCallbacks>({});
  eventsRef.current = {
    onContentToken: (delta, scopeId) => {
      const ctx = resolveTurn(scopeId);
      if (!ctx) return dropEvent(HubEvents.OnContentToken, scopeId);
      enqueueContentToken(ctx, delta);
    },
    onThinkingToken: (delta, scopeId) => {
      const ctx = resolveTurn(scopeId);
      if (!ctx) return dropEvent(HubEvents.OnThinkingToken, scopeId);
      enqueueThinkingToken(ctx, delta);
    },
    onLog: (message, scopeId) => {
      const ctx = resolveTurn(scopeId);
      if (!ctx) return dropEvent(HubEvents.OnLog, scopeId);
      patchTurn(ctx, (m) => ({ ...m, logs: [...(m.logs ?? []), message] }));
    },
    onScreenshot: (base64, scopeId) => {
      const ctx = resolveTurn(scopeId);
      if (!ctx) return dropEvent(HubEvents.OnScreenshot, scopeId);
      patchTurn(ctx, (m) => ({ ...m, screenshots: [...(m.screenshots ?? []), base64] }));
    },
    onAgentStatus: (payload, scopeId) => {
      const ctx = resolveTurn(scopeId);
      if (!ctx) return dropEvent(HubEvents.OnAgentStatus, scopeId);
      // ORCHESTRA: статус помощника обновляет его карточку и не добавляет шаг ведущему.
      if (payload.agentId && payload.agentId !== 'lead') {
        const agentId = payload.agentId;
        const role = payload.agentRole || agentId;
        patchTurn(ctx, (m) => {
          const list = withWorkerAgent(m.agents, agentId, role) ?? [];
          return {
            ...m,
            // FINISHED_STATUS: «Готово» под карточкой помощника — тот же лишний блок, что и у
            // ведущего: завершение видно по самой задаче, отдельная подпись только засоряет ленту.
            agents: list.map((a) => (a.id === agentId ? { ...a, status: payload.stage === 'idle' ? '' : payload.label } : a)),
          };
        });
        return;
      }
      // WEB_DEVICE: добавлено 2026-10-18 — задача ждёт ПК; любой следующий статус значит, что она пошла.
      const rawStatus = (payload as { status?: string }).status;
      if (payload.stage === 'waiting_device' || rawStatus === 'waiting_device') {
        const label = payload.label || liveRef.current.t('device.waiting');
        patchTurn(ctx, (m) => ({ ...m, waitingDevice: true, currentAction: { stage: 'waiting_device', label } }));
        return;
      }
      patchTurn(ctx, (prev) => {
        const m = prev.waitingDevice ? { ...prev, waitingDevice: false } : prev;
        // AGENT_TIMELINE: добавлено 2026-09-22 — каждая фаза «размышления» становится
        // отдельным шагом со своим startedAt, поэтому таймер каждого шага честно идёт
        // от нуля, а завершённые шаги больше не тикают и не путаются между собой.
        const steps = m.steps ?? [];
        const last = steps[steps.length - 1];
        const open = last && last.endedAt === undefined ? last : undefined;

        if (payload.stage === 'thinking') {
          // A new reasoning phase: close the previous one and start a fresh step.
          const now = Date.now();
          // AGENT_FEED_ZED: the reasoning stream is cumulative on the message, so each step
          // records the slice of it that belongs to that step.
          const thinkingLength = (m.thinking ?? '').length;
          const closed = open
            ? steps.map((s) =>
                s.id === open.id ? { ...s, endedAt: now, reasoningTo: thinkingLength } : s,
              )
            : steps;
          return {
            ...m,
            currentAction: payload,
            steps: [
              ...closed,
              {
                id: uid(),
                stage: payload.stage,
                label: payload.label,
                startedAt: now,
                afterToolCount: (m.toolActions ?? []).length,
                reasoningFrom: thinkingLength,
              },
            ],
          };
        }

        // Any other phase ends the current reasoning step.
        if (!open) return { ...m, currentAction: payload };
        const now = Date.now();
        const thinkingLength = (m.thinking ?? '').length;
        return {
          ...m,
          currentAction: payload,
          steps: steps.map((s) =>
            s.id === open.id ? { ...s, endedAt: now, reasoningTo: thinkingLength } : s,
          ),
        };
      });
    },
    // AGENT_CURSOR: последнее действие агента на экране ПК — цвет и точка в его карточке.
    onAgentCursor: (payload, scopeId) => {
      const ctx = resolveTurn(scopeId);
      if (!ctx) return dropEvent(HubEvents.AgentCursor, scopeId);
      patchTurn(ctx, (m) => ({
        ...m,
        agentCursors: { ...(m.agentCursors ?? {}), [payload.agentId]: payload },
      }));
    },
    onFileCreated: (payload, scopeId) => {
      // The workspace panel shows the OPEN chat: a file created by another chat's agent must not
      // open a tab there.
      const chatId = resolveChatId(scopeId);
      if (!chatId || chatId !== activeIdRef.current) return dropEvent(HubEvents.OnFileCreated, scopeId);
      setFileCreatedEvent(payload);
    },
    onToolAction: (event, scopeId) => {
      // Workspace events (bash, editor) are scoped by the chat id and belong to that chat's turn.
      const ctx = resolveTurn(scopeId);
      if (ctx) {
        patchTurn(ctx, (m) => ({
          ...m,
          toolActions: [...(m.toolActions ?? []), event],
          agents: withWorkerAgent(m.agents, event.agentId, event.agentRole),
          blocks: isAgentSession(ctx.sessionId) ? applyToolEvent(m.blocks ?? [], event) : m.blocks,
        }));
      }
      const chatId = ctx?.sessionId ?? resolveChatId(scopeId);
      if (!chatId) return dropEvent(HubEvents.ToolAction, scopeId);
      // Refresh the file tree when the editor creates/edits a file, so the
      // new/modified file appears in the IDE without a manual refresh.
      if (
        chatId === activeIdRef.current &&
        event.toolName === 'str_replace_editor' &&
        (event.command === 'create' || event.command === 'str_replace' || event.command === 'insert') &&
        event.status === 'completed'
      ) {
        setFileRefreshToken((n) => n + 1);
        setAgentFileChange({ path: event.path });
      }
    },
    onTodoUpdate: (payload, scopeId) => {
      const ctx = resolveTurn(scopeId);
      if (!ctx) return dropEvent(HubEvents.TodoUpdate, scopeId);
      patchTurn(ctx, (m) => ({
        ...m,
        todos: payload.todos,
        blocks: isAgentSession(ctx.sessionId) ? applyPlanBlock(m.blocks ?? [], payload.todos) : m.blocks,
      }));
    },
    onCompleted: (payload, scopeId) => {
      finishFromServer(payload?.taskId ?? scopeId, 'complete', { result: payload?.result });
      // LIVE_VOICE_DISABLED: закомментировано временно, см. 2026-09-17
      // liveRespondRef.current?.resolve(payload.result);
    },
    onError: (err, scopeId) => {
      finishFromServer(scopeId, 'error', { error: err });
    },
    onStopped: (taskId, scopeId) => {
      finishFromServer(taskId || scopeId, 'stopped', {});
    },
    onDeviceCallState: (payload) => {
      if (!payload || !['unknown', 'completed', 'failed'].includes(payload.state)) return;
      const translate = liveRef.current.t;
      showToast(translate(`device.call.${payload.state}`));
    },
    onSearchStatus: (payload, scopeId) => {
      const ctx = resolveTurn(scopeId);
      if (!ctx) return dropEvent(HubEvents.SearchStatus, scopeId);
      // L13: the label is built at event time in the CURRENT language.
      const translate = liveRef.current.t;
      const action = payload.status === 'searching'
        ? { stage: 'searching', label: payload.query ? translate('agent.searching', { query: payload.query }) : translate('agent.searchingShort') }
        : null;
      patchTurn(ctx, (m) => ({ ...m, currentAction: action }));
    },
    onProblems: (payload, scopeId) => {
      const ctx = resolveTurn(scopeId);
      if (!ctx) return dropEvent(HubEvents.BuildProblems, scopeId);
      patchTurn(ctx, (m) => ({ ...m, problems: payload.problems ?? [] }));
    },
    // ORCHESTRA: состав команды агентов — сохраняем на сообщении, лента рисует карточки.
    onAgentTeam: (payload, scopeId) => {
      const ctx = resolveTurn(scopeId);
      if (!ctx) return dropEvent(HubEvents.AgentTeam, scopeId);
      patchTurn(ctx, (m) => ({
        ...m,
        agents: payload.agents.map((a) => ({ id: a.id, role: a.role, brief: a.brief, scope: a.scope })),
      }));
    },
    // DANGEROUS_CMD_CONFIRM: добавлено 2026-09-17
    onPendingActionCreated: (payload, scopeId) => {
      // AUTO_APPROVAL_GUARD: для задачи с включённым автоподтверждением ожидающих решений нет.
      // Раньше при гонке (событие пришло в тот же тик, что и перерисовка после включения режима)
      // карточка появлялась, хотя команда и так выполняется без спроса. Теперь такое событие
      // просто игнорируется — ни карточки, ни статуса «Ожидает подтверждения».
      const autoApproveTask = liveRef.current.allowAllTaskId;
      if (autoApproveTask && payload.taskId && payload.taskId.toLowerCase() === autoApproveTask.toLowerCase()) {
        return;
      }
      // DEVICE_APPROVAL: даже если ход не найден в реестре (например, после перезагрузки страницы),
      // карточку показываем: иначе подтверждение с ПК нечем нажать и задача висит до таймаута.
      setPendingAction(payload);
    },
    // WEB_DEVICE: добавлено 2026-10-18 — вопрос агента с ПК и изменённые на ПК файлы.
    onDeviceQuestion: (payload, scopeId) => {
      const ctx = resolveTurn(scopeId) ?? (payload.taskId ? registry.byTask(payload.taskId) : undefined);
      if (!ctx) return dropEvent(HubEvents.OnDeviceQuestion, scopeId);
      // USER_QUESTIONS: вопрос переживает перезагрузку/reconnect — хаб переотправляет неотвеченные
      // вопросы при JoinTask. Пузырь восстановленной истории уже не «streaming», но задача жива и
      // ждёт ответа: возвращаем его в стрим, иначе карточка терялась бы навсегда.
      setSessions((prev) =>
        updateMessage(prev, ctx.sessionId, ctx.messageId, (m) => {
          if ((m.deviceQuestions ?? []).some((q) => q.requestId === payload.requestId)) return m;
          return {
            ...m,
            status: m.status === 'streaming' || m.status === 'complete' ? 'streaming' : m.status,
            deviceQuestions: [...(m.deviceQuestions ?? []), { ...payload, options: payload.options ?? [] }],
          };
        }),
      );
      // QUESTION_DOCK: скролл к карточке больше не нужен — живой вопрос стоит в доке над
      // композером и всегда в поле зрения, где бы лента ни была прокручена.
    },
    onDeviceDiff: (payload, scopeId) => {
      const ctx = resolveTurn(scopeId) ?? (payload.taskId ? registry.byTask(payload.taskId) : undefined);
      const diff = { ...payload, files: payload.files ?? [] };
      if (ctx) {
        patchTurn(ctx, (m) => ({ ...m, deviceDiff: diff }));
        return;
      }
      // The diff may land right after the turn was finalised — attach it by task id anyway.
      if (!payload.taskId) return dropEvent(HubEvents.OnDeviceDiff, scopeId);
      const taskId = payload.taskId.toLowerCase();
      patchMessagesWhere(
        (m) => m.role === 'assistant' && m.taskId?.toLowerCase() === taskId,
        (m) => ({ ...m, deviceDiff: diff }),
      );
    },
    // SIGNALR_RESILIENCE: добавлено 2026-09-22 — после успешного переподключения события,
    // которые не дошли, уже не вернуть, поэтому состояние КАЖДОГО идущего хода перечитываем.
    onReconnected: () => {
      for (const ctx of registry.all()) {
        if (ctx.taskId) void resyncTurn({ sessionId: ctx.sessionId, messageId: ctx.messageId, taskId: ctx.taskId });
      }
    },
    // CHAT_OWNERSHIP (C-6): вход в группу запрещён навсегда — чат не наш.
    onJoinForbidden: (id) => {
      const ctx = registry.byTask(id) ?? registry.bySession(id);
      const chatId = ctx?.sessionId ?? resolveChatId(id) ?? findMessageByTask(id, true)?.sessionId ?? null;
      if (chatId) markChatForbidden(chatId);
    },
  };

  // Соединение живёт, пока не сменится пользователь. Выход закрывает его и забывает токен и группы.
  useEffect(() => {
    const currentToken = tokenRef.current;
    if (!userId || !currentToken) {
      void signalrService.disconnect();
      return;
    }

    let disposed = false;
    const ev = (): SignalrCallbacks => (disposed ? {} : eventsRef.current);

    void signalrService.connect(currentToken, {
      onContentToken: (delta, scopeId) => ev().onContentToken?.(delta, scopeId),
      onThinkingToken: (delta, scopeId) => ev().onThinkingToken?.(delta, scopeId),
      onLog: (message, scopeId) => ev().onLog?.(message, scopeId),
      onScreenshot: (base64, scopeId) => ev().onScreenshot?.(base64, scopeId),
      onAgentStatus: (payload, scopeId) => ev().onAgentStatus?.(payload, scopeId),
      onAgentCursor: (payload, scopeId) => ev().onAgentCursor?.(payload, scopeId),
      onAgentTeam: (payload, scopeId) => ev().onAgentTeam?.(payload, scopeId),
      onFileCreated: (payload, scopeId) => ev().onFileCreated?.(payload, scopeId),
      onToolAction: (event, scopeId) => ev().onToolAction?.(event, scopeId),
      onTodoUpdate: (payload, scopeId) => ev().onTodoUpdate?.(payload, scopeId),
      onCompleted: (payload, scopeId) => ev().onCompleted?.(payload, scopeId),
      onError: (error, scopeId) => ev().onError?.(error, scopeId),
      onStopped: (taskId, scopeId) => ev().onStopped?.(taskId, scopeId),
      onDeviceCallState: (payload) => ev().onDeviceCallState?.(payload),
      onSearchStatus: (payload, scopeId) => ev().onSearchStatus?.(payload, scopeId),
      onProblems: (payload, scopeId) => ev().onProblems?.(payload, scopeId),
      onPendingActionCreated: (payload, scopeId) => ev().onPendingActionCreated?.(payload, scopeId),
      onDeviceQuestion: (payload, scopeId) => ev().onDeviceQuestion?.(payload, scopeId),
      onDeviceDiff: (payload, scopeId) => ev().onDeviceDiff?.(payload, scopeId),
      onReconnected: () => ev().onReconnected?.(),
      onJoinForbidden: (id) => ev().onJoinForbidden?.(id),
      // WORKSPACE_ADD_REQUEST: событие относится к конкретному запросу. Чужой/устаревший requestId
      // (другая вкладка, прошлый клик) игнорируем, чтобы не закрыть не тот запрос.
      onWorkspaceAddResult: (payload) => {
        if (!payload.requestId || payload.requestId !== workspaceAddRequestRef.current) return;
        workspaceAddResolverRef.current?.(payload);
      },
    });

    return () => {
      disposed = true;
      void signalrService.disconnect();
    };
  }, [userId]);

  // TASK_COMPLETION_WATCHDOG: добавлено 2026-09-22
  // Гарантия, что генерация завершается САМА. Живое событие OnCompleted приходит по SignalR и в
  // редких случаях может быть потеряно (короткий прогон завершился до подписки на группу,
  // переподключение, обрыв). Состояние сверяется с записью задачи, пока идёт стрим, и сообщение
  // закрывается автоматически. TURN_SCOPE: теперь опрашивается КАЖДЫЙ идущий ход, а не один.
  useEffect(() => {
    const id = window.setInterval(() => {
      watchdogTickRef.current += 1;
      const tick = watchdogTickRef.current;
      for (const ctx of registry.all()) {
        if (!ctx.taskId) {
          // POST /run ещё не вернулся. Долго без taskId — это видно в консоли, а не молча.
          if (Date.now() - ctx.startedAt > 30_000) {
            console.warn('[Watchdog] streaming turn has no taskId yet — completion cannot be verified', {
              tick,
              sessionId: ctx.sessionId,
              messageId: ctx.messageId,
            });
          }
          continue;
        }
        void opsRef.current.resyncTurn({ sessionId: ctx.sessionId, messageId: ctx.messageId, taskId: ctx.taskId }, tick);
      }
    }, 5000);
    return () => window.clearInterval(id);
  }, [registry]);

  // SIGNALR_RESILIENCE: добавлено 2026-09-22 — после перезагрузки в localStorage может остаться ход,
  // который был в процессе, когда вкладка закрылась: статус «streaming» без единого события о
  // завершении. H7 (2026-09-24): такой ход не просто сверяется, а УСЫНОВЛЯЕТСЯ.
  useEffect(() => {
    if (!token || !storeUser || storeUser !== userId || adoptedForRef.current === storeUser) return;
    adoptedForRef.current = storeUser;

    for (const session of sessionsRef.current) {
      if (session.incognito || !isSessionStreaming(session)) continue;
      // Ход, который ведёт текущая вкладка, уже отслеживается живьём — не мешаем ему.
      if (registry.bySession(session.id)) continue;
      const last = session.messages[session.messages.length - 1];
      const taskId = last.taskId ?? (last.awaitingTaskId ? undefined : session.taskId);
      if (!taskId) {
        // POST /run так и не ответил (вкладку закрыли раньше) — сервер ход не подтверждал.
        console.info('[Resync] a turn was never confirmed by the server; marking it stopped', { sessionId: session.id });
        opsRef.current.finalizeTurn({ sessionId: session.id, messageId: last.id }, 'stopped');
        continue;
      }
      opsRef.current.adoptTurn({ sessionId: session.id, messageId: last.id, taskId });
    }
  }, [token, storeUser, userId, registry]);

  const syncChats = useCallback(async () => {
    const userAtStart = storeUserRef.current;
    if (!tokenRef.current || !userAtStart) return;

    const state = chatSyncRef.current;
    // Один запрос за раз: параллельные тики (focus + visibilitychange) не должны дублироваться.
    if (state.inFlight) return;
    state.inFlight = true;
    state.lastStartedAt = Date.now();

    const isBusy = (s: ChatSession) => Boolean(registryRef.current?.bySession(s.id)) || isSessionStreaming(s);

    try {
      const syncStartedAt = Date.now();
      const { chats, allChatIds } = await getChats(CHAT_LIST_LIMIT);
      // Аккаунт сменился, пока шёл запрос: этот ответ относится к другому пользователю.
      if (storeUserRef.current !== userAtStart) return;
      const translate = liveRef.current.t;

      const lower = (id: string) => id.toLowerCase();
      // CHAT_LIST_COMPLETE (H8): полный набор id — единственное, по чему можно удалять локальные чаты.
      const allIds = allChatIds ? new Set(allChatIds.map(lower)) : null;
      const summaries = new Map(chats.map((c) => [lower(c.id), c]));
      const serverIds = allIds ?? new Set(summaries.keys());
      // CHAT_RENAME: серверные имена — для актуализации тех чатов, что уже есть локально.
      const serverTitles = new Map(chats.map((c) => [lower(c.id), c.title ?? null]));
      // CHAT_PIN: серверное закрепление — то же самое, но для порядка в сайдбаре.
      const serverPins = new Map(chats.map((c) => [lower(c.id), c.isPinned]));
      // CHAT_HIDE: скрытие чата тоже общее для всех устройств.
      const serverHidden = new Map(chats.map((c) => [lower(c.id), c.isHidden ?? false]));

      const snapshot = sessionsRef.current;
      const known = new Set(snapshot.map((s) => lower(s.id)));

      // SESSION_ISOLATION (H10): чаты из старого общего кеша — только подтверждённые сервером как свои.
      const migrated = allIds ? takeLegacySessions(allIds).filter((s) => !known.has(lower(s.id))) : [];
      const migratedIds = new Set(migrated.map((s) => lower(s.id)));

      // Чаты, которых на этом устройстве нет: свежие — сразу с перепиской, остальные — по открытию.
      const missing = chats.filter((c) => !known.has(lower(c.id)) && !migratedIds.has(lower(c.id)));
      const eager = new Set(missing.slice(0, EAGER_TRANSCRIPTS).map((c) => c.id));
      const restored = await mapLimit(missing, TRANSCRIPT_CONCURRENCY, async (chat) => {
        // A missing transcript must not drop the chat itself from the list.
        const transcript = eager.has(chat.id)
          ? await getChatTranscript(chat.id).catch((e: unknown) => {
              console.warn('[ChatSync] transcript unavailable', { chatId: chat.id, error: String(e) });
              return null;
            })
          : null;
        return sessionFromServer(chat, transcript, defaultTitle(kindFromServer(chat.kind), translate));
      });

      // TRANSCRIPT_REFRESH (M25): чат, продолженный на другом устройстве, — у сервера новее
      // lastActivityAt / другое число сообщений. Изменение, которое сделали мы сами (unsyncedTurns),
      // и чат, где сейчас идёт генерация, не трогаем.
      interface RefreshPlan { summary: ChatSummary; unsyncedAtStart: number; refetch: boolean }
      const plans = new Map<string, RefreshPlan>();
      for (const s of [...snapshot, ...migrated]) {
        if (s.incognito || !s.remote || isBusy(s)) continue;
        const summary = summaries.get(lower(s.id));
        if (!summary) continue;
        const baselineKnown = s.serverActivityAt !== undefined;
        const changed = !baselineKnown
          || s.serverActivityAt !== summary.lastActivityAt
          || s.serverMessageCount !== summary.messageCount;
        if (!changed) continue;
        const unsynced = s.unsyncedTurns ?? 0;
        const fromLegacy = migratedIds.has(lower(s.id));
        plans.set(s.id, {
          summary,
          unsyncedAtStart: unsynced,
          // A chat seen for the first time since this version only records the baseline.
          refetch: !s.needsTranscript && unsynced === 0 && (baselineKnown || fromLegacy),
        });
      }
      const fetched = new Map(
        await mapLimit([...plans].filter(([, p]) => p.refetch), TRANSCRIPT_CONCURRENCY, async ([id]) => {
          const transcript = await getChatTranscript(id).catch((e: unknown) => {
            console.warn('[ChatSync] could not refresh a transcript', { chatId: id, error: String(e) });
            return null;
          });
          return [id, transcript] as const;
        }),
      );
      if (storeUserRef.current !== userAtStart) return;

      let added = 0;
      let pruned = 0;
      let retitled = 0;
      let repinned = 0;
      let refreshed = 0;
      setSessions((prev) => {
        const existing = new Set(prev.map((s) => lower(s.id)));
        let changedAny = false;

        // CHAT_RENAME: имя тоже берём с сервера — так переименование, сделанное на телефоне,
        // доезжает до этого устройства. CHAT_PIN: и закрепление — оно задаёт порядок.
        // TRANSCRIPT_REFRESH (M25): и переписка чата, продолженного на другом устройстве.
        const refresh = (s: ChatSession): ChatSession => {
          let next = s;
          const key = lower(s.id);
          const serverTitle = serverTitles.get(key);
          // Наш rename новее этого ответа — он и побеждает.
          const recentRename = recentRenamesRef.current.get(s.id);
          const titleWins = Boolean(serverTitle) && serverTitle !== s.title
            && !(recentRename && recentRename.at > syncStartedAt);

          const serverPin = serverPins.get(key);
          const recentPin = recentPinsRef.current.get(s.id);
          // Пока пин не подтверждён сервером, локальное значение важнее серверного.
          const pinWins = serverPin !== undefined && serverPin !== (s.isPinned ?? false)
            && pendingPinsRef.current.get(s.id) === undefined
            && !(recentPin && recentPin.at > syncStartedAt);

          const hiddenOnServer = serverHidden.get(key);
          const recentHide = recentHidesRef.current.get(s.id);
          const hideWins = hiddenOnServer !== undefined && hiddenOnServer !== (s.isHidden ?? false)
            && !(recentHide && recentHide > syncStartedAt);

          if (titleWins || pinWins || hideWins) {
            if (titleWins) retitled += 1;
            if (pinWins) repinned += 1;
            next = {
              ...next,
              ...(titleWins ? { title: serverTitle as string } : {}),
              ...(pinWins ? { isPinned: serverPin } : {}),
              ...(hideWins ? { isHidden: hiddenOnServer } : {}),
            };
          }

          const plan = plans.get(s.id);
          const transcript = plan ? fetched.get(s.id) : undefined;
          // A turn started while we were fetching, or the transcript could not be read: leave the
          // baseline as it is, so the next sync looks at this chat again.
          if (plan && !isBusy(s) && !(plan.refetch && !transcript)) {
            if (plan.refetch && transcript) {
              const merged = mergeTranscript(s.messages, messagesFromTranscript(transcript));
              if (merged) {
                refreshed += 1;
                next = { ...next, messages: merged };
              }
              // CHAT_MODEL_SYNC (M18): чат, продолженный в другом режиме, открывается в нём.
              if (plan.summary.model) next = { ...next, model: modelFromServer(next.kind ?? 'chat', plan.summary.model) };
            }
            next = {
              ...next,
              serverActivityAt: plan.summary.lastActivityAt,
              serverMessageCount: plan.summary.messageCount,
              unsyncedTurns: Math.max(0, (s.unsyncedTurns ?? 0) - plan.unsyncedAtStart),
            };
          }

          if (next !== s) changedAny = true;
          return next;
        };

        // CHAT_DELETE: для чатов, которые были на сервере, источник правды — сервер.
        // CHAT_LIST_COMPLETE (H8): удаляем локальный серверный чат ТОЛЬКО если его id нет в полном
        // наборе allChatIds. Никогда: без полного набора (старый бэкенд), закреплённые, открытый чат,
        // чат с идущей генерацией (его история ещё не записана), локальные черновики и инкогнито.
        const kept = prev.filter((s) => {
          if (s.incognito || !s.remote || !allIds) return true;
          if (allIds.has(lower(s.id))) return true;
          if (s.isPinned || s.id === activeIdRef.current || isBusy(s)) return true;
          return false;
        }).map(refresh);
        const fresh = [...migrated.map(refresh), ...restored].filter((s) => !existing.has(lower(s.id)));

        added = fresh.length;
        // map длины не меняет, поэтому длина kept и есть число оставленных чатов.
        pruned = prev.length - kept.length;
        if (fresh.length === 0 && pruned === 0 && !changedAny) return prev;
        return [...kept, ...fresh];
      });

      // Записи о переименованиях нужны только против ответов, ушедших до них.
      for (const [chatId, entry] of recentRenamesRef.current) {
        if (entry.at <= syncStartedAt) recentRenamesRef.current.delete(chatId);
      }
      // То же для закреплений.
      for (const [chatId, entry] of recentPinsRef.current) {
        if (entry.at <= syncStartedAt) recentPinsRef.current.delete(chatId);
      }

      // CHAT_PIN_PENDING: ход уже сохранён, значит у чата появились строки — досылаем закрепления,
      // которые в момент клика сервер ещё не знал (см. pendingPinsRef выше).
      let replayedPins = 0;
      for (const [chatId, desired] of pendingPinsRef.current) {
        if (!serverIds.has(lower(chatId))) continue;
        try {
          await setChatPinned(chatId, desired);
          pendingPinsRef.current.delete(chatId);
          recentPinsRef.current.set(chatId, { isPinned: desired, at: Date.now() });
          replayedPins += 1;
        } catch (e) {
          // Оставляем в pending: следующая сверка попробует снова.
          console.warn('[ChatPin] could not re-apply a pending pin', { chatId, error: String(e) });
        }
      }

      console.info('[ChatSync] chat list synced', {
        fetched: chats.length,
        total: allChatIds?.length ?? null,
        added,
        migrated: migrated.length,
        pruned,
        retitled,
        repinned,
        refreshed,
        replayedPins,
      });
    } catch (e) {
      // Offline or a failed request must not break the app: the local list stays as it is.
      console.warn('[ChatSync] could not load the chat list', e);
    } finally {
      chatSyncRef.current.inFlight = false;
    }
  }, []);

  useEffect(() => {
    if (!token || chatSyncRef.current.lastToken === token) return;
    chatSyncRef.current.lastToken = token;
    void syncChats();
  }, [token, userId, syncChats]);

  // CHAT_SYNC_FOCUS: сверка при возвращении во вкладку. Debounce обязателен: пользователь, который
  // быстро переключается между окнами, иначе выдал бы по запросу на каждое переключение.
  const FOCUS_SYNC_MIN_INTERVAL_MS = 12_000;
  useEffect(() => {
    const onFocus = () => {
      if (Date.now() - chatSyncRef.current.lastStartedAt < FOCUS_SYNC_MIN_INTERVAL_MS) return;
      void syncChats();
    };
    const onVisibility = () => {
      // visibilitychange срабатывает и на скрытие вкладки — реагируем только на возвращение.
      if (document.visibilityState !== 'visible') return;
      onFocus();
    };

    window.addEventListener('focus', onFocus);
    document.addEventListener('visibilitychange', onVisibility);
    return () => {
      window.removeEventListener('focus', onFocus);
      document.removeEventListener('visibilitychange', onVisibility);
    };
  }, [syncChats]);

  // LOCAL_STORAGE_BUDGET: добавлено 2026-09-24 (M22) — переписка чата, которой нет в кеше этого
  // устройства (вытеснена ради места или ещё не загружалась), грузится с сервера при открытии.
  function loadTranscript(chatId: string) {
    if (transcriptLoadingRef.current.has(chatId)) return;
    transcriptLoadingRef.current.add(chatId);
    setTranscriptLoad({ id: chatId, failed: false });
    getChatTranscript(chatId)
      .then((transcript) => {
        setSessions((prev) =>
          updateSession(prev, chatId, (s) =>
            !s.needsTranscript || isSessionStreaming(s)
              ? s
              : { ...s, messages: messagesFromTranscript(transcript), needsTranscript: undefined },
          ),
        );
        setTranscriptLoad((cur) => (cur?.id === chatId ? null : cur));
      })
      .catch((e: unknown) => {
        const status = httpStatus(e);
        if (status === 403) {
          markChatForbidden(chatId);
          setTranscriptLoad((cur) => (cur?.id === chatId ? null : cur));
          return;
        }
        if (status === 404) {
          // Nothing is stored for this chat (any more): show it empty rather than loading forever.
          setSessions((prev) => updateSession(prev, chatId, (s) => ({ ...s, needsTranscript: undefined })));
          setTranscriptLoad((cur) => (cur?.id === chatId ? null : cur));
          return;
        }
        console.warn('[ChatSync] could not load the transcript of the open chat', { chatId, error: String(e) });
        setTranscriptLoad({ id: chatId, failed: true });
      })
      .finally(() => {
        transcriptLoadingRef.current.delete(chatId);
      });
  }

  useEffect(() => {
    if (!token || !activeSession?.needsTranscript) return;
    if (transcriptLoad?.id === activeSession.id && transcriptLoad.failed) return; // waits for "Retry"
    loadTranscript(activeSession.id);
    // eslint-disable-next-line react-hooks/exhaustive-deps
  }, [token, activeSession?.id, activeSession?.needsTranscript]);

  // FILE_DROP: добавлено 2026-09-24 (L11) — файл, брошенный мимо колонки чата, не уводит вкладку.
  usePreventWindowFileDrop();
  const dropZone = useFileDropZone((files) => {
    dropNonceRef.current += 1;
    setDroppedFiles({ files, nonce: dropNonceRef.current });
  }, Boolean(token));

  const mode: 'chat' | 'code' = activeTab === 'projects' ? 'code' : 'chat';
  // TURN_SCOPE (H6/L8): «идёт генерация» — это состояние ОТКРЫТОГО чата, а не глобальный флаг.
  const activeStreaming = isSessionStreaming(activeSession);
  const agentRunning = activeStreaming || activeSession?.status === 'Running';
  // LIMIT_LOCK: идущий ход уже разрешён сервером — не выдёргиваем ленту из-под него, если расход
  // пересчитался в тот же момент и упёрся в потолок. Блокировка включается после завершения хода.
  const limitLockShown = limitsLocked && !agentRunning;
  // COMMAND_CONFIRM: автоподтверждение привязано к КОНКРЕТНОМУ запуску (задаче) активного чата.
  // Раньше плашка жила по глобальному allowAllTaskId и висела при переходе в другой чат.
  const activeAllowAll = Boolean(
    allowAllTaskId &&
      activeSession?.taskId &&
      allowAllTaskId.toLowerCase() === activeSession.taskId.toLowerCase(),
  );
  const activeLoading = Boolean(activeSession?.needsTranscript) && !(transcriptLoad?.id === activeSession?.id && transcriptLoad?.failed);
  const activeLoadFailed = Boolean(activeSession?.needsTranscript) && transcriptLoad?.id === activeSession?.id && Boolean(transcriptLoad?.failed);

  // INCOGNITO_CHAT: добавлено 2026-09-20
  // The switch is offered only for a still-empty plain chat: once the first message is sent the
  // mode is locked in (the header keeps a passive badge so the user cannot forget it).
  const chatEmpty = (activeSession?.messages.length ?? 0) === 0 && !activeSession?.needsTranscript;
  // Incognito chats are in-memory only, so they never reach the sidebar or localStorage.
  // CHAT_HIDE: скрытые чаты в сайдбар не попадают — только в «Настройки → Общие → Скрытые чаты».
  const visibleSessions = sessions.filter((s) => !s.incognito && !s.isHidden);
  const hiddenSessions = sessions.filter((s) => !s.incognito && s.isHidden);

  // CLAUDE_LAYOUT: добавлено 2026-09-20
  // Every tab gets the centred start screen while its conversation is empty; the greeting and
  // the chips are adapted to the tab, and guests get the auth block instead.
  // AUTH_GATE: «вошёл» — это токен И загруженный профиль. Токен без профиля (сессия отозвана или
  // истекла, устройство офлайн) — ещё НЕ вход: иначе показывался обычный экран чата с приветствием
  // по имени по умолчанию и активным полем ввода, в котором можно было печатать сообщения, которые
  // всё равно не отправятся. Теперь в этом состоянии либо ожидание, либо приглашение войти.
  const authenticated = Boolean(token && user);
  const authPending = initializing || (Boolean(token) && !user && !profileFailed);
  // Public web links open existing dialogs only. Never initiate checkout.
  useEffect(() => {
    if (authPending || isMobileApp() || window.location.hostname !== 'conexyai.ru') return;
    if (route !== '#/login' && route !== '#/plans') return;
    if (!authenticated) setAuthModal('login');
    else if (route === '#/plans') handleUpgrade();
    if (authenticated || route === '#/login') {
      window.history.replaceState(window.history.state, '', location.pathname + location.search);
      setRoute('');
    }
  }, [authPending, authenticated, route]);

  const isGuest = !authenticated && !authPending;

  // VISUAL_DESKTOP: окно визуального десктопа (`/desktop`). Объявлено здесь, потому что от него
  // зависят и выбор «где выполнять» (ниже), и кнопка возврата в терминал в шапке. Путь меняется
  // только вместе со страницей (роутинг живёт в хэше), поэтому читаем его за рендер.
  // VISUAL_DESKTOP_RETURN: `isVisualDesktopDocument` учитывает и вкладку, открытую как /desktop,
  // которую внешний редирект (OAuth, оплата) вернул на корень сайта, — окно не теряет режим.
  const visualDesktop = isVisualDesktopDocument(window.location.pathname);
  // ISLAND_WINDOW: окно-компаньон демона (`/island`) — отдельное Chromium-окно поверх всех
  // приложений, по центру сверху. В нём живёт только островок: остальной интерфейс не нужен.
  const islandWindow = isIslandDocument(window.location.pathname);
  // VISUAL_DESKTOP: «плотный» тёмный стиль и специальный композер — только для вкладки агента.
  // Чат и ученики в окне выглядят как обычный сайт (как просил пользователь).
  const visualDesktopAgent = visualDesktop && isAgent;
  useEffect(() => {
    if (!visualDesktop) return;
    const root = document.documentElement;
    root.dataset.visualDesktop = visualDesktopAgent ? 'true' : 'false';
    return () => {
      delete root.dataset.visualDesktop;
    };
  }, [visualDesktop, visualDesktopAgent]);

  // WEB_DEVICE: добавлено 2026-10-18 — «Песочница / Мой ПК»: где выполняются инструменты Coder/Cowork.
  // VISUAL_DESKTOP: в окне десктопа выбора нет — агент всегда работает на ПК пользователя.
  const deviceTargetVisible = authenticated && isAgentModel(model);
  // VISUAL_DESKTOP: в окне десктопа статус ПК нужен не только агенту — по нему работают выбор
  // «окно/консоль» и кнопка возврата в терминал в шапке вкладок Чата и Учеников. Без опроса
  // `/device/status` этот выбор всегда выключен и всегда показывал «Консоль».
  const deviceStatusEnabled = deviceTargetVisible || (authenticated && visualDesktop);
  const device = useDeviceStatus(deviceStatusEnabled);
  const [executionTarget, setExecutionTargetState] = useState<ExecutionTarget>(
    () => (visualDesktop ? 'device' : (readExecutionTarget(activeId) ?? 'sandbox')),
  );
  const [storedDeviceProject, setStoredDeviceProject] = useState<string | null>(() => readDeviceProject(activeId));
  useEffect(() => {
    // VISUAL_DESKTOP: сохранённый 'sandbox' у старых чатов в окне десктопа не применяется.
    setExecutionTargetState(visualDesktop ? 'device' : (readExecutionTarget(activeId) ?? 'sandbox'));
    setStoredDeviceProject(readDeviceProject(activeId));
  }, [activeId, visualDesktop]);
  const deviceProjects = device.status?.projects ?? [];
  const deviceProjectId = deviceProjects.some((p) => p.id === storedDeviceProject)
    ? storedDeviceProject
    : (deviceProjects[0]?.id ?? null);
  // VISUAL_DESKTOP: в окне десктопа агент всегда на ПК — метка «ПК» у модели видна всегда.
  const executionOnDevice = visualDesktop || executionTarget === 'device';

  function changeExecutionTarget(target: ExecutionTarget) {
    writeExecutionTarget(activeId, target);
    setExecutionTargetState(target);
    if (target === 'device') void device.refresh();
  }

  function changeDeviceProject(projectId: string) {
    // `activeIdRef` — тот же чат, что и `activeId` при обычном клике; ref нужен ещё и опросу ниже:
    // он может завершиться после смены чата и должен записать выбор в тот чат, что открыт сейчас.
    writeDeviceProject(activeIdRef.current, projectId);
    setStoredDeviceProject(projectId);
  }

  // WORKSPACE_MENU: добавлено 2026-11-27 — «+ Добавить рабочее пространство…» в окне `/desktop`.
  // Веб не имеет доступа к файловой системе: кнопка просит подключённый ПК открыть нативный диалог
  // выбора папки, после чего клиент добавляет папку в свой список и перерегистрируется. Новый проект
  // появляется только в GET /device/status, поэтому после успеха обновляем статус и переключаемся
  // на новую папку.
  const [addingWorkspace, setAddingWorkspace] = useState(false);
  // WORKSPACE_ADD_REQUEST: запрос адресный — сервер возвращает requestId, и событие SignalR, и опрос
  // относятся только к нему. Раньше веб гонял setTimeout против события и читал «последний» исход на
  // пользователя: две вкладки/повторный клик путались, а потерянное событие давало старый результат.
  const workspaceAddRequestRef = useRef<string | null>(null);
  const workspaceAddResolverRef = useRef<((payload: WorkspaceAddResultPayload) => void) | null>(null);

  async function handleAddWorkspace() {
    if (!visualDesktopAgent || addingWorkspace) return;
    setAddingWorkspace(true);
    workspaceAddRequestRef.current = null;
    workspaceAddResolverRef.current = null;

    let requestId: string;
    try {
      requestId = await addWorkspace();
    } catch (e) {
      setAddingWorkspace(false);
      const body = (e as { response?: { data?: unknown } } | null)?.response?.data;
      const code = body && typeof body === 'object' ? (body as { error?: unknown }).error : undefined;
      showToast(code === 'DESKTOP_OFFLINE' ? t('device.workspaceDesktopOffline') : t('device.workspaceAddFailed'));
      return;
    }

    // Теперь известно, какой именно запрос наш: событие с другим requestId это состояние не трогает.
    workspaceAddRequestRef.current = requestId;
    showToast(t('device.workspaceDialogOpened'));
    const eventPromise = new Promise<WorkspaceAddResultPayload>((resolve) => {
      workspaceAddResolverRef.current = resolve;
    });

    let result: WorkspaceAddResultPayload | null = null;
    try {
      while (workspaceAddRequestRef.current === requestId) {
        // Это запрос состояния, а не дедлайн: если исход уже записан сервером, забираем его сразу —
        // даже когда событие SignalR потерялось. Пока диалог открыт, повторяем раз в секунду.
        let state: WorkspaceAddResultState | null = null;
        try {
          state = await getWorkspaceAddResult(requestId);
        } catch {
          // 404 (запрос неизвестен/истёк, например после перезапуска сервера) или сеть — показываем
          // ошибку и снимаем «Добавляю…», а не ждём вечно.
          state = null;
        }
        if (workspaceAddRequestRef.current !== requestId) return;
        if (!state) {
          result = { requestId, cancelled: false, error: '__error__' };
          break;
        }
        if (!state.pending) {
          result = {
            requestId,
            projectId: state.projectId ?? null,
            projectName: state.projectName ?? null,
            cancelled: Boolean(state.cancelled),
            error: state.error ?? null,
          };
          break;
        }

        // Предпочитаем событие: оно приходит сразу по закрытию диалога. Запрос состояния выше — страховка.
        const fromEvent = await Promise.race<WorkspaceAddResultPayload | null>([
          eventPromise,
          new Promise<null>((resolve) => window.setTimeout(() => resolve(null), 1000)),
        ]);
        if (fromEvent) {
          result = fromEvent;
          break;
        }
      }
    } finally {
      if (workspaceAddRequestRef.current === requestId) {
        workspaceAddRequestRef.current = null;
        workspaceAddResolverRef.current = null;
        setAddingWorkspace(false);
      }
    }

    if (!result) return;
    if (result.cancelled) {
      showToast(t('device.workspaceAddCancelled'));
      return;
    }
    if (result.error) {
      showToast(result.error === '__error__' ? t('device.workspaceAddFailed') : result.error);
      return;
    }

    const projects = (await device.refresh())?.projects ?? [];
    if (result.projectId) changeDeviceProject(result.projectId);
    else if (projects.length > 0) changeDeviceProject(projects[projects.length - 1].id);
    showToast(t('device.workspaceAdded'));
  }

  // VISUAL_DESKTOP: переключение режима доступа из композера окна. Значение хранится на ПК и
  // приходит в /device/status (fullControl). Переключаем пилюлю сразу (оптимистично), а статус
  // подтягиваем опросом, потому что клиент на ПК перерегистрируется асинхронно.
  const [pendingFullControl, setPendingFullControl] = useState<boolean | null>(null);
  const fullControl = pendingFullControl ?? device.status?.fullControl === true;
  async function handleAccessModeChange(full: boolean) {
    setPendingFullControl(full);
    try {
      await setDeviceFullControl(full);
      showToast(t(full ? 'device.accessSwitchedFull' : 'device.accessSwitchedWrite'));
      for (let attempt = 0; attempt < 10; attempt++) {
        await new Promise((resolve) => window.setTimeout(resolve, 400));
        const next = await device.refresh();
        if ((next?.fullControl === true) === full) break;
      }
    } catch {
      showToast(t('device.accessFailed'));
    } finally {
      setPendingFullControl(null);
    }
  }
  // VISUAL_DESKTOP: что открывать при обычном запуске conexy — окно или консоль. Значение хранится
  // на ПК; сервер запоминает его в подключении устройства и возвращает в /device/status.
  const visualDefault = device.status?.visualDefault === true;
  async function handleDesktopDefaultChange(visual: boolean) {
    try {
      await setDesktopDefault(visual);
      showToast(t(visual ? 'visualDesktop.defaultSavedWindow' : 'visualDesktop.defaultSavedConsole'));
      for (let attempt = 0; attempt < 6; attempt++) {
        await new Promise((resolve) => window.setTimeout(resolve, 350));
        const next = await device.refresh();
        if (next?.visualDefault === visual) break;
      }
    } catch {
      showToast(t('visualDesktop.defaultFailed'));
    }
  }
  type OfflineChoice = Exclude<DeviceOfflinePolicy, 'fail'> | null;
  const [deviceOfflinePrompt, setDeviceOfflinePrompt] = useState<((choice: OfflineChoice) => void) | null>(null);
  const deviceRef = useRef({} as {
    status: DeviceStatus | null;
    askOffline: () => Promise<OfflineChoice>;
  });
  deviceRef.current = {
    status: device.status,
    askOffline: () => new Promise<OfflineChoice>((resolve) => setDeviceOfflinePrompt(() => resolve)),
  };

  function resolveDeviceOffline(choice: OfflineChoice) {
    deviceOfflinePrompt?.(choice);
    setDeviceOfflinePrompt(null);
  }

  /** Patches every message matching `match` (across chats) without touching the other chats. */
  function patchMessagesWhere(match: (m: ChatMessage) => boolean, updater: (m: ChatMessage) => ChatMessage) {
    setSessions((prev) =>
      prev.map((s) => (s.messages.some(match) ? { ...s, messages: s.messages.map((m) => (match(m) ? updater(m) : m)) } : s)),
    );
  }

  const sameTask = (taskId: string) => (m: ChatMessage) => m.taskId?.toLowerCase() === taskId.toLowerCase();
  const deviceActionsRef = useRef<DeviceTurnActions | null>(null);
  deviceActionsRef.current = {
    // VISUAL_DESKTOP: в визуальном окне агент всегда работает на ПК, поэтому «выполнить в песочнице»
    // у очереди «Ждёт ПК» не предлагается — тот же признак, что и у диалога «ПК не в сети».
    visualDesktop,
    runInSandbox: async (taskId) => {
      await runQueuedTaskInSandbox(taskId);
      patchMessagesWhere(sameTask(taskId), (m) => ({ ...m, waitingDevice: false }));
      void device.refresh();
    },
    cancelQueued: async (taskId) => {
      await cancelQueuedTask(taskId);
      finishFromServer(taskId, 'stopped', {});
      patchMessagesWhere(sameTask(taskId), (m) => ({ ...m, waitingDevice: false }));
      void device.refresh();
    },
    answerQuestion: async (messageId, requestId, answer) => {
      await signalrService.answerDeviceQuestion(requestId, answer);
      patchMessagesWhere(
        (m) => m.id === messageId,
        (m) => ({
          ...m,
          deviceQuestions: (m.deviceQuestions ?? []).map((q) => (q.requestId === requestId ? { ...q, answer } : q)),
        }),
      );
    },
  };
  // A stable object, so MessageBubble's memo is not defeated; it always calls the latest handlers.
  const [deviceActions] = useState<DeviceTurnActions>(() => ({
    runInSandbox: (taskId) => deviceActionsRef.current!.runInSandbox(taskId),
    cancelQueued: (taskId) => deviceActionsRef.current!.cancelQueued(taskId),
    answerQuestion: (messageId, requestId, answer) => deviceActionsRef.current!.answerQuestion(messageId, requestId, answer),
    // VISUAL_DESKTOP: объект стабилен, а признак окна читаем из ref — значение всегда актуальное.
    get visualDesktop() {
      return deviceActionsRef.current?.visualDesktop === true;
    },
  }));

  // USER_NAME: подтягиваем имя из персонализации для приветствия. Ошибку глотаем — приветствие
  // просто останется на прежнем (email-производном) варианте.
  useEffect(() => {
    if (!token) {
      setPreferredName(null);
      setUiPreferences(DEFAULT_UI_PREFERENCES);
      return;
    }
    let cancelled = false;
    getPreferences()
      .then((p) => {
        if (cancelled) return;
        setPreferredName(p.name.trim() ? p.name.trim() : null);
        setUiPreferences({
          cursorTrail: p.cursorTrail,
          hideGetApp: p.hideGetApp,
          hideUsageRing: p.hideUsageRing,
        });
      })
      .catch(() => {
        if (!cancelled) setPreferredName(null);
      });
    return () => {
      cancelled = true;
    };
  }, [token, userId]);
  const stageEmpty = chatEmpty && !authPending;
  const showIncognitoToggle = chatTab && chatEmpty && authenticated;

  // MODAL_SHORTCUTS: пока открыт модальный слой, глобальные горячие клавиши не должны открывать
  // палитры поверх него и уводить фокус. Перечислены все слои, которые перекрывают чат: настройки,
  // вход/регистрация, поддержка, тарифы, статус платежа, передача чата админу, цель, онбординг
  // телефона и подтверждение ухода с несохранёнными файлами. Плюс полноэкранные маршруты (админка,
  // публичный чат, правовые документы).
  const shortcutBlocked =
    Boolean(
      authModal
        || settingsOpen
        || supportOpen
        || upgradeOpen
        || paymentReturnId
        || shareAdminSession
        || goalOpen
        || pendingLeave,
    )
    || isAdminRoute
    || Boolean(sharedToken || legalDoc);

  // UI_EXTRAS: горячие клавиши — Ctrl+K палитра действий, Ctrl+P библиотека промптов.
  useEffect(() => {
    function onKeyDown(e: KeyboardEvent) {
      // MODAL_SHORTCUTS: у открытой модалки клавиатура своя. Сочетания всё равно гасим, чтобы поверх
      // окна не открылась, например, браузерная печать, но наши палитры не открываем.
      if (shortcutBlocked) {
        if ((e.ctrlKey || e.metaKey) && (e.key.toLowerCase() === 'k' || e.key.toLowerCase() === 'p')) {
          e.preventDefault();
        }
        return;
      }
      const target = e.target as HTMLElement | null;
      const typing = Boolean(target && (target.tagName === 'INPUT' || target.tagName === 'TEXTAREA' || target.isContentEditable));
      if ((e.ctrlKey || e.metaKey) && e.key.toLowerCase() === 'k') {
        e.preventDefault();
        setPaletteOpen((v) => !v);
      } else if ((e.ctrlKey || e.metaKey) && e.key.toLowerCase() === 'p') {
        e.preventDefault();
        setPromptLibOpen(true);
      } else if (e.key === 'Escape') {
        setPaletteOpen(false);
        setPromptLibOpen(false);
      } else if (e.key === '?' && !typing) {
        setPaletteOpen(true);
      }
    }
    function onOpenPrompts() {
      setPromptLibOpen(true);
    }
    window.addEventListener('keydown', onKeyDown);
    window.addEventListener('conexy:open-prompts', onOpenPrompts);
    return () => {
      window.removeEventListener('keydown', onKeyDown);
      window.removeEventListener('conexy:open-prompts', onOpenPrompts);
    };
  }, [shortcutBlocked]);

  // CHAT_EXPORT: выгрузка текущего диалога в Markdown (пункт в меню чата).
  async function handleExportChat(session: ChatSession | null) {
    if (!session) return;
    const lines: string[] = [`# ${session.title}`, ''];
    for (const m of session.messages) {
      lines.push(m.role === 'user' ? '## Вы' : '## ConexyAI', '', m.content || '', '');
    }
    const blob = new Blob([lines.join('\n')], { type: 'text/markdown;charset=utf-8' });
    const name = `${(session.title || 'chat').replace(/[\\/:*?"<>|]+/g, '').slice(0, 60) || 'chat'}.md`;
    // DOWNLOAD_NATIVE: в Android-приложении сохраняет нативный плагин, в вебе — браузер.
    const saved = await saveBlobFile(blob, name);
    showToast(saved.ok ? t('message.exported') : t('render.downloadFailed'));
  }

  // QUICK_ACTIONS: палитра Ctrl+K — те же действия, что в шапке/настройках, без поиска по меню.
  const quickActions: QuickAction[] = [
    { id: 'new-chat', label: t('sidebar.newChat'), hint: 'Ctrl+K', run: () => handleNewSession('chat') },
    { id: 'agent', label: t('sidebar.tabs.agent'), run: () => handleTabChange('projects') },
    { id: 'students', label: t('sidebar.tabs.students'), run: () => handleTabChange('students') },
    { id: 'settings', label: t('account.settings'), run: () => setSettingsOpen(true) },
    {
      id: 'personalization',
      label: t('prefs.tabPersonalization'),
      run: () => {
        setSettingsSection('personalization');
        setSettingsOpen(true);
      },
    },
    {
      id: 'theme',
      label: t('extras.actionTheme'),
      run: () => handleThemeChange(theme === 'dark' ? 'light' : 'dark'),
    },
    { id: 'export', label: t('message.exportMarkdown'), run: () => handleExportChat(activeSession) },
    { id: 'prompts', label: t('extras.promptsTitle'), hint: 'Ctrl+P', run: () => setPromptLibOpen(true) },
  ];

  // TABS_UNIFIED: chips follow the tab. The chat tab offers real controls (model, smart
  // search); the agent tab shows passive hint chips instead — it runs autonomously and picks its
  // own reasoning depth. Students also shows hint chips, but its reasoning on/off switch is a real
  // control and lives in the model picker, like in the chat tab.
  const quickChips: ChatQuickChip[] = !authenticated
    ? []
    : chatTab
      ? []
      : isAgent
        ? model === 'conexy-cowork'
          ? [
              { key: 'cowork-research', label: t('agent.coworkChipResearch') },
              { key: 'cowork-documents', label: t('agent.coworkChipDocuments') },
              { key: 'cowork-reports', label: t('agent.coworkChipReports') },
            ]
          : [
              { key: 'agent-autonomous', label: t('agent.chipAutonomous') },
              { key: 'agent-tools', label: t('agent.chipTools') },
              { key: 'agent-verify', label: t('agent.chipVerify') },
            ]
        : [
            { key: 'students-socratic', label: t('students.chipSocratic') },
            { key: 'students-topics', label: t('students.chipTopics') },
            { key: 'students-no-solutions', label: t('students.chipNoSolutions') },
          ];

  // LOGO_SWEEP: the start screen greets by time of day, next to the mark (Claude-style row).
  // USER_NAME: обращение берём ТОЛЬКО из персонализации. Подставлять email-локаль нельзя —
  // «Добрый вечер, b.kravtsov09» выглядит как техническая строка; без имени — нейтральное обращение.
  const displayName = preferredName ?? null;
  const greeting = t(greetingKey(activeTab), { name: displayName ?? t('chat.defaultName') });

  // Latest agent progress for the IDE bottom panel (the task checklist).
  const lastAssistant = [...(activeSession?.messages ?? [])].reverse().find((m) => m.role === 'assistant') ?? null;
  const latestTodos = lastAssistant?.todos ?? [];

  // STATUS_BAR: изменено 2026-09-24 (L8) — статус-бар выводится из состояния открытого чата.
  // Раньше в него писалась подпись фазы агента («Анализирую…»), которую статус-бар не узнавал и
  // показывал как «Готово», а после ошибки отправки там навсегда оставалось «Работает…».
  const agentStatus: AgentStatus = agentRunning
    ? 'Working…'
    : activeSession?.status === 'Completed'
      ? 'Completed'
      : activeSession?.status === 'Failed'
        ? 'Failed'
        : activeSession?.status === 'Stopped'
          ? 'Stopped'
          : 'Ready';
  const agentActivity = agentRunning ? (lastAssistant?.currentAction?.label ?? null) : null;

  // VISUAL_DESKTOP: `visualDesktop` объявлен выше — от него зависит выбор «где выполнять».
  // Reset the editor cursor info when switching sessions.
  useEffect(() => {
    setCursorInfo(null);
  }, [activeId]);

  function handleDividerMouseDown() {
    isDraggingRef.current = true;
  }

  useEffect(() => {
    function handleMouseMove(e: MouseEvent) {
      if (!isDraggingRef.current || !mainRef.current) return;
      const rect = mainRef.current.getBoundingClientRect();
      const newWidth = ((rect.right - e.clientX) / rect.width) * 100;
      if (newWidth >= 25 && newWidth <= 75) setWorkspaceWidth(newWidth);
    }
    function handleMouseUp() {
      isDraggingRef.current = false;
    }
    window.addEventListener('mousemove', handleMouseMove);
    window.addEventListener('mouseup', handleMouseUp);
    return () => {
      window.removeEventListener('mousemove', handleMouseMove);
      window.removeEventListener('mouseup', handleMouseUp);
    };
  }, []);

  // BUGFIX_PERF: stable identity — it is a dependency of handleNewChat, which is passed to the
  // memoised MessageBubble.
  const handleTabChange = useCallback((next: ChatSessionKind) => {
    setActiveTab(next);
    // A top-level tab switch opens a fresh, empty composer for that mode — it must
    // never auto-restore the last-opened chat of the previous (or current) mode.
    // We set a draft id (not null) so a workspace chatId is already available if the
    // user creates files manually before ever sending a message to the agent.
    setActiveId(uid());
    // STUDENTS_REASONING: added 2026-09-23. Reasoning now has an explicit toggle in students mode
    // too, so the tab switch also picks its default. Students keeps reasoning ON by default — that
    // is the behaviour it had while the depth was hard-coded server-side, and making it explicit
    // keeps it discoverable instead of silently changing how the tutor answers. The chat tab keeps
    // the chat default (off).
    setThinking(next === 'students');
    // SMART_SEARCH_DEFAULT: умный поиск включён по умолчанию во всех моделях чата (flash/pro),
    // поэтому переключение вкладки его не сбрасывает.
    setSmartSearch(true);
    setReasoningEffort('high');
    // INCOGNITO_CHAT: switching tabs leaves the incognito mode behind with the old chat.
    setIncognito(false);
    if (next === 'projects') setModel('conexy-coder');
    else if (next === 'students') setModel('ConexyV1-pro');
    else setModel('ConexyV1-flash');
  }, []);

  // WORKSPACE_DIRTY: добавлено 2026-09-24 — несохранённые вкладки редактора подтверждаются ДО того,
  // как открытый чат сменится: после смены WorkspacePanel уже перезагрузит вкладки нового чата.
  const workspaceShown = isAgent && !isMobile && !ideCollapsed;
  function guardLeave(action: () => void) {
    if (workspaceShown && workspaceDirty) {
      setPendingLeave(() => action);
      return;
    }
    action();
  }
  const guardLeaveRef = useRef(guardLeave);
  guardLeaveRef.current = guardLeave;

  // NEW_CHAT_LOGO: добавлено 2026-09-20
  /** Starts a fresh conversation in the current tab (used by the mark under a reply). */
  const handleNewChat = useCallback(() => {
    guardLeaveRef.current(() => handleTabChange(liveRef.current.activeTab));
  }, [handleTabChange]);

  // REASONING_DEFAULT_PRO: у «Pro» рассуждение — часть модели, поэтому тумблер включается сам при
  // выборе этой модели/сессии. Пользователь может выключить его вручную, но при следующем
  // переключении на Pro значение снова по умолчанию включено, а у Flash/агентских моделей — выкл.
  const defaultThinkingForModel = (value: ConexyModel) => value === 'ConexyV1-pro';

  function handleModelChange(next: ConexyModel) {
    setModel(next);
    setThinking(defaultThinkingForModel(next));
  }

  // COWORK_MODE / CHAT_MODEL_SYNC: изменено 2026-09-24 (M18) — открытый чат восстанавливает свою
  // модель: агентский — Coder или Cowork, обычный — flash или pro, «Ученики» — всегда pro.
  // Иначе следующее сообщение молча ушло бы в ту модель, что последней показывал переключатель.
  function applySessionModel(s: ChatSession) {
    const kind = s.kind ?? 'chat';
    if (kind === 'projects') {
      setModel(isAgentModel(s.model) ? s.model : 'conexy-coder');
    } else if (kind === 'students') {
      setModel('ConexyV1-pro');
      setThinking(true); // Ученики всегда Pro — рассуждение по умолчанию включено.
    } else {
      const next = s.model === 'ConexyV1-pro' ? 'ConexyV1-pro' : 'ConexyV1-flash';
      setModel(next);
      setThinking(defaultThinkingForModel(next));
    }
  }

  function openSession(id: string) {
    setActiveId(id);
    const selected = sessionsRef.current.find((s) => s.id === id);
    if (selected) applySessionModel(selected);
    // INCOGNITO_CHAT: opening another chat always returns to normal mode.
    setIncognito(false);
    if (isMobile) setSidebarOpen(false);
  }

  function handleNewSession(_kind: ChatSessionKind): string {
    // A brand-new chat exists only as the currently-open empty screen (a draft).
    // It is NOT added to the sidebar list and creates no backend entity until the
    // user sends the first message — see ensureSessionId, which materializes it.
    const draftId = uid();
    setActiveId(draftId);
    // INCOGNITO_CHAT: a new chat always starts as a normal one.
    setIncognito(false);
    return draftId;
  }

  function ensureSessionId(kind: ChatSessionKind): string {
    const current = sessions.find((s) => s.id === activeId);
    if (current && (current.kind ?? 'chat') === kind) return current.id;

    // First message: turn the draft (or a fresh id) into a real session.
    const id = !current ? (activeId ?? uid()) : uid();
    const session: ChatSession = {
      id,
      title: defaultTitle(kind, t),
      status: 'Idle',
      model,
      kind,
      messages: [],
      createdAt: Date.now(),
      // INCOGNITO_CHAT: добавлено 2026-09-20
      incognito: incognitoActive,
    };
    setSessions((prev) => [session, ...prev]);
    setActiveId(id);
    return id;
  }

  // Materializes the current agent draft (or reuses the active session) so manual file
  // operations have a stable chatId/workspace — the user no longer has to send a message
  // to the agent before they can start creating files.
  function ensureAgentWorkspace(): string {
    const existing = sessions.find((s) => s.id === activeId);
    if (existing) return existing.id;

    const id = activeId ?? uid();
    const session: ChatSession = {
      id,
      title: defaultTitle('projects', t),
      status: 'Idle',
      model: isAgentModel(model) ? model : 'conexy-coder',
      kind: 'projects',
      messages: [],
      createdAt: Date.now(),
    };
    setSessions((prev) => [session, ...prev]);
    setActiveId(id);
    return id;
  }

  // CHAT_PIN: добавлено 2026-09-23 — закрепление живёт на сервере, чтобы порядок сайдбара был
  // одинаковым на всех устройствах (раньше флаг оставался только в этом браузере).
  async function handlePinSession(id: string) {
    const session = sessionsRef.current.find((s) => s.id === id);
    const next = !(session?.isPinned ?? false);
    // Черновик и инкогнито-чат на сервере не существуют — закрепление останется локальным.
    const shouldAskServer = Boolean(session) && !session!.incognito && session!.remote && GUID_LIKE.test(id);

    // Оптимистично: порядок должен перестроиться сразу, а не после ответа сервера.
    setSessions((prev) => prev.map((s) => (s.id === id ? { ...s, isPinned: next } : s)));

    if (!shouldAskServer) return;

    try {
      await setChatPinned(id, next);
      // Отмечаем время переключения, чтобы синхронизация, ушедшая до него, не вернула старый флаг.
      recentPinsRef.current.set(id, { isPinned: next, at: Date.now() });
      pendingPinsRef.current.delete(id);
    } catch (e) {
      const status = httpStatus(e);
      // 404 = у чата ещё нет ни одной строки истории (ход не дописан), поэтому пин некуда сохранить.
      // Не откатываем и не теряем его: запоминаем как неподтверждённый и досылаем в syncChats, как
      // только сервер начнёт отдавать этот чат. Любая другая ошибка — откат, иначе состояние
      // разойдётся с сервером и следующий sync молча вернёт старый порядок.
      if (status === 404) {
        console.warn('[ChatPin] the chat is not stored yet; pin kept locally', { id });
        pendingPinsRef.current.set(id, next);
        return;
      }

      console.warn('[ChatPin] could not pin the chat on the server', { id, status, error: String(e) });
      showToast(t('chat.pinFailed'));
      setSessions((prev) => prev.map((s) => (s.id === id ? { ...s, isPinned: !next } : s)));
    }
  }

  // CHAT_HIDE: скрыть чат из общего списка / вернуть его. Флаг хранится на сервере (все устройства).
  async function handleHideSession(id: string, hidden: boolean) {
    const session = sessionsRef.current.find((s) => s.id === id);
    if (!session || session.incognito) return;
    const shouldAskServer = session.remote && GUID_LIKE.test(id);

    setSessions((prev) => prev.map((s) => (s.id === id ? { ...s, isHidden: hidden } : s)));
    recentHidesRef.current.set(id, Date.now());
    // Скрытый открытый чат уходит с экрана — иначе кажется, что ничего не произошло.
    if (hidden && activeIdRef.current === id) handleNewSession(session.kind ?? 'chat');
    showToast(hidden ? t('chat.hidden') : t('chat.unhidden'));

    if (!shouldAskServer) return;
    try {
      await setChatHidden(id, hidden);
      recentHidesRef.current.set(id, Date.now());
    } catch (e) {
      console.warn('[ChatHide] could not update the chat on the server', { id, error: String(e) });
      showToast(t('chat.hideFailed'));
      setSessions((prev) => prev.map((s) => (s.id === id ? { ...s, isHidden: !hidden } : s)));
    }
  }

  // CHAT_HIDE: открыть скрытый чат из настроек — он работает как обычный, но в список не возвращается.
  function handleOpenHiddenSession(id: string) {
    guardLeave(() => {
      const target = sessionsRef.current.find((s) => s.id === id);
      if (target?.kind && target.kind !== activeTab) handleTabChange(target.kind);
      openSession(id);
      setSettingsOpen(false);
    });
  }

  // CHAT_RENAME: добавлено 2026-09-23 — имя сохраняется на сервере, чтобы приехать на другое устройство.
  async function handleRenameSession(id: string, title: string) {
    const trimmed = title.trim();
    if (!trimmed) return;

    const session = sessionsRef.current.find((s) => s.id === id);
    // Черновик и инкогнито-чат на сервере не существуют — переименование останется локальным.
    const shouldAskServer = Boolean(session) && !session!.incognito && session!.remote && GUID_LIKE.test(id);

    if (shouldAskServer) {
      try {
        await renameChat(id, trimmed);
      } catch (e) {
        const status = httpStatus(e);
        // 404 = сервер такого чата у этого пользователя не знает: локальное имя всё равно корректно.
        // Любая другая ошибка — не применяем, иначе имя разойдётся с сервером и будет перезаписано
        // ближайшей синхронизацией.
        if (status !== 404) {
          console.warn('[ChatRename] could not rename the chat on the server', { id, status, error: String(e) });
          showToast(t('chat.renameFailed'));
          return;
        }
      }
    }

    setSessions((prev) => prev.map((s) => (s.id === id ? { ...s, title: trimmed } : s)));
    // Отмечаем время переименования, чтобы синхронизация, ушедшая до него, не вернула старое имя.
    recentRenamesRef.current.set(id, { title: trimmed, at: Date.now() });
  }

  // CHAT_DELETE: добавлено 2026-09-23
  // Удаление теперь физическое: сначала сервер (история + рабочая область), и только потом
  // локальный список. Раньше чат исчезал только в этом браузере, а следующий sync возвращал его из
  // базы обратно.
  async function handleDeleteSession(id: string) {
    const session = sessionsRef.current.find((s) => s.id === id);
    // A chat that never reached the server (draft, incognito) has nothing to delete there.
    const shouldAskServer = Boolean(session) && !session!.incognito && GUID_LIKE.test(id);

    // TURN_SCOPE: идущий в этом чате ход сначала останавливается — иначе воркер в finally записал
    // бы его историю обратно, и удалённый чат «воскрес» бы (M8).
    const ctx = registry.bySession(id);
    if (ctx?.taskId) {
      await signalrService.stopGeneration(ctx.taskId).catch((e: unknown) => {
        console.warn('[ChatDelete] could not stop the running turn first', { id, error: String(e) });
      });
    } else if (ctx) {
      ctx.stopRequested = true;
    }

    if (shouldAskServer) {
      try {
        await deleteChat(id);
      } catch (e) {
        const status = httpStatus(e);
        // 404 means the server has no such chat for this user: it is safe (and correct) to drop the
        // local copy anyway. Any other failure must NOT pretend the delete happened.
        if (status !== 404) {
          console.warn('[ChatDelete] could not delete the chat on the server', { id, status, error: String(e) });
          showToast(t('chat.deleteFailed'));
          return;
        }
      }
    }

    // Clear every reference to the deleted chat so it can never be re-opened: the session list,
    // the active id, and its turn (whose late SignalR deltas are dropped from now on).
    registry.end(registry.bySession(id));
    setSessions((prev) => prev.filter((s) => s.id !== id));
    if (activeIdRef.current === id) {
      setActiveId(uid());
      // INCOGNITO_CHAT: the deleted chat took its mode with it.
      setIncognito(false);
    }
  }

  // CHAT_SHARE: на телефоне — системная шторка через Web Share API, на десктопе — ссылка в
  // буфер обмена. Раньше кнопка просто копировала весь текст диалога с англоязычным тостом.
  async function handleShareSession(session: ChatSession) {
    // Черновик и инкогнито-чат на сервере не существуют — ссылке некуда вести.
    if (session.incognito || !session.remote || !GUID_LIKE.test(session.id)) {
      showToast(t('sidebar.shareUnavailable'));
      return;
    }

    // SHARE_PUBLIC: ссылка должна открываться у любого, поэтому сначала просим сервер выдать
    // публичный токен — он же и разрешение на чтение. Пока токена нет — делиться нечем.
    let url: string;
    try {
      const link = await createChatShareLink(session.id);
      url = publicShareUrl(link.token);
    } catch (e) {
      console.warn('[ChatShare] could not create a public link', { id: session.id, error: String(e) });
      showToast(t('sidebar.shareFailed'));
      return;
    }

    const title = session.title || t('chat.shareTitleFallback');

    // navigator.share есть и в части десктопных браузеров — тогда системная шторка предпочтительнее.
    if (navigator.share) {
      try {
        await navigator.share({ title, text: title, url });
      } catch (e) {
        // AbortError — пользователь закрыл шторку, ничего не выбрав. Это не сбой.
        if ((e as { name?: string })?.name !== 'AbortError') {
          console.warn('[ChatShare] native share failed', { id: session.id, error: String(e) });
          showToast(t('sidebar.shareFailed'));
        }
      }
      return;
    }

    try {
      await navigator.clipboard.writeText(url);
      showToast(t('sidebar.shareLinkCopied'));
    } catch (e) {
      console.warn('[ChatShare] could not copy the link', { id: session.id, error: String(e) });
      showToast(t('sidebar.shareFailed'));
    }
  }

  // SHARE_ADMIN: передача чата администратору. Гейт тот же, что у публичной ссылки: черновик и
  // инкогнито-чат на сервере не существуют, админу нечего открывать.
  function handleShareWithAdmin(session: ChatSession) {
    if (session.incognito || !session.remote || !GUID_LIKE.test(session.id)) {
      showToast(t('shareAdmin.unavailable'));
      return;
    }
    setShareAdminSession(session);
  }

  // Отправка жалобы: id чата захватывается до await, чтобы поздняя ошибка не относилась к другому
  // чату, если пользователь успел открыть диалог заново.
  async function submitShareWithAdmin(request: ShareToAdminRequest) {
    const session = shareAdminSession;
    if (!session) return;
    setShareAdminBusy(true);
    try {
      await shareChatWithAdmin(session.id, request);
      setShareAdminSession(null);
      showToast(t('shareAdmin.sent'));
    } catch (e) {
      const status = (e as { response?: { status?: number } })?.response?.status;
      showToast(status === 404 ? t('shareAdmin.unavailable') : humanError(e, t));
    } finally {
      setShareAdminBusy(false);
    }
  }

  // BUGFIX_PERF: stable identity (see liveRef above). Everything mutable is read from the ref so
  // the memo on MessageBubble survives per-token session updates.
  const startCompletion = useCallback(async (
    sessionId: string,
    prompt: string,
    attachments: TaskAttachment[],
    appendUserMessage: boolean,
    // CONTINUE_GENERATION: добавлено 2026-09-21 — when set, the answer resumes inside that
    // existing message instead of appending a new user/assistant pair.
    continueMessageId?: string,
    // REGENERATE_REPLACES_TURN: добавлено 2026-09-24 (C-10) — the turn replaces the chat's last
    // stored turn (regenerate / resend / edit of the last user message).
    regenerate?: boolean,
    // BRANCHING / VERSIONS: replace this existing assistant bubble in place (branch edit / regenerate)
    // instead of appending a new message after the chat.
    existingAssistantId?: string,
    // VERSIONS: a regeneration keeps the version list already put on the message; a branch edit starts
    // a new answer from scratch.
    keepVersions = false,
    // ISLAND: ход отправлен из окна-островка (компаньона демона).
    island = false,
    // ISLAND_MODEL: модель, которой идёт ход. Островок всегда передаёт свою (Coder/Cowork = агент),
    // иначе используется текущая модель основного чата.
    modelOverride?: ConexyModel,
  ): Promise<SendOutcome> => {
    const live = liveRef.current;
    const turns = registryRef.current!;
    const session = live.sessions.find((s) => s.id === sessionId);
    // ISLAND_MODEL: ход из островка всегда идёт МОДЕЛЬЮ ОСТРОВКА (Coder/Cowork = агент с
    // инструментами), а не текущей моделью основного чата. Иначе островок отвечал чат-моделью
    // («у меня нет доступа к файлам») вместо агента. modelOverride задаёт islandSend.
    const sendModel = modelOverride ?? liveRef.current.model;
    // SESSION_ISOLATION: a reply to a request of a previous account must not touch this one.
    const ownerAtStart = storeUserRef.current;

    // TURN_GUARD (H6): один ход на чат. Раньше Enter во время генерации отправлял второй ход с тем же
    // taskId: бэкенд молча его выбрасывал, хвост ответа 1 лился в пузырь 2, а пузырь 1 навсегда
    // оставался «генерирующимся».
    if (turns.bySession(sessionId) || isSessionStreaming(session)) return { ok: false, reason: 'busy' };
    if (session?.forbidden) return { ok: false, reason: 'forbidden' };
    if (session?.needsTranscript) return { ok: false, reason: 'loading' };

    const kind = session?.kind ?? live.activeTab;
    const continueTarget = continueMessageId
      ? session?.messages.find((m) => m.id === continueMessageId)
      : undefined;
    const continueFrom = continueTarget?.content;
    const previousSessionStatus = session?.status ?? 'Idle';

    const assistantId = continueMessageId ?? existingAssistantId ?? uid();
    // Registered BEFORE the first await, so a second Enter in the same tick is already refused.
    const ctx: TurnContext = { sessionId, messageId: assistantId, startedAt: Date.now() };
    turns.begin(ctx);

    // WEB_DEVICE: добавлено 2026-10-18 — ход Coder/Cowork на ПК пользователя. Если ПК заведомо не в
    // сети, спрашиваем заранее; иначе шлём «fail» и спрашиваем, только если сервер ответит DEVICE_OFFLINE.
    // VISUAL_DESKTOP: в окне визуального десктопа агент ВСЕГДА работает на ПК пользователя — сохранённый
    // у старого чата target 'sandbox' игнорируется, но рабочая область (проект на ПК) наследуется.
    const desktopForcesDevice = isVisualDesktopDocument(window.location.pathname);
    const deviceChoice = isAgentModel(sendModel)
      ? desktopForcesDevice
        ? resolveDesktopExecutionChoice(sessionId)
        : resolveExecutionChoice(sessionId)
      : null;
    const useDevice = deviceChoice?.target === 'device';
    let deviceOfflinePolicy: DeviceOfflinePolicy = 'fail';
    let deviceProjectId: string | undefined;
    if (useDevice) {
      const status = deviceRef.current.status;
      const projects = status?.projects ?? [];
      // «Если ничего не выбрано — первая папка»: рабочая область, которую увидит пользователь в меню.
      deviceProjectId = projects.some((p) => p.id === deviceChoice.projectId)
        ? (deviceChoice.projectId ?? undefined)
        : (projects[0]?.id ?? deviceChoice.projectId ?? undefined);
      if (status && !status.online) {
        const choice = await deviceRef.current.askOffline();
        if (!choice) {
          turns.end(ctx);
          return { ok: false, reason: 'cancelled' };
        }
        deviceOfflinePolicy = choice;
      }
    }

    if (storeUserRef.current !== ownerAtStart) {
      turns.end(ctx);
      return { ok: false };
    }

    // Render the outgoing bubble before writing originals to IndexedDB or decoding new thumbnails.
    // The local draft URL belongs to the composer and is replaced before onSend resolves.
    const addAttachmentsToNewMessage = appendUserMessage && !continueMessageId && !existingAssistantId;
    const messageAttachments: MessageAttachment[] = addAttachmentsToNewMessage
      ? attachments.map(a => ({
          fileName: a.fileName,
          contentType: a.contentType,
          sizeBytes: Math.round(a.contentBase64.length * 3 / 4),
          previewUrl: draftAttachmentPreview(a),
        }))
      : [];

    const userMsg: ChatMessage = {
      id: uid(),
      role: 'user',
      content: prompt,
      thinking: '',
      status: 'complete',
      logs: [],
      screenshots: [],
      createdAt: Date.now(),
      model: sendModel,
      attachments: messageAttachments.length ? messageAttachments : undefined,
    };
    // ATTACHMENT_PILL: добавлено 2026-10-04 — пока модель читает вложение, показываем такую же
    // плашку, как «Ищу в интернете», чтобы не казалось, что генерация застыла. Живёт до первого
    // токена/статуса (см. appendTurnText/onAgentStatus/onThinkingToken).
    const attachmentAction: AgentAction | undefined = attachments.length
      ? (() => {
          const images = attachments.filter((a) => a.contentType.startsWith('image/')).length;
          const files = attachments.length - images;
          const translate = live.t;
          if (images > 0 && files === 0) {
            return { stage: 'processing', label: images > 1 ? translate('agent.processingImages') : translate('agent.processingImage') };
          }
          if (files > 0 && images === 0) {
            return { stage: 'processing', label: files > 1 ? translate('agent.processingFiles') : translate('agent.processingFile') };
          }
          return { stage: 'processing', label: translate('agent.processingAttachments') };
        })()
      : undefined;

    const assistantMsg: ChatMessage = {
      id: assistantId,
      role: 'assistant',
      content: '',
      thinking: '',
      status: 'streaming',
      logs: [],
      screenshots: [],
      createdAt: Date.now(),
      model: sendModel,
      awaitingTaskId: true,
      currentAction: attachmentAction ?? null,
    };

    const prepareTranscript = messageAttachments.length
      ? new Promise<void>(resolve => window.setTimeout(resolve, 0)).then(() => Promise.all(
          attachments.map(async (a, index) => {
            try {
              return await toMessageAttachment(a, !(session?.incognito ?? live.incognitoActive));
            } catch {
              const { previewUrl: _temporary, ...metadata } = messageAttachments[index];
              return metadata;
            }
          }),
        ))
      : null;
    if (prepareTranscript) pendingTranscriptAttachments.current.set(userMsg.id, prepareTranscript);

    setSessions((prev) =>
      updateSession(prev, sessionId, (s) => ({
        ...s,
        title: s.title === defaultTitle(kind, live.t)
          // ATTACHMENT_ONLY_SEND: у сообщения без текста (только фото) заголовком чата берём имя файла.
          ? (prompt.trim() || attachments[0]?.fileName || '').slice(0, 40)
          : s.title,
        status: 'Running',
        model: sendModel,
        messages: continueMessageId
          ? s.messages.map((m) =>
              m.id === continueMessageId
                ? { ...m, status: 'streaming', error: undefined, taskId: undefined, awaitingTaskId: true, currentAction: attachmentAction ?? m.currentAction }
                : m,
            )
          : existingAssistantId
            ? s.messages.map((m) =>
                m.id === existingAssistantId
                  ? {
                      ...m,
                      ...assistantMsg,
                      id: m.id,
                      createdAt: m.createdAt,
                      blocks: undefined,
                      steps: undefined,
                      taskId: undefined,
                      deviceQuestions: undefined,
                      deviceDiff: undefined,
                      versions: keepVersions ? m.versions : undefined,
                      activeVersion: keepVersions ? m.activeVersion : undefined,
                    }
                  : m,
              )
            : appendUserMessage
              ? [...s.messages, userMsg, assistantMsg]
              : [...s.messages, assistantMsg],
      })),
    );

    if (prepareTranscript) {
      const prepared = await prepareTranscript;
      pendingTranscriptAttachments.current.delete(userMsg.id);
      if (storeUserRef.current !== ownerAtStart) {
        turns.end(ctx);
        return { ok: false };
      }
      setSessions(prev => updateSession(prev, sessionId, s => ({
        ...s,
        messages: s.messages.map(m => m.id === userMsg.id ? { ...m, attachments: prepared } : m),
      })));
      // A stop while the files were being prepared never launches a server task.
      // Keep the sent message and the locally stopped answer so Repeat still works.
      if (ctx.stopRequested) return { ok: true };
      if (!turns.isActive(ctx)) return { ok: false, reason: 'cancelled' };
    }

    /** Takes the optimistic messages back out (the turn never reached the model). */
    const rollback = (status: ChatSession['status']) => {
      setSessions((prev) =>
        updateSession(prev, sessionId, (s) => ({
          ...s,
          status,
          messages: continueMessageId
            ? s.messages.map((m) =>
                m.id === continueMessageId
                  ? { ...m, status: continueTarget?.status ?? 'stopped', taskId: continueTarget?.taskId, awaitingTaskId: undefined }
                  : m,
              )
            : existingAssistantId
              ? s.messages.map((m) =>
                  m.id === existingAssistantId
                    ? { ...m, status: 'stopped', taskId: undefined, awaitingTaskId: undefined, currentAction: null }
                    : m,
                )
              : s.messages.filter((m) => m.id !== userMsg.id && m.id !== assistantMsg.id),
        })),
      );
    };

    try {
      // TURN_SCOPE (H6): sessionId больше не отправляется. Бэкенд превращал его в taskId, поэтому все
      // ходы чата жили в ОДНОЙ группе task_{id}, и события соседних ходов было не различить. Теперь у
      // каждого хода свой taskId; рабочая область и история по-прежнему ключуются chatId.
      const request: ConexyRequest = {
        model: sendModel,
        prompt,
        attachments: attachments.length ? attachments : undefined,
        thinking: live.thinking,
        reasoningEffort: live.reasoningEffort,
        smartSearch: live.smartSearch,
        studentsMode: live.students,
        chatId: sessionId,
        // INCOGNITO_CHAT: добавлено 2026-09-20 — 'incognitoActive' covers the very first
        // message (the session does not exist yet); later turns read the flag off the session.
        incognito: live.incognitoActive || live.sessionIncognito,
        // CONTINUE_GENERATION: the partial answer is handed back so the model finishes it.
        assistantPrefix: continueFrom?.trim() ? continueFrom : undefined,
        // CHAT_KIND_SYNC: режим вкладки сохраняется вместе с историей, чтобы на другом устройстве
        // чат учеников открылся в «Учениках», а не в общем чате.
        chatKind: live.sessions.find((s) => s.id === sessionId)?.kind ?? live.activeTab,
        regenerate: regenerate ? true : undefined,
        // Виджет доступен только на зарегистрированном Android; режим «Мой ПК» независим.
        // PHONE_AGENT_MODELS: только Pro и Coder — на Flash/Cowork телефонные инструменты не нужны.
        usePhone: shouldUsePhone(sendModel) ? true : undefined,
        // ORCHESTRA: флаг едет только для Coder; остальное решает сервер по тарифу.
        orchestra: live.orchestra && sendModel === 'conexy-coder' ? true : undefined,
        // GITHUB_PAT_PER_USER: личный токен едет только для агентских режимов (у чата нет git-инструментов).
        githubToken:
          sendModel === 'conexy-coder' || sendModel === 'conexy-cowork'
            ? (readGitHubToken() ?? undefined)
            : undefined,
        // MCP_CLEANUP: личные MCP-серверы хранятся на сервере (PUT /user/mcp) и подставляются оттуда
        // (ConexyService, USER_INTEGRATIONS) — localStorage-путь удалён как мёртвый.
        // ISLAND: ход отправлен из окна-островка (компаньона демона).
        island: island ? true : undefined,
      };

      // WEB_DEVICE: ПК мог отключиться между опросом статуса и отправкой — тогда тот же диалог и повтор.
      let res: ConexyResponse;
      for (;;) {
        try {
          res = await runTask(
            useDevice
              ? { ...request, useDevice: true, remoteApprovals: true, deviceProjectId, deviceOfflinePolicy }
              : request,
          );
          break;
        } catch (e) {
          if (!useDevice || deviceOfflinePolicy !== 'fail' || deviceErrorCode(e) !== 'DEVICE_OFFLINE') throw e;

          const choice = await deviceRef.current.askOffline();
          if (!choice) {
            turns.end(ctx);
            rollback(previousSessionStatus === 'Running' ? 'Idle' : previousSessionStatus);
            return { ok: false, reason: 'cancelled' };
          }
          deviceOfflinePolicy = choice;
        }
      }

      const taskId = res.id;
      const waitingDevice = res.waitingForDevice === true;
      if (storeUserRef.current !== ownerAtStart) return { ok: true };
      setSessions((prev) =>
        updateSession(prev, sessionId, (s) => ({
          ...s,
          taskId,
          remote: true,
          // TRANSCRIPT_REFRESH (M25): the server's next change to this chat is our own.
          unsyncedTurns: (s.unsyncedTurns ?? 0) + 1,
          messages: s.messages.map((m) =>
            m.id === assistantId
              ? { ...m, taskId, awaitingTaskId: undefined, waitingDevice: waitingDevice || undefined }
              : m,
          ),
        })),
      );

      if (ctx.stopRequested || !turns.isActive(ctx)) {
        // Stop was pressed (or the chat deleted) while the request was in flight: the turn is already
        // closed on screen — cancel it on the server too.
        turns.end(ctx);
        void opsRef.current.stopOnServer({ sessionId, messageId: assistantId, taskId });
        return { ok: true };
      }

      turns.attachTask(ctx, taskId);
      await opsRef.current.joinTurnGroups(ctx);
      return { ok: true };
    } catch (e) {
      turns.end(ctx);
      if (storeUserRef.current !== ownerAtStart) return { ok: false };
      const status = httpStatus(e);
      const code = errorCode(e);

      // SUBSCRIPTION_TIERS: добавлено 2026-09-17
      const data = (e as { response?: { data?: { error?: string; limit?: string; resetsAt?: string } } })?.response?.data;
      if (code === 'LIMIT_EXCEEDED') {
        setLimitExceeded({ limit: data?.limit ?? 'unknown', resetsAt: data?.resetsAt ?? '' });
        setUpgradeOpen(true);
        setSessions((prev) =>
          updateSession(prev, sessionId, (s) => ({
            ...s,
            status: 'Failed',
            messages: s.messages.map((m) =>
              m.id === assistantMsg.id ? { ...m, status: 'error', error: live.t('agent.limitExceeded'), awaitingTaskId: undefined } : m,
            ),
          })),
        );
        void live.refreshUsage();
        return { ok: false };
      }

      // TURN_GUARD (C-2): 409 — в этом чате ещё идёт ход (другая вкладка/устройство). 403 — чат
      // чужой. Ни то, ни другое не ответ модели: оптимистичные сообщения убираются, текст и файлы
      // возвращаются в композер.
      if (status === 409 || code === 'TURN_IN_FLIGHT') {
        rollback(previousSessionStatus === 'Running' ? 'Idle' : previousSessionStatus);
        return { ok: false, reason: 'busy' };
      }
      if (status === 403 || code === 'CHAT_FORBIDDEN') {
        rollback(previousSessionStatus === 'Running' ? 'Idle' : previousSessionStatus);
        opsRef.current.markChatForbidden(sessionId);
        return { ok: false, reason: 'forbidden' };
      }

      // ATTACHMENT_SIZE_LIMIT: добавлено 2026-09-22 — прокси (nginx, дефолт 1MB) режет тело
      // раньше бэкенда и отдаёт голый 413. Это не ошибка модели, а неудавшаяся отправка,
      // поэтому оптимистичные сообщения убираем из ленты, а текст и файлы возвращает композер.
      if (status === 413 && appendUserMessage) {
        rollback('Idle');
        return { ok: false, tooLarge: true };
      }

      const message = humanError(e, live.t);
      setSessions((prev) =>
        updateSession(prev, sessionId, (s) => ({
          ...s,
          status: 'Failed',
          messages: s.messages.map((m) =>
            m.id === assistantMsg.id ? { ...m, status: 'error', error: message, awaitingTaskId: undefined } : m,
          ),
        })),
      );
      // LIVE_VOICE_DISABLED: закомментировано временно, см. 2026-09-17
      // liveRespondRef.current?.reject(new Error(message));
      return { ok: false };
    }
  }, []);

  /** Refusals of the bubble actions (regenerate, resend, edit, continue) are said out loud. */
  const notifyOutcome = useCallback((outcome: SendOutcome) => {
    if (outcome.ok) return;
    const live = liveRef.current;
    if (outcome.reason === 'busy') live.showToast(live.t('sync.turnInFlight'));
    else if (outcome.reason === 'forbidden') live.showToast(live.t('sync.chatForbidden'));
    else if (outcome.reason === 'loading') live.showToast(live.t('sync.loadingChat'));
  }, []);

  // ISLAND: добавлено 2026-12-08 — динамический островок поверх приложения. Его чаты — ОБЫЧНЫЕ
  // сессии основного приложения: сохраняются в сайдбаре и открываются там же; история видна и
  // в самом островке. AI-операции острова идут только через Coder/Cowork и списывают квоту
  // аккаунта из того же пула, что и обычный вайб-кодинг.
  const [islandOn, setIslandOn] = useState<boolean>(() => {
    try { return localStorage.getItem('conexy-island-on') !== '0'; } catch { return true; }
  });
  const [islandChatId, setIslandChatId] = useState<string | null>(null);
  const [islandKind, setIslandKind] = useState<'coder' | 'cowork'>(() => {
    try { return localStorage.getItem('conexy-island-model') === 'cowork' ? 'cowork' : 'coder'; } catch { return 'coder'; }
  });
  useEffect(() => {
    try { localStorage.setItem('conexy-island-on', islandOn ? '1' : '0'); } catch { /* ignore */ }
  }, [islandOn]);
  useEffect(() => {
    try { localStorage.setItem('conexy-island-model', islandKind); } catch { /* ignore */ }
  }, [islandKind]);
  const islandModelId: ConexyModel = islandKind === 'cowork' ? 'conexy-cowork' : 'conexy-coder';
  const islandSession = sessions.find((s) => s.id === islandChatId) ?? null;
  const islandLast = islandSession?.messages[islandSession.messages.length - 1] ?? null;
  const islandPhase: IslandPhase =
    !islandLast || islandLast.role !== 'assistant' || islandLast.status !== 'streaming'
      ? 'idle'
      : assistantPhase(islandLast) === 'thinking'
        ? 'thinking'
        : assistantPhase(islandLast) === 'tool_calling'
          ? 'working'
          : 'answering';
  const islandPool = limitPoolForModel(usage, islandModelId);
  const islandQuota = islandPool && islandPool.limit > 0 && !isInfiniteLimit(islandPool.limit)
    ? { used: islandPool.used, limit: islandPool.limit }
    : undefined;
  const islandMessages = useMemo(
    () => (islandSession?.messages ?? []).map((m) => ({
      id: m.id,
      role: m.role === 'user' ? ('user' as const) : ('agent' as const),
      text: m.content ?? '',
      thinking: m.thinking,
      streaming: m.status === 'streaming',
      createdAt: m.createdAt,
    })),
    [islandSession],
  );
  const islandChats = useMemo(
    () => sessions
      .filter((s) => s.messages.length > 0)
      .slice(0, 30)
      .map((s) => {
        const last = s.messages[s.messages.length - 1];
        return {
          id: s.id,
          title: s.title,
          at: last?.createdAt ?? s.createdAt,
          preview: (last?.content ?? '').slice(0, 40),
          active: s.id === islandChatId,
        };
      }),
    [sessions, islandChatId],
  );

  // ISLAND_WINDOW: команды окну-компаньону (демон слушает console-канал Chromium-окна).
  const islandHostPost = useCallback((payload: Record<string, unknown>) => {
    try { console.log('@@island ' + JSON.stringify(payload)); } catch { /* ignore */ }
  }, []);

  // ISLAND_SHELF: файлы, брошенные на островок из Проводника. Живут на «Полке», пока человек не
  // отправит их в чат островка (тогда уходят обычными вложениями хода).
  const [islandShelf, setIslandShelf] = useState<{ id: string; name: string; size: number; at: number; file: File | null; path?: string }[]>([]);

  /** File → TaskAttachment (data URL → чистый base64): формат, который принимает startCompletion. */
  function islandFileToAttachment(file: File): Promise<TaskAttachment> {
    return new Promise((resolve, reject) => {
      const reader = new FileReader();
      reader.onload = () => {
        const result = String(reader.result ?? '');
        const comma = result.indexOf(',');
        resolve({
          fileName: file.name,
          contentBase64: comma >= 0 ? result.slice(comma + 1) : result,
          contentType: file.type || 'application/octet-stream',
        });
      };
      reader.onerror = () => reject(reader.error ?? new Error('file read failed'));
      reader.readAsDataURL(file);
    });
  }

  async function islandSendFiles(files: File[], paths: string[] = []) {
    if (!token || (files.length === 0 && paths.length === 0)) return;
    const existing = islandChatId ? sessionsRef.current.find((s) => s.id === islandChatId) : null;
    if (existing && (registry.bySession(existing.id) || isSessionStreaming(existing))) {
      showToast(t('sync.turnInFlight'));
      return;
    }
    const pathName = paths[0] ? paths[0].split(/[\\/]/).pop() || paths[0] : '';
    const title = files.length === 1 ? files[0].name : paths.length === 1 ? pathName : `Файлы (${files.length + paths.length})`;
    const targetId = existing?.id ?? uid();
    if (!existing) {
      const session: ChatSession = {
        id: targetId,
        title: title.slice(0, 48) || 'Чат островка',
        status: 'Idle',
        model: islandModelId,
        kind: 'projects',
        messages: [],
        createdAt: Date.now(),
      };
      setSessions((prev) => [session, ...prev]);
      setIslandChatId(targetId);
    }
    let attachments: TaskAttachment[] = [];
    if (files.length > 0) {
      try {
        attachments = await Promise.all(files.map(islandFileToAttachment));
      } catch {
        showToast(t('sync.turnInFlight'));
        return;
      }
    }
    // ISLAND_DROP_CDP: пути из Проводника читает агент на ПК (file_read), вложения — только для
    // реальных File (HTML5-drop). Пути перечисляем текстом, чтобы агент сразу знал, что открывать.
    const text = paths.length > 0
      ? (files.length > 0
          ? 'Посмотри файлы с полки островка (вложения ниже) и прочитай ещё эти пути на ПК:\n'
          : 'Прочитай файлы с полки островка (они лежат на ПК):\n')
        + paths.map((p) => `- ${p}`).join('\n')
      : files.length === 1
        ? `Посмотри файл «${files[0].name}» с полки островка`
        : `Посмотри файлы с полки островка (${files.length})`;
    void startCompletion(targetId, text, attachments, true, undefined, undefined, undefined, undefined, true, islandModelId).then(notifyOutcome);
  }

  function islandSend(text: string) {
    if (!token || !text.trim()) return;
    const existing = islandChatId ? sessionsRef.current.find((s) => s.id === islandChatId) : null;
    if (existing && (registry.bySession(existing.id) || isSessionStreaming(existing))) {
      showToast(t('sync.turnInFlight'));
      return;
    }
    const targetId = existing?.id ?? uid();
    if (!existing) {
      const session: ChatSession = {
        id: targetId,
        title: text.slice(0, 48) || 'Чат островка',
        status: 'Idle',
        model: islandModelId,
        kind: 'projects',
        messages: [],
        createdAt: Date.now(),
      };
      setSessions((prev) => [session, ...prev]);
      setIslandChatId(targetId);
    }
    void startCompletion(targetId, text, [], true, undefined, undefined, undefined, undefined, true, islandModelId).then(notifyOutcome);
  }

  async function handleSend(prompt: string, attachments: TaskAttachment[]): Promise<SendOutcome> {
    // ATTACHMENT_ONLY_SEND: пустой текст допустим, если есть вложение — отправить можно только фото.
    if ((!prompt.trim() && attachments.length === 0) || !token) return { ok: false };
    // TURN_GUARD (H6): как и у regenerate/resend/edit — пока в открытом чате идёт ход, новый не
    // отправляется (текст остаётся в композере).
    if (activeSession && (registry.bySession(activeSession.id) || isSessionStreaming(activeSession))) {
      return { ok: false, reason: 'busy' };
    }
    const sessionId = ensureSessionId(activeTab);
    if (regeneratingSessions.current.has(sessionId)) return { ok: false, reason: 'busy' };
    return startCompletion(sessionId, prompt, attachments, true);
  }

  // LIVE_VOICE_DISABLED: закомментировано временно, см. 2026-09-17 (sendLiveMessage удалён вместе с
  // глобальным streamingRef; при возврате голосового режима строить его поверх startCompletion).

  /** True while a turn of this chat is being generated (this tab, or another tab via storage). */
  const sessionBusy = useCallback((s: ChatSession) =>
    Boolean(registryRef.current?.bySession(s.id)) || isSessionStreaming(s), []);

  // BUGFIX_PERF: stable callbacks (see liveRef) so MessageBubble's memo is not defeated.
  const handleRegenerate = useCallback((assistantMessageId: string) => {
    const live = liveRef.current;
    if (!live.token) return;
    const session = live.sessions.find((s) => s.id === live.activeId);
    if (!session) return;
    if (sessionBusy(session) || regeneratingSessions.current.has(session.id)) {
      live.showToast(live.t('sync.turnInFlight'));
      return;
    }
    const idx = session.messages.findIndex((m) => m.id === assistantMessageId);
    if (idx < 0 || session.messages[idx].role !== 'assistant') return;
    if (idx !== session.messages.length - 1) {
      live.showToast(live.t('message.editLastOnly'));
      return;
    }

    // Find the user prompt this reply was answering.
    let prompt = '';
    let source: ChatMessage | undefined;
    for (let i = idx - 1; i >= 0; i--) {
      const m = session.messages[i];
      if (m.role === 'user') {
        prompt = m.content;
        source = m;
        break;
      }
    }

    // C-10: only the answer of the chat's LAST turn can replace that turn on the server.
    // REGENERATE_ATTACHMENT_ONLY: ход из одного вложения тоже повторяется — текст пуст, но файлы у
    // хода есть. Поэтому вложения собираем ДО правки списка версий и выходим, если повторять нечего:
    // раньше пустой prompt возвращался уже после мутации, и в версиях оставался пустой вариант, а
    // запрос так и не уходил.
    const owner = storeUserRef.current;
    regeneratingSessions.current.add(session.id);
    void (async () => {
      const attachments = source ? await replayAttachments(source) : [];
      const current = liveRef.current.sessions.find(s => s.id === session.id);
      const target = current?.messages.at(-1);
      if (storeUserRef.current !== owner || liveRef.current.activeId !== session.id ||
          !current || target?.id !== assistantMessageId || target.role !== 'assistant' ||
          sessionBusy(current)) return;
      const regenerate = !current.incognito && turnPersisted(target);
      if (source?.attachments && attachments.length !== source.attachments.length) {
        live.showToast(live.t('attachment.unavailable'));
        return;
      }
      if (!prompt.trim() && attachments.length === 0) {
        live.showToast(live.t('message.continueNoPrompt'));
        return;
      }

      // VERSIONS: каждая перегенерация — новый вариант ответа (до 6 штук).
      // VERSIONS_SNAPSHOT: первый вариант — это весь текущий ход, а не только текст.
      const versions = target.versions?.length
        ? target.versions
        : [{
            id: uid(),
            content: target.content,
            createdAt: target.createdAt,
            thinking: target.thinking,
            blocks: target.blocks,
          }];
      if (versions.length >= 6) {
        live.showToast(live.t('message.regenerateLimit'));
        return;
      }
      const nextVersions = [...versions, { id: uid(), content: '', createdAt: Date.now() }];
      const activeVersion = nextVersions.length - 1;
      setSessions((prev) =>
        updateSession(prev, session.id, (s) => ({
          ...s,
          messages: s.messages.map((m) => (m.id === target.id ? { ...m, versions: nextVersions, activeVersion } : m)),
        })),
      );

      await startCompletion(session.id, prompt, attachments, false, undefined, regenerate, target.id, true).then(
        notifyOutcome,
      );
    })().catch(error => {
      if (storeUserRef.current === owner) live.showToast(humanError(error, live.t));
    })
      .finally(() => regeneratingSessions.current.delete(session.id));
  }, [startCompletion, notifyOutcome, sessionBusy, replayAttachments]);

  // VERSIONS: переключение вариантов ответа — только локальное состояние, без запроса.
  // VERSIONS_SNAPSHOT: восстанавливаем весь отрисованный ход (content + thinking + blocks), иначе на
  // агентской вкладке экран не менялся: лента рисуется из `blocks`, а не из `content`.
  const handleVersionChange = useCallback((assistantMessageId: string, index: number) => {
    const live = liveRef.current;
    const session = live.sessions.find((s) => s.id === live.activeId);
    if (!session) return;
    setSessions((prev) =>
      updateSession(prev, session.id, (s) => ({
        ...s,
        messages: s.messages.map((m) => {
          if (m.id !== assistantMessageId || !m.versions || index < 0 || index >= m.versions.length) return m;
          const version = m.versions[index];
          return {
            ...m,
            content: version.content,
            thinking: version.thinking,
            blocks: version.blocks,
            activeVersion: index,
          };
        }),
      })),
    );
  }, []);

  // BRANCHING: переключение ветки пользователя — меняет и текст сообщения, и ответ под ним.
  // VERSIONS_SNAPSHOT: ответ ветки тоже восстанавливается целиком — с лентой и размышлениями.
  const handleBranchChange = useCallback((userMessageId: string, index: number) => {
    const live = liveRef.current;
    const session = live.sessions.find((s) => s.id === live.activeId);
    if (!session) return;
    const userIndex = session.messages.findIndex((m) => m.id === userMessageId);
    const user = session.messages[userIndex];
    if (!user?.branches || index < 0 || index >= user.branches.length) return;
    const assistantMessage = session.messages[userIndex + 1]?.role === 'assistant' ? session.messages[userIndex + 1] : undefined;
    const active = user.activeBranch ?? 0;
    const branches = user.branches.map((branch, i) =>
      i === active && assistantMessage ? { ...branch, assistant: snapshotAssistant(assistantMessage) } : branch,
    );
    const target = branches[index];
    setSessions((prev) =>
      updateSession(prev, session.id, (s) => ({
        ...s,
        messages: s.messages.map((m) => {
          if (m.id === user.id) return { ...m, content: target.text, branches, activeBranch: index };
          if (assistantMessage && m.id === assistantMessage.id) {
            return {
              ...m,
              content: target.assistant?.content ?? '',
              thinking: target.assistant?.thinking,
              blocks: target.assistant?.blocks,
              versions: target.assistant?.versions,
              activeVersion: target.assistant?.activeVersion,
            };
          }
          return m;
        }),
      })),
    );
  }, []);

  // COMPOSER_EDIT: a bubble opens the shared composer on both desktop and mobile.
  const handleBeginEdit = useCallback((messageId: string, content: string) => {
    setComposerEdit({ id: messageId, content });
  }, [setComposerEdit]);

  const handleSubmitEdit = useCallback(async (messageId: string, text: string): Promise<boolean> => {
    const live = liveRef.current;
    const editing = composerEditRef.current;
    if (!live.token || editing?.id !== messageId) return false;
    const session = live.sessions.find((s) => s.id === live.activeId);
    if (!session) return false;
    if (sessionBusy(session) || regeneratingSessions.current.has(session.id)) {
      live.showToast(live.t('sync.turnInFlight'));
      return false;
    }
    const message = session.messages.find((m) => m.id === messageId && m.role === 'user');
    if (!message) return false;
    const owner = storeUserRef.current;
    const stillEditing = () => storeUserRef.current === owner && liveRef.current.activeId === session.id &&
      composerEditRef.current === editing;

    // Restore every original before mutating local branches or replacing the server's last turn.
    // Saved history (e.g. on another device) can contain previews without the original bytes.
    // A user can also cancel or change chats while a large attachment is being read.
    let attachments: TaskAttachment[];
    regeneratingSessions.current.add(session.id);
    try {
      attachments = await replayAttachments(message);
    } catch (error) {
      if (stillEditing()) live.showToast(humanError(error, live.t));
      return false;
    } finally {
      regeneratingSessions.current.delete(session.id);
    }
    if (!stillEditing()) return false;
    const current = liveRef.current.sessions.find((s) => s.id === session.id);
    if (!current) return false;
    if (sessionBusy(current)) {
      live.showToast(live.t('sync.turnInFlight'));
      return false;
    }
    // Only the latest user turn can replace the last turn on the server.
    const index = current.messages.reduce((last, m, i) => (m.role === 'user' ? i : last), -1);
    const latest = current.messages[index];
    if (latest?.id !== messageId || latest.content !== message.content ||
        latest.attachments !== message.attachments) {
      live.showToast(live.t('message.editLastOnly'));
      return false;
    }
    if (attachments.length !== (latest.attachments?.length ?? 0)) {
      live.showToast(live.t('attachment.unavailable'));
      return false;
    }

    const assistantMessage = current.messages[index + 1]?.role === 'assistant' ? current.messages[index + 1] : undefined;

    const active = message.activeBranch ?? 0;
    const branches = message.branches?.length
      ? [...message.branches]
      : [{ id: message.id, text: message.content, createdAt: message.createdAt, assistant: assistantMessage ? snapshotAssistant(assistantMessage) : undefined }];
    // Перед созданием новой ветки сохраняем текущий ответ в активной.
    if (branches[active]) {
      branches[active] = {
        ...branches[active],
        text: message.content,
        assistant: assistantMessage ? snapshotAssistant(assistantMessage) : branches[active].assistant,
      };
    }
    branches.push({ id: uid(), text, createdAt: Date.now() });
    const newIndex = branches.length - 1;

    setSessions((prev) =>
      updateSession(prev, session.id, (s) => ({
        ...s,
        messages: s.messages.map((m) =>
          m.id === message.id ? { ...m, content: text, branches, activeBranch: newIndex } : m,
        ),
      })),
    );

    const regenerate = !current.incognito && replacesLastTurn(current.messages, index);
    void startCompletion(session.id, text, attachments, false, undefined, regenerate, assistantMessage?.id).then(notifyOutcome);
    return true;
  }, [startCompletion, notifyOutcome, sessionBusy, replayAttachments]);

  const handleCancelEdit = useCallback(() => setComposerEdit(null), [setComposerEdit]);

  // CONTINUE_GENERATION: добавлено 2026-09-21
  // BUGFIX_CONTINUE_CLICK: добавлено 2026-09-22 — раньше здесь были «тихие» return'ы (нет
  // токена, идёт стрим, пустой частичный ответ), из-за которых клик по «Продолжить» выглядел
  // как полностью мёртвая кнопка. Теперь каждый отказ либо логичен, либо виден пользователю.
  // Resumes a stopped answer: the already-streamed text goes back to the model as its own
  // truncated turn, and the reply keeps growing inside the very same message.
  const handleContinue = useCallback((messageId: string) => {
    const live = liveRef.current;
    if (!live.token) return;

    // Prefer the session currently on screen, then fall back to whichever session owns it.
    const session =
      live.sessions.find(
        (s) => s.id === live.activeId && s.messages.some((m) => m.id === messageId),
      ) ?? live.sessions.find((s) => s.messages.some((m) => m.id === messageId));
    if (!session) return;

    if (sessionBusy(session) || regeneratingSessions.current.has(session.id)) {
      // Something is already running in this chat — say so instead of swallowing the click.
      live.showToast(live.t('message.continueBusy'));
      return;
    }

    const index = session.messages.findIndex((m) => m.id === messageId);
    const target = session.messages[index];
    if (!target || target.role !== 'assistant') return;

    // The prompt this answer belongs to.
    let prompt = '';
    let source: ChatMessage | undefined;
    for (let i = index - 1; i >= 0; i--) {
      const m = session.messages[i];
      if (m.role === 'user') {
        prompt = m.content;
        source = m;
        break;
      }
    }
    if (!prompt.trim() && !source?.attachments?.length) {
      live.showToast(live.t('message.continueNoPrompt'));
      return;
    }

    // An answer stopped before the first token has nothing to resume from; the call is still made
    // with an empty prefix, so the model simply answers the prompt again inside the same message
    // instead of the button doing nothing at all.
    // TURN_REPLAY: продолжаем ход с его вложениями — сервер вырезает предыдущий ход из истории,
    // так что без повторной отправки фото пропали бы из контекста.
    // CONTINUE_ATTACHMENT_ONLY: ход мог быть из одного вложения — тогда текст пуст, но файлы у хода
    // есть, и продолжать его надо с ними (иначе модель «переставала видеть» вложенное).
    const owner = storeUserRef.current;
    regeneratingSessions.current.add(session.id);
    void (async () => {
      const attachments = source ? await replayAttachments(source) : [];
      const current = liveRef.current.sessions.find(s => s.id === session.id);
      if (storeUserRef.current !== owner || !current || sessionBusy(current) ||
          !current.messages.some(m => m.id === messageId && m.status === 'stopped')) return;
      if (source?.attachments && attachments.length !== source.attachments.length) {
        live.showToast(live.t('attachment.unavailable'));
        return;
      }
      if (!prompt.trim() && attachments.length === 0) {
        live.showToast(live.t('message.continueNoPrompt'));
        return;
      }
      await startCompletion(session.id, prompt, attachments, false, messageId).then(notifyOutcome);
    })().catch(error => {
      if (storeUserRef.current === owner) live.showToast(humanError(error, live.t));
    }).finally(() => regeneratingSessions.current.delete(session.id));
  }, [startCompletion, notifyOutcome, sessionBusy, replayAttachments]);

  // STOP_CONFIRM: изменено 2026-09-24 (M17) — «Стоп» останавливает ход ОТКРЫТОГО чата: экран
  // переключается сразу, а ответ хаба решает, что дальше (см. stopOnServer).
  function handleStop() {
    const session = activeSession;
    if (!session) return;
    const ctx = registry.bySession(session.id);
    const last = session.messages[session.messages.length - 1];
    const messageId = ctx?.messageId ?? (isSessionStreaming(session) ? last.id : null);
    if (!messageId) return;

    // Without a live context (a turn another tab runs, or one left over) the id comes off the message.
    const taskId = ctx
      ? ctx.taskId
      : last.taskId ?? (last.awaitingTaskId ? undefined : session.taskId);

    if (ctx) {
      ctx.stopRequested = true;
      registry.end(ctx);
    }
    // CONTINUE_GENERATION: the stop marker is no longer baked into the text — it is rendered
    // from the 'stopped' status, so the stored content stays exactly the partial answer that
    // "Продолжить" hands back to the model.
    finalizeTurn({ sessionId: session.id, messageId }, 'stopped');
    clearTaskApprovals(taskId);

    // No task id yet: POST /run is still in flight — startCompletion cancels the turn right after
    // the server returns its id (ctx.stopRequested).
    if (taskId) void stopOnServer({ sessionId: session.id, messageId, taskId });
  }

  // AGENT_FEED_ZED: добавлено 2026-09-23 — клик по пути файла в строке действия агента.
  // BUGFIX_PERF: stable identity so MessageBubble's memo holds.
  const handleOpenWorkspaceFile = useCallback((path: string) => {
    openFileNonceRef.current += 1;
    setOpenFileRequest({ path, nonce: openFileNonceRef.current });
  }, []);

  // COMMAND_CONFIRM: добавлено 2026-09-20
  // CONFIRM_GATE: добавлено 2026-09-22 — сервер теперь отвечает `false`, если ожидающего решения
  // уже нет (гейт сломался или задача завершилась). Это больше не тихий no-op: пользователь видит,
  // что решение не применилось, и не остаётся в уверенности, что команда была одобрена.
  // BUGFIX_PERF: stable identity so MessageBubble's memo holds.
  const handleCommandDecision = useCallback(async (actionId: string, approved: boolean, allowAll: boolean) => {
    const live = liveRef.current;
    const taskId = live.pendingAction?.taskId ?? registryRef.current?.bySession(live.activeId)?.taskId ?? live.sessionTaskId;
    setPendingAction(null);
    if (approved && allowAll && taskId) setAllowAllTaskId(taskId);
    // PHONE_AGENT: решение принято здесь — push-уведомление с кнопками больше не нужно.
    cancelPhoneNotification({ actionId });
    try {
      const delivered = await signalrService.confirmAction(actionId, approved, allowAll);
      if (!delivered) {
        if (approved && allowAll) setAllowAllTaskId(null);
        live.showToast(live.t('toast.confirmExpired'));
      }
      return delivered;
    } catch (err) {
      console.error('[CommandConfirm] ConfirmAction failed:', err);
      if (approved && allowAll) setAllowAllTaskId(null);
      live.showToast(live.t('toast.confirmFailed'));
      return false;
    }
  }, []);

  // COMMAND_CONFIRM: added 2026-09-20 — the user asked to be asked again for this task.
  async function handleDisableAllowAll() {
    const taskId = allowAllTaskId;
    setAllowAllTaskId(null);
    if (!taskId) return;
    try {
      await signalrService.setTaskAutoApproval(taskId, false);
    } catch (err) {
      console.error('[CommandConfirm] SetTaskAutoApproval failed:', err);
    }
  }

  // INCOGNITO_CHAT: добавлено 2026-09-20
  // Rendered in the chat header: an active switch while the chat is still empty, a passive
  // badge afterwards (the mode is locked, but the user must not forget it is on).
  // INCOGNITO_MOBILE: на телефоне шапка тесная — там только круглый призрак без подписи, и он
  // исчезает, как только в чате появилось первое сообщение (никакого бейджа в тесной строке).
  const incognitoControl = showIncognitoToggle ? (
    <button
      className={`incognito-toggle ${incognito ? 'incognito-toggle--on' : ''}${isMobile ? ' incognito-toggle--compact' : ''}`}
      onClick={() => setIncognito((v) => !v)}
      type="button"
      aria-pressed={incognito}
      aria-label={t('chat.incognito')}
      title={t('chat.incognitoHint')}
    >
      <GhostIcon size={isMobile ? 22 : 15} />
      {!isMobile && <span>{t('chat.incognito')}</span>}
    </button>
  ) : incognitoActive && !isMobile ? (
    <span className="incognito-badge" title={t('chat.incognitoHint')}>
      <GhostIcon size={15} />
      <span>{t('chat.incognito')}</span>
    </span>
  ) : null;

  // CHAT_ACTIONS: действия шапки чата (новый чат, меню чата). Показываются, когда чат не пуст —
  // то же условие, по которому показывается логотип, поэтому они есть везде, где есть переписка,
  // и на пк, и на мобилке.
  const chatActions =
    activeSession && !chatEmpty ? (
      <ChatHeaderActions
        session={activeSession}
        onNewChat={handleNewChat}
        onShare={handleShareSession}
        onShareAdmin={handleShareWithAdmin}
        onGoal={() => setGoalOpen(true)}
        onPin={handlePinSession}
        // WORKSPACE_DIRTY: скрытие открытого чата уводит с экрана так же, как удаление/смена чата,
        // поэтому несохранённые правки подтверждаются ДО него.
        onHide={(id, hidden) => guardLeave(() => void handleHideSession(id, hidden))}
        onRename={handleRenameSession}
        onDelete={(id) => guardLeave(() => void handleDeleteSession(id))}
        onExport={handleExportChat}
      />
    ) : null;

  // INCOGNITO_AURA: добавлено 2026-09-20
  // The incognito look is document-level state, so the amber aura can sit behind everything
  // (sidebar included) with the theme variables switching to the black/yellow palette.
  useEffect(() => {
    const root = document.documentElement;
    if (incognitoActive) root.setAttribute('data-incognito', 'true');
    else root.removeAttribute('data-incognito');
    return () => root.removeAttribute('data-incognito');
  }, [incognitoActive]);

  // CHAT_SHARE: открыть чат, пришедший ссылкой. Ждём, пока синхронизация подтянет список, —
  // на первом рендере чата ещё нет, а ссылку без него открыть нечем. Если чат так и не появился
  // (ссылка от чужого аккаунта), ничего не делаем: текущий экран остаётся на месте.
  useEffect(() => {
    const linked = chatIdFromHash(route);
    if (!linked || openedLinkRef.current === linked) return;

    const session = sessions.find((s) => s.id.toLowerCase() === linked.toLowerCase());
    if (!session) {
      // CHAT_SHARE_LINK: добавлено 2026-09-24 — синхронизация приносит только первые N чатов, а ссылка
      // может вести на более старый. Спрашиваем сервер об этом одном чате; чужой чат (404) — не открываем.
      if (token && linkFetchRef.current !== linked) {
        linkFetchRef.current = linked;
        const userAtStart = storeUserRef.current;
        void getChat(linked)
          .then((chat) => {
            if (!chat || storeUserRef.current !== userAtStart) return;
            const stub = sessionFromServer(chat, null, defaultTitle(kindFromServer(chat.kind), liveRef.current.t));
            setSessions((prev) =>
              prev.some((s) => s.id.toLowerCase() === stub.id.toLowerCase()) ? prev : [...prev, stub],
            );
          })
          .catch((e: unknown) => console.warn('[ChatShare] could not load the linked chat', { chatId: linked, error: String(e) }));
      }
      return;
    }

    openedLinkRef.current = linked;
    setActiveId(session.id);
    setActiveTab(session.kind ?? 'chat');
    // CHAT_MODEL_SYNC (M18): Cowork-чат по ссылке открывается как Cowork, flash/pro — как были.
    applySessionModel(session);
    setIncognito(false);
    if (isMobile) setSidebarOpen(false);
    // eslint-disable-next-line react-hooks/exhaustive-deps
  }, [route, sessions, isMobile]);

  // ISLAND_ARTIFACT_DEEPLINK: стартовый прогон — читаем ?chat и ?artifact (их кладёт демон, открывая
  // визуальный десктоп по кнопке «Открыть» у артефакта в островке) и сразу убираем из адресной строки.
  useEffect(() => {
    if (!visualDesktop) return;
    const params = new URLSearchParams(window.location.search);
    const chat = params.get('chat');
    const artifact = params.get('artifact');
    if (!chat && !artifact) return;
    params.delete('chat');
    params.delete('artifact');
    const query = params.toString();
    window.history.replaceState(
      {},
      '',
      `${window.location.pathname}${query ? `?${query}` : ''}${window.location.hash}`,
    );
    if (chat) deepLinkChatRef.current = chat;
    if (artifact) deepLinkArtifactRef.current = artifact;
  }, [visualDesktop]);

  // ISLAND_ARTIFACT_DEEPLINK: открыть чат и артефакт по глубокой ссылке. Как и #/chat/<id>, ждём,
  // пока синхронизация подтянет сессию (или дотягиваем её одним запросом), затем открываем чат и
  // панель артефакта. openArtifact ставит цель заранее — панель покажет её, как только сообщение
  // зарегистрирует артефакт в сторе.
  useEffect(() => {
    const chatId = deepLinkChatRef.current;
    if (!chatId) return;

    const session = sessions.find((s) => s.id.toLowerCase() === chatId.toLowerCase());
    if (!session) {
      if (token && deepLinkFetchRef.current !== chatId) {
        deepLinkFetchRef.current = chatId;
        const userAtStart = storeUserRef.current;
        void getChat(chatId)
          .then((chat) => {
            if (!chat || storeUserRef.current !== userAtStart) return;
            const stub = sessionFromServer(chat, null, defaultTitle(kindFromServer(chat.kind), liveRef.current.t));
            setSessions((prev) =>
              prev.some((s) => s.id.toLowerCase() === stub.id.toLowerCase()) ? prev : [...prev, stub],
            );
          })
          .catch((e: unknown) => console.warn('[IslandArtifact] could not load the linked chat', { chatId, error: String(e) }));
      }
      return;
    }

    deepLinkChatRef.current = null;
    setActiveId(session.id);
    setActiveTab(session.kind ?? 'chat');
    applySessionModel(session);
    setIncognito(false);
    if (isMobile) setSidebarOpen(false);

    const artifactId = deepLinkArtifactRef.current;
    deepLinkArtifactRef.current = null;
    if (artifactId) openArtifact(artifactId);
    // eslint-disable-next-line react-hooks/exhaustive-deps
  }, [sessions, token, isMobile]);

  // PHONE_AGENT: тап по уведомлению открывает его чат — тем же путём, что и ссылка на чат: чат из списка
  // или, если его там нет, один запрос к серверу. Обработчик живёт в ref, чтобы подписка была одна.
  const openChatFromNotificationRef = useRef<(chatId: string) => void>(() => undefined);
  openChatFromNotificationRef.current = (chatId: string) => {
    if (!token) return;
    const activate = (session: ChatSession) => {
      setSettingsOpen(false);
      setActiveId(session.id);
      setActiveTab(session.kind ?? 'chat');
      applySessionModel(session);
      setIncognito(false);
      if (isMobile) setSidebarOpen(false);
    };
    const lower = chatId.toLowerCase();
    const known = sessionsRef.current.find((s) => s.id.toLowerCase() === lower);
    if (known) {
      activate(known);
      return;
    }
    const userAtStart = storeUserRef.current;
    void getChat(chatId)
      .then((chat) => {
        if (!chat || storeUserRef.current !== userAtStart) return;
        const stub = sessionFromServer(chat, null, defaultTitle(kindFromServer(chat.kind), liveRef.current.t));
        setSessions((prev) => (prev.some((s) => s.id.toLowerCase() === lower) ? prev : [...prev, stub]));
        activate(stub);
      })
      .catch((e: unknown) => console.warn('[PhoneNotification] could not open the chat', { chatId, error: String(e) }));
  };
  useEffect(() => {
    setPhoneNotificationHandler((target) => {
      if (target.type === 'admin_payment') {
        window.location.hash = '#/admin/payments';
        return;
      }
      if (target.taskId?.startsWith('pod:')) {
        setPodTarget(target.taskId);
        setSidebarOpen(true);
        return;
      }
      if (target.chatId) openChatFromNotificationRef.current(target.chatId);
    });
    return () => setPhoneNotificationHandler(null);
  }, []);

  // MOBILE_DRAWER: the sidebar is a drawer on phones, so it can be pulled out from the left edge and
  // pushed back with a swipe. The hook writes the transform straight to the DOM while dragging.
  useDrawerSwipe({
    enabled: isMobile,
    open: sidebarOpen,
    onOpen: () => setSidebarOpen(true),
    onClose: () => setSidebarOpen(false),
    panelRef: sidebarPanelRef,
    backdropRef: sidebarBackdropRef,
    pushRefs: [mainRef, mobileMenuBtnRef],
  });

  // MOBILE_KEYBOARD: keeps the composer above the on-screen keyboard where the viewport meta hint is
  // not supported (Safari), and drops the focus state when the keyboard is dismissed with the Android
  // back button — that path leaves the textarea focused and never fires a blur, which used to leave
  // the start screen stuck in its focused layout.
  useKeyboardInset({
    enabled: isMobile,
    onKeyboardClosed: () => setComposerFocused(false),
  });
  // KEYBOARD_RESTORE: клавиатура возвращается сама после шторки уведомлений.
  useKeyboardRestore(isMobile);

  // MOBILE_BACK: в приложении системная «назад» по умолчанию закрывала его целиком — даже с
  // открытым меню, настройками или тарифами. Сначала закрываем верхний слой и только с главного
  // экрана сворачиваем приложение, как принято на Android. Подписка одна: актуальные состояния
  // читаем из ref, чтобы не перерегистрировать слушатель на каждое изменение.
  const backLayersRef = useRef({ sidebarOpen, settingsOpen, supportOpen, upgradeOpen });
  backLayersRef.current = { sidebarOpen, settingsOpen, supportOpen, upgradeOpen };

  useEffect(() => {
    if (!isMobileApp()) return;
    let disposed = false;
    let handle: { remove: () => Promise<void> } | null = null;
    void listenForAppBack(() => {
      if (closeTopSheet()) return;
      const layers = backLayersRef.current;
      if (layers.sidebarOpen) {
        setSidebarOpen(false);
        return;
      }
      if (layers.settingsOpen) {
        setSettingsOpen(false);
        return;
      }
      if (layers.supportOpen) {
        setSupportOpen(false);
        return;
      }
      if (layers.upgradeOpen) {
        setUpgradeOpen(false);
        return;
      }
      void minimizeApp();
    }).then((registered) => {
      if (!registered) return;
      if (disposed) void registered.remove();
      else handle = registered;
    });
    return () => {
      disposed = true;
      if (handle) void handle.remove();
    };
  }, []);

  // MOBILE_KEYBOARD: открытие ящика со списком чатов должно гасить экранную клавиатуру. Тап по
  // кнопке-гамбургеру не снимает фокус с контрола ввода, поэтому клавиатура висела поверх списка.
  // Снимаем фокус с активного поля, если оно не внутри самого ящика (поле поиска в ящике — можно).
  useEffect(() => {
    if (!isMobile || !sidebarOpen) return;
    const active = document.activeElement;
    if (active instanceof HTMLElement && !active.closest('.sidebar')) {
      active.blur();
    }
  }, [isMobile, sidebarOpen]);

  // ADMIN_HOOKS_ORDER: возвраты для админки обязаны стоять ПОСЛЕ самого последнего хука этого
  // компонента. Раньше они были выше useEffect'а инкогнито, и переход на `#/admin` (без F5)
  // рендерил App с на один хук меньше — React падал с #300 «Rendered fewer hooks than expected».
  // Правило на будущее: любой новый хук добавляй ВЫШЕ этого блока, а не после возврата чата.
  //
  // ADMIN_PANEL: добавлено 2026-09-19 — render the admin page as a full-screen view.
  // ADMIN_PANEL_FIX: добавлено 2026-09-23 — сначала отдаём явный исход для «профиль неизвестен»
  // и «нет прав», и только потом саму панель.
  if (adminView) {
    return adminView;
  }

  // SHARE_PUBLIC: публичная страница чата. Стоит рядом с правовыми документами — тоже доступна гостю
  // и тоже рендерится вне основного приложения.
  if (sharedToken) {
    const backToApp = () => { window.location.hash = ''; };
    return (
      <ErrorBoundary backLabel={t('common.back')} onBack={backToApp}>
        <SharedChatPage token={sharedToken} onOpenApp={backToApp} />
      </ErrorBoundary>
    );
  }

  // LEGAL_DOCS: добавлено 2026-09-25 — публичные правовые документы (политика обработки ПДн,
  // оферта, политика возврата). Как и экраны админки, стоят ПОСЛЕ последнего хука (ADMIN_HOOKS_ORDER).
  if (legalDoc) {
    const backToChat = () => { window.location.hash = ''; };
    return (
      <ErrorBoundary backLabel={t('common.back')} onBack={backToChat}>
        <LegalPage doc={legalDoc} onBack={backToChat} />
      </ErrorBoundary>
    );
  }

  // ADMIN_ERROR_BOUNDARY: добавлено 2026-09-23 — на самой панели рендер отделён от приложения,
  // поэтому любая ошибка внутри даёт читаемый экран с выходом, а не пустой чёрный фон.
  if (isAdminRoute && user?.isAdmin) {
    return (
      <ErrorBoundary backLabel={t('admin.backToChat')} onBack={() => { window.location.hash = ''; }}>
        <AdminPanel
          key={`${userId}:${route === '#/admin/payments'}`}
          initialTab={route === '#/admin/payments' ? 'payments' : 'users'}
          onBack={() => { window.location.hash = ''; }}
          onToast={showToast}
        />
      </ErrorBoundary>
    );
  }

  // WEB_DEVICE: «Песочница / Мой ПК» — раздел меню моделей (композер на ПК, шапка на телефоне).
  // VISUAL_DESKTOP: в окне `/desktop` выбора «где выполнять» нет вообще — вместо него та же строка
  // меню занята рабочей областью (папкой на ПК), а отправка всё равно всегда идёт на ПК.
  const executionTargetSection = deviceTargetVisible ? (
    visualDesktop ? (
      <WorkspaceSection
        status={device.status}
        projectId={deviceProjectId}
        onProjectChange={changeDeviceProject}
        onAddWorkspace={handleAddWorkspace}
        adding={addingWorkspace}
        disabled={agentRunning}
      />
    ) : (
      <DeviceTargetBar
        target={executionTarget}
        onTargetChange={changeExecutionTarget}
        status={device.status}
        hasKey={device.hasKey}
        projectId={deviceProjectId}
        onProjectChange={changeDeviceProject}
        onOpenSetup={() => {
          setSettingsSection('desktop');
          setSettingsOpen(true);
        }}
        disabled={agentRunning}
      />
    )
  ) : undefined;

  // VISUAL_DESKTOP: компактный чип рабочей области рядом с кнопкой модели в композере — папку видно
  // и можно сменить, не открывая меню моделей. Только окно `/desktop`; в вебе и приложении чипа нет.
  const workspaceChip =
    visualDesktopAgent && deviceTargetVisible ? (
      <WorkspaceChip
        status={device.status}
        projectId={deviceProjectId}
        onProjectChange={changeDeviceProject}
        onAddWorkspace={handleAddWorkspace}
        adding={addingWorkspace}
        disabled={agentRunning}
      />
    ) : undefined;

  // ISLAND_WINDOW: окно-компаньон демона. Рисуем ТОЛЬКО островок (стиль не меняется — тот же
  // ConexyIsland, что раньше висел внутри визуального десктопа), а окно само висит поверх всех
  // приложений по центру сверху и живёт, пока работает демон.
  if (islandWindow) {
    return (
      <div className="island-window-root">
        {token && (
          <ConexyIsland
            standalone
            chatId={islandChatId ?? ''}
            daemon
            phase={islandPhase}
            label={islandLast?.currentAction?.label}
            actionLabel={islandLast?.currentAction?.label ?? null}
            model={islandModelId}
            turnStartedAt={islandPhase !== 'idle' ? islandLast?.createdAt : undefined}
            messages={islandMessages}
            chats={islandChats}
            onOpenChatInIsland={(id) => setIslandChatId(id)}
            onSend={(text) => islandSend(text)}
            onGenerateWidget={async (prompt, current, model) => {
              const spec = await generateIslandWidget(prompt, current, model);
              return spec as WidgetSpec;
            }}
            onNewChat={() => setIslandChatId(null)}
            onStop={() => {
              const ctx = islandChatId ? registry.bySession(islandChatId) : undefined;
              if (ctx?.taskId) void signalrService.stopGeneration(ctx.taskId);
            }}
            onQuit={() => {
              setIslandOn(false);
              islandHostPost({ t: 'quit' });
            }}
            onDaemonChange={(on) => {
              setIslandOn(on);
              if (!on) islandHostPost({ t: 'off' });
            }}
            islandModel={islandKind}
            onIslandModelChange={setIslandKind}
            quota={islandQuota}
            onQuotaUse={() => void refreshUsage()}
            files={islandShelf.map(({ id, name, size, at }) => ({ id, name, size, at }))}
            onRemoveFile={(id) => setIslandShelf((prev) => prev.filter((f) => f.id !== id))}
            onFilesDropped={(list) => {
              const added = list.map((file) => ({
                id: `${Date.now()}-${file.name}-${Math.random().toString(36).slice(2, 8)}`,
                name: file.name,
                size: file.size,
                at: Date.now(),
                file,
              }));
              setIslandShelf((prev) => [...prev, ...added]);
            }}
            onDropPaths={(paths) => {
              // ISLAND_DROP_CDP: десктоп передал пути из Проводника (CDP Runtime.evaluate). Браузер
              // файлы по пути не читает, поэтому кладём имя + путь; содержимое прочитает агент на ПК.
              const added = paths.map((p) => {
                const name = p.split(/[\\/]/).pop() || p;
                return {
                  id: `${Date.now()}-${name}-${Math.random().toString(36).slice(2, 8)}`,
                  name,
                  size: 0,
                  at: Date.now(),
                  file: null,
                  path: p,
                };
              });
              setIslandShelf((prev) => [...prev, ...added]);
            }}
            onSendFiles={() => {
              const paths = islandShelf.filter((f) => f.path).map((f) => f.path!);
              const files = islandShelf.filter((f) => f.file).map((f) => f.file!);
              setIslandShelf([]);
              void islandSendFiles(files, paths);
            }}
          />
        )}
      </div>
    );
  }

  return (
    // WEB_DEVICE: добавлено 2026-10-18 — действия карточек «Ждёт ПК» и вопросов агента в ленте.
    <DeviceTurnContext.Provider value={deviceActions}>
      {/* GLASS_AURA: базовый слой с цветными пятнами под стеклом — без него backdrop-filter на
          однородном фоне не читается. Идёт ДО incognito-aura, чтобы непрозрачная аура инкогнито
          (рисуется позже, тот же z-index) перекрывала его и режим инкогнито не ломался. */}

      {incognitoActive && <div className="incognito-aura" aria-hidden="true" />}
      <ConnectionBanner />
      <div className={`app${isMobile && sidebarOpen ? ' app--drawer-open' : ''}${keyboardOpen ? ' app--keyboard-open' : ''}${isMobile && settingsOpen ? ' app--settings-open' : ''}`}>
      <Sidebar
        podTarget={podTarget}
        clearPodTarget={() => setPodTarget(undefined)}
        podsEnabled={!!user && (user.isAdmin || hasPodsEntitlement(usage?.tier ?? user.tier))}
        onPodsUpgrade={handlePodsUpgrade}
        open={sidebarOpen}
        activeTab={activeTab}
        search={search}
        sessions={visibleSessions}
        activeId={activeId}
        loading={authPending}
        asideRef={sidebarPanelRef}
        onToggle={() => setSidebarOpen((o) => !o)}
        onTabChange={(tab) => guardLeave(() => {
          handleTabChange(tab);
          if (isMobile) setSidebarOpen(false);
        })}
        onNewSession={(kind) => guardLeave(() => {
          handleNewSession(kind);
          if (isMobile) setSidebarOpen(false);
        })}
        onSelectSession={(id, kind) => {
          // UNIFIED_SEARCH: открыть сессию из поиска можно из любой вкладки — сначала переключаем
          // вкладку (с проверкой несохранённых правок), затем открываем сам чат.
          if (id === activeId && (!kind || kind === activeTab)) {
            openSession(id);
            if (isMobile) setSidebarOpen(false);
            return;
          }
          guardLeave(() => {
            if (kind && kind !== activeTab) handleTabChange(kind);
            openSession(id);
            if (isMobile) setSidebarOpen(false);
          });
        }}
        onSearchChange={setSearch}
        onShareSession={handleShareSession}
        onShareAdminSession={handleShareWithAdmin}
        onPinSession={handlePinSession}
        // WORKSPACE_DIRTY: скрытие ОТКРЫТОГО чата закрывает рабочую область — сначала подтверждаем
        // несохранённые правки. Скрытие соседнего чата экран не меняет, его не спрашиваем.
        onHideSession={(id, hidden) =>
          hidden && id === activeId
            ? guardLeave(() => void handleHideSession(id, hidden))
            : void handleHideSession(id, hidden)
        }
        onRenameSession={handleRenameSession}
        onDeleteSession={(id) => (id === activeId ? guardLeave(() => void handleDeleteSession(id)) : void handleDeleteSession(id))}
        user={displayUser}
        onLogin={() => setAuthModal('login')}
        onRegister={() => setAuthModal('register')}
        onLogout={handleLogout}
        onUpgrade={handleUpgrade}
        onOpenAdmin={handleOpenAdmin}
        onOpenSupport={handleOpenSupport}
        onOpenSettings={() => {
          setSettingsSection('general');
          setSettingsOpen(true);
        }}
      />

      {/* MOBILE: добавлено 2026-09-19 — floating hamburger + backdrop for the overlay sidebar. */}
      {isMobile && (
        <button
          ref={mobileMenuBtnRef}
          className="mobile-menu-btn"
          onClick={() => setSidebarOpen(true)}
          aria-label={t('sidebar.menu')}
          type="button"
        >
          <MenuLinesIcon size={24} />
        </button>
      )}
      {isMobile && (
        // MOBILE_DRAWER: mounted even while closed, because the drawer swipe fades it in
        // proportionally to the finger's travel. `pointer-events` is off until it is actually open.
        <div
          ref={sidebarBackdropRef}
          className={`sidebar-backdrop ${sidebarOpen ? 'sidebar-backdrop--on' : ''}`}
          onClick={() => setSidebarOpen(false)}
        />
      )}

      <main className="main" ref={mainRef}>
        <div className={isAgent ? 'main__body main__body--ide' : 'main__body'}>
          <div
            className={`${isAgent && !ideCollapsed && !isMobile ? 'ide-chat' : 'ide-chat--single'} chat-drop-target`}
            style={isAgent && !ideCollapsed && !isMobile ? { flex: `0 0 ${100 - workspaceWidth}%` } : undefined}
            {...dropZone.handlers}
          >
            {/* FILE_DROP: добавлено 2026-09-24 (L11) — подсказка поверх колонки чата. */}
            {dropZone.active && (
              <div className="chat-drop-overlay" aria-hidden="true">
                <span className="chat-drop-overlay__text">{t('sync.dropFiles')}</span>
              </div>
            )}
            {/* Mobile: пустой чат — модель + инкогнито; после первого сообщения — название и новый чат. */}
            {isMobile && (
              <div className={`chat-header${stageEmpty ? ' chat-header--empty' : ' chat-header--active'}`}>
                <div className="chat-header__left">
                  {stageEmpty ? (
                    <ModelPicker
                      model={model}
                      onModelChange={handleModelChange}
                      mode={isAgent ? 'code' : 'chat'}
                      thinking={thinking}
                      onThinkingChange={setThinking}
                      reasoningEffort={reasoningEffort}
                      onReasoningEffortChange={setReasoningEffort}
                      smartSearch={smartSearch}
                      onSmartSearchChange={setSmartSearch}
                      locked={students}
                      coworkLocked={coworkLocked}
                      onCoworkLockedClick={handleUpgrade}
                      orchestra={orchestra}
                      onOrchestraChange={setOrchestra}
                      orchestraAvailable={orchestraAvailable}
                      onUpgradeClick={handleUpgrade}
                      executionTarget={executionTargetSection}
                      // VISUAL_DESKTOP: в окне десктопа метка «ПК» у модели видна всегда.
                      onDevice={executionOnDevice}
                      plain
                    />
                  ) : (
                    <div className="chat-header__title" title={activeSession?.title ?? ''}>
                      {activeSession?.title ?? t('chat.newChat')}
                    </div>
                  )}
                </div>
                <div className="chat-header__actions">
                  {stageEmpty ? (
                    isAgent ? <UsageIndicator usage={usage} /> : incognitoControl
                  ) : (
                    <button
                      type="button"
                      className="chat-actions__btn"
                      onClick={() => guardLeave(() => handleNewSession(activeTab))}
                      title={t('chat.newChat')}
                      aria-label={t('chat.newChat')}
                    >
                      <EditIcon size={18} />
                    </button>
                  )}
                  {chatActions}
                  {/* VISUAL_DESKTOP: возврат в терминал — в шапке, то есть виден без прокрутки. */}
                  {visualDesktop && (
                      <>
                        <DesktopDefaultMenu
                          visualDefault={visualDefault}
                          onChange={(visual) => void handleDesktopDefaultChange(visual)}
                          disabled={!device.status?.online}
                        />
                        <VisualDesktopConsoleButton onToast={showToast} />
                      </>
                    )}
                </div>
              </div>
            )}
            {/* Desktop agent toolbar (the model picker stays in the composer). */}
            {!isMobile && isAgent && (
              <div className="ide-toolbar">
                <button
                  className="icon-btn"
                  onClick={() => setIdeCollapsed((c) => !c)}
                  title={ideCollapsed ? t('workspace.showIde') : t('workspace.hideIde')}
                  aria-label={ideCollapsed ? t('workspace.showIde') : t('workspace.hideIde')}
                >
                  {ideCollapsed ? <PanelRightOpenIcon size={18} /> : <PanelRightCloseIcon size={18} />}
                </button>
                {/* GET_APP: только в ПК-версии — ведёт в настройки → Десктоп со скачиванием и ключами.
                    UI_PREFERENCES: можно скрыть в «Персонализации». */}
                {authenticated && !uiPreferences.hideGetApp && (
                  <button
                    className="get-app-btn"
                    type="button"
                    onClick={() => {
                      setSettingsSection('desktop');
                      setSettingsOpen(true);
                    }}
                    title={t('settings.getAppTitle')}
                  >
                    <span aria-hidden="true">⤓</span> {t('settings.getApp')}
                  </button>
                )}
                {/* SUBSCRIPTION_TIERS: кольцо токенов — по умолчанию включено, скрывается в «Персонализации». */}
                {!uiPreferences.hideUsageRing && <UsageIndicator usage={usage} />}
                {chatActions}
                {/* VISUAL_DESKTOP: возврат в терминал — в шапке, то есть виден без прокрутки. */}
                {visualDesktop && (
                      <>
                        <DesktopDefaultMenu
                          visualDefault={visualDefault}
                          onChange={(visual) => void handleDesktopDefaultChange(visual)}
                          disabled={!device.status?.online}
                        />
                        <VisualDesktopConsoleButton onToast={showToast} />
                      </>
                    )}
              </div>
            )}
            {/* INCOGNITO_CHAT / LOGO_SWEEP / CHAT_ACTIONS: desktop chat header (chat and students —
                the actions must be reachable on desktop too). Holds the compact mark that the
                start-screen logo collapses into, the incognito control and the chat actions. */}
            {!isMobile && !isAgent && (
              <div className="chat-header chat-header--chat">
                <div className="chat-header__left" />
                <div className="chat-header__actions">
                  {incognitoControl}
                  {chatActions}
                  {/* VISUAL_DESKTOP: возврат в терминал — в шапке, то есть виден без прокрутки. */}
                  {visualDesktop && (
                      <>
                        <DesktopDefaultMenu
                          visualDefault={visualDefault}
                          onChange={(visual) => void handleDesktopDefaultChange(visual)}
                          disabled={!device.status?.online}
                        />
                        <VisualDesktopConsoleButton onToast={showToast} />
                      </>
                    )}
                </div>
              </div>
            )}
            <ChatLayout
              // LIMIT_LOCK: пока пул выбран полностью, вместо ленты показываем экран с логотипом.
              empty={stageEmpty || limitLockShown}
              // FOCUS_MODE: mobile only, and never for guests — their hero holds the login and
              // registration buttons, which must not hide the moment the composer is tapped.
              composerFocused={isMobile && stageEmpty && !limitLockShown && composerFocused && !isGuest}
              hero={
                limitLockShown ? (
                  <LimitLockHero />
                ) : isGuest ? (
                  <GuestHero
                    mode={isAgent ? 'agent' : students ? 'students' : 'chat'}
                    onLogin={() => setAuthModal('login')}
                    onRegister={() => setAuthModal('register')}
                  />
                ) : incognitoActive ? (
                  <div className="incognito-hero">
                    <GhostIcon size={54} />
                    <div className="incognito-hero__title">{t('chat.incognitoTitle')}</div>
                    <p className="incognito-hero__text">{t('chat.incognitoHeroText')}</p>
                  </div>
                ) : authPending ? null : (
                  <div className="chat-hero-row">
                    <ConexyLogo size={36} />
                    <span className="chat-hero-greeting">{greeting}</span>
                  </div>
                )
              }
              options={
                chatTab && authenticated && !limitLockShown ? (
                  <ChatOptions
                    mode={model === 'ConexyV1-pro' ? 'ConexyV1-pro' : 'ConexyV1-flash'}
                    search={smartSearch}
                    onMode={handleModelChange}
                    onSearch={() => setSmartSearch((v) => !v)}
                  />
                ) : undefined
              }
              chips={limitLockShown ? [] : quickChips}
              feed={
                limitLockShown ? null : authenticated ? (
                  <ChatFeed
                    isMobile={isMobile}
                    session={activeSession}
                    nickname={displayName ?? null}
                    onRegenerate={handleRegenerate}
                    onBeginEdit={handleBeginEdit}
                    onBranchChange={handleBranchChange}
                    onVersionChange={handleVersionChange}
                    editingId={composerEdit?.id ?? null}
                    onCommandDecision={handleCommandDecision}
                    onNewChat={handleNewChat}
                    onStopComputer={handleStop}
                    onContinue={handleContinue}
                    onOpenFile={handleOpenWorkspaceFile}
                    // STREAM_FOLLOW: agent tabs keep the tail in view (live logs/steps); plain chats
                    // must not drag the view while the answer streams in.
                    followStream={isAgent}
                    loading={activeLoading}
                    loadFailed={activeLoadFailed}
                    onRetryLoad={() => {
                      if (!activeSession) return;
                      setTranscriptLoad(null);
                      loadTranscript(activeSession.id);
                    }}
                  />
                ) : authPending ? (
                  <div className="feed feed--empty">
                    <p className="muted">{t('common.loading')}</p>
                  </div>
                ) : (
                  <div className="feed feed--empty">
                    <div className="hero">
                      <h1 className="hero__title">{t('hero.title')}</h1>
                      <p className="hero__subtitle">{t('hero.subtitle')}</p>
                    </div>
                  </div>
                )
              }
              composer={
                <>
                  {/* COMMAND_CONFIRM: добавлено 2026-09-20 — while auto-approve is on, agent
                      commands run without asking; this is the single switch-off point. */}
                  {activeAllowAll && (
                    <div className="agent-autoapprove">
                      <span className="agent-autoapprove__text">{t('cmdConfirm.allowAllActive')}</span>
                      <button
                        className="agent-autoapprove__off"
                        onClick={() => void handleDisableAllowAll()}
                        type="button"
                      >
                        {t('cmdConfirm.disableAllowAll')}
                      </button>
                    </div>
                  )}
                  {/* LIMIT_LOCK: плашка о том, что лимит выбран, и когда он вернётся. */}
                  {limitLockShown && (
                    <LimitNotice
                      pool={currentPool?.key ?? null}
                      resetsAt={(serverLocked ? limitExceeded?.resetsAt : '') || currentPool?.resetsAt || ''}
                      planRequired={limitExceeded?.limit === 'cowork_plan'}
                      // SERVER_BUSY: «сервер занят» говорим только когда экран держится отказом 429, а
                      // не подтверждённым расходом: собственный лимит должен называться своим именем.
                      serverBusy={serverLocked && !limitReached}
                      onUpgrade={handleUpgrade}
                    />
                  )}
                  {/* QUESTION_DOCK: вопросы агента — внизу над композером, как у Claude. */}
                  <DeviceQuestionDock messages={activeSession?.messages ?? []} />
                  <InputBar
                    model={model}
                    onModelChange={handleModelChange}
                    mode={mode}
                    thinking={thinking}
                    onThinkingChange={setThinking}
                    reasoningEffort={reasoningEffort}
                    onReasoningEffortChange={setReasoningEffort}
                    smartSearch={smartSearch}
                    onSmartSearchChange={setSmartSearch}
                    locked={students}
                    coworkLocked={coworkLocked}
                    onCoworkLockedClick={handleUpgrade}
                    orchestra={orchestra}
                    onOrchestraChange={setOrchestra}
                    orchestraAvailable={orchestraAvailable}
                    onUpgradeClick={handleUpgrade}
                    disabled={!authenticated || activeLoading || limitLockShown}
                    isGenerating={agentRunning}
                    onStop={handleStop}
                    // LIVE_VOICE_DISABLED: закомментировано временно, см. 2026-09-17
                    // onOpenLive={() => setIsLiveOpen(true)}
                    onSend={handleSend}
                    executionTarget={executionTargetSection}
                    executionOnDevice={executionOnDevice}
                    // VISUAL_DESKTOP: только окно десктопа показывает чип рабочей области.
                    workspaceChip={workspaceChip}
                    visualDesktop={visualDesktopAgent}
                    accessChip={
                      <AccessModeChip
                        fullControl={fullControl}
                        onChange={(full) => void handleAccessModeChange(full)}
                        disabled={!device.status?.online}
                      />
                    }
                    externalFiles={droppedFiles}
                    editTarget={composerEdit}
                    onSubmitEdit={handleSubmitEdit}
                    onCancelEdit={handleCancelEdit}
                    onComposerFocus={() => setComposerFocused(true)}
                    onComposerBlur={() => setComposerFocused(false)}
                    showMobileModel={!stageEmpty}
                    resetKey={activeId ?? 'new-chat'}
                  />
                </>
              }
            />
          </div>

          {isAgent && !isMobile && !ideCollapsed && (
            <>
              <div className="ide-divider" onMouseDown={handleDividerMouseDown} />
              <WorkspacePanel
                sessionId={activeSession?.id ?? activeId ?? undefined}
                onEnsureWorkspace={ensureAgentWorkspace}
                running={agentRunning}
                fileCreatedEvent={fileCreatedEvent}
                openFileRequest={openFileRequest}
                fileRefreshToken={fileRefreshToken}
                agentFileChange={agentFileChange}
                todos={latestTodos}
                onCursorChange={setCursorInfo}
                style={{ flex: `0 0 ${workspaceWidth}%` }}
                onDirtyChange={setWorkspaceDirty}
                gitAuthorName={user?.displayName}
                gitAuthorEmail={user?.email}
              />
            </>
          )}
        </div>
        {/* STATUS_BAR_AGENT_ONLY: строка «Завершено/Подключено» нужна только агентским режимам
            (Coder и Cowork); в обычном чате, Pro и Учениках она не показывается. */}
        {isAgent && <StatusBar agentStatus={agentStatus} activity={agentActivity} cursor={cursorInfo} />}
      </main>

      {/* CURSOR_TRAIL: только пустой стартовый экран и только на ПК — компонент сам проверяет
          точный указатель и reduced-motion. Стоит после .main, чтобы волна покрывала весь экран
          (а не только область без сайдбара) и не попадала под backdrop-filter панели. */}
      {/* UI_PREFERENCES: след за курсором — опциональный эффект из «Персонализации»,
          по умолчанию выключен. */}
      {stageEmpty && !isMobile && uiPreferences.cursorTrail && <CursorTrail />}

      {/* UI_EXTRAS: онбординг нового пользователя на пустом стартовом экране. */}
      {stageEmpty && authenticated && !isMobile && (
        <OnboardingChecklist
          onNewChat={() => handleNewSession('chat')}
          onOpenSettings={(section) => {
            setSettingsSection(section);
            setSettingsOpen(true);
          }}
        />
      )}

      {/* PLAN: компактный прогресс плана агентской задачи. */}
      {isAgent && !isMobile && latestTodos.length > 0 && <PlanProgress todos={latestTodos} />}

      {toast && <div className="toast">{toast}</div>}
      {authError && <div className="toast toast--error">{authError}</div>}

      {/* LIVE_VOICE_DISABLED: закомментировано временно, см. 2026-09-17
      {isLiveOpen && (
        <LiveVoiceModal
          onClose={() => setIsLiveOpen(false)}
          onSendMessage={sendLiveMessage}
        />
      )}
      */}

      {/* COMMAND_CONFIRM: добавлено 2026-09-20
          Confirmation is rendered inline in the action feed (CommandConfirmCard), so nothing
          covers the chat while the agent waits for the user's decision. */}

      {/* SUBSCRIPTION_TIERS: добавлено 2026-09-17 */}
      {paymentReturnId && authenticated && (
        <PaymentReturnModal
          key={`${userId}:${paymentReturnId}`}
          paymentId={paymentReturnId}
          requiresReview={paymentReviewId === paymentReturnId}
          onClose={() => { setPaymentReturnId(null); setPaymentReviewId(null); }}
          onOpenHistory={() => {
            setPaymentReturnId(null);
            setPaymentReviewId(null);
            setUpgradeOpen(false);
            setSettingsSection('payments');
            setSettingsOpen(true);
          }}
          onPaid={() => void refreshUsage()}
        />
      )}

      {upgradePresence.mounted && (
        <div className={`ui-presence${upgradePresence.closing ? ' is-closing' : ''}`}>
        <UpgradeModal
          podsEntry={upgradeFromPods}
          limitInfo={limitExceeded}
          busy={paymentBusy}
          usage={usage}
          onReset={handleLimitsReset}
          onClose={() => {
            setUpgradeOpen(false);
            setUpgradeFromPods(false);
            setLimitExceeded(null);
          }}
          key={userId}
          receiptEmail={user?.email}
          onBuy={handleUpgradeBuy}
        />
        </div>
      )}

      {/* EMAIL_AUTH: добавлено 2026-09-19 */}
      {authModal && (
        <AuthModal
          mode={authModal}
          onSubmit={handleAuthSubmit}
          onConfirmCode={confirmEmail}
          onResendCode={resendCode}
          onRequestReset={requestPasswordReset}
          onResetPassword={resetPassword}
          onSwitchMode={() => setAuthModal(authModal === 'login' ? 'register' : 'login')}
          onClose={() => setAuthModal(null)}
        />
      )}

      {/* UI_EXTRAS: библиотека промптов и палитра быстрых действий. */}
      <PromptLibrary open={promptLibOpen} onClose={() => setPromptLibOpen(false)} />
      <QuickActionsPalette
        open={paletteOpen}
        onClose={() => setPaletteOpen(false)}
        actions={quickActions}
      />

      {/* WORKSPACE_DIRTY: добавлено 2026-09-24 — подтверждение ухода из чата с несохранёнными файлами. */}
      {pendingLeave && (
        <ConfirmDialog
          title={t('workspace.unsavedChanges')}
          message={t('sync.leaveChatUnsaved')}
          confirmLabel={t('sync.leaveWithoutSaving')}
          danger
          onConfirm={() => {
            const action = pendingLeave;
            setPendingLeave(null);
            setWorkspaceDirty(false);
            action();
          }}
          onCancel={() => setPendingLeave(null)}
        />
      )}

      {/* SUPPORT: добавлено 2026-09-19 */}
      {supportPresence.mounted && (
        <div className={`ui-presence${supportPresence.closing ? ' is-closing' : ''}`}>
          <SupportChat onClose={() => setSupportOpen(false)} onToast={showToast} />
        </div>
      )}

      {/* SHARE_ADMIN: комментарий и необязательный скриншот перед отправкой чата админу. */}
      {shareAdminSession && (
        <ShareWithAdminDialog
          session={shareAdminSession}
          busy={shareAdminBusy}
          onSubmit={(request) => void submitShareWithAdmin(request)}
          onCancel={() => {
            if (!shareAdminBusy) setShareAdminSession(null);
          }}
        />
      )}

      {/* GOAL: долгоживущая цель чата — раунды запускает сервер. */}
      {goalOpen && <GoalDialog chatId={activeSession?.id ?? null} onClose={() => setGoalOpen(false)} />}


      {/* SETTINGS: добавлено 2026-09-19 */}
      {settingsPresence.mounted && (
        <div className={`ui-presence${settingsPresence.closing ? ' is-closing' : ''}`}>
        <SettingsModal
          theme={theme}
          language={language}
          onThemeChange={handleThemeChange}
          onLanguageChange={handleLanguageChange}
          onClose={() => setSettingsOpen(false)}
          initialSection={settingsSection}
          receiptOwnerId={authenticated ? userId : null}
          usage={usage}
          onLimitsReset={handleLimitsReset}
          onPreferencesSaved={(p: UserPreferences) => setPreferredName(p.name.trim() ? p.name.trim() : null)}
          uiPreferences={uiPreferences}
          onUiPreferencesSaved={setUiPreferences}
          onLogoutAll={() => {
            setSettingsOpen(false);
            void handleLogout();
          }}
          hiddenChats={hiddenSessions}
          onOpenHiddenChat={handleOpenHiddenSession}
          onUnhideChat={(id) => void handleHideSession(id, false)}
          email={user?.email}
          onChangePassword={changePassword}
        />
        </div>
      )}

      {/* WEB_DEVICE: добавлено 2026-10-18 — «ПК не в сети» при отправке хода на ПК.
          VISUAL_DESKTOP: в окне десктопа песочницы нет — там только «в очередь» или «отмена». */}
      {deviceConfirmVisible && devicePendingEvent && (
        <div className="device-confirm-layer" ref={deviceConfirmRef}>
          <CommandConfirmCard events={[devicePendingEvent]} onDecision={handleCommandDecision} />
        </div>
      )}
      {deviceOfflinePrompt && (
        <ConfirmDialog
          title={t('device.offlineTitle')}
          message={t('device.offlineMessage', { name: device.status?.name || t('device.unknownPc') })}
          confirmLabel={t('device.queue')}
          extraAction={
            visualDesktop
              ? undefined
              : { label: t('device.runInSandbox'), onClick: () => resolveDeviceOffline('sandbox') }
          }
          onConfirm={() => resolveDeviceOffline('queue')}
          onCancel={() => resolveDeviceOffline(null)}
        />
      )}

      </div>
    </DeviceTurnContext.Provider>
  );
}
