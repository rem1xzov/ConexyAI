import type { ConexyModel } from './api';
import type { BuildProblem, DeviceDiffPayload, DeviceQuestionPayload, TaskStatus, TodoItem, ToolActionEvent } from './signalr';
import type { AgentCursorPayload } from './signalr';

export type MessageStatus = 'streaming' | 'complete' | 'error' | 'stopped';

// BRANCHING / VERSIONS: редактирование и перегенерация хранятся как варианты в самом сообщении.
// Ветки пользователя живут на user-сообщении, версии ответа — на assistant-сообщении.
export interface AssistantVersion {
  id: string;
  content: string;
  createdAt: number;
  // VERSIONS_SNAPSHOT: вариант ответа хранит не только текст. На агентской вкладке ответ рисуется
  // из ленты `blocks`, поэтому без её снимка переключатель версий менял лишь копирование/экспорт,
  // а на экране оставался ответ активного варианта.
  /** Снимок хронологической ленты хода (агентские вкладки) — что было видно в этом варианте. */
  blocks?: TurnBlock[];
  /** Снимок размышлений ответа: аккордеон «Размышления» тоже должен меняться вместе с версией. */
  thinking?: string;
}

export interface UserBranch {
  id: string;
  text: string;
  createdAt: number;
  /** Снимок ответа, который принадлежал этой ветке (чтобы переключение не делало запрос). */
  assistant?: {
    content: string;
    thinking?: string;
    /** VERSIONS_SNAPSHOT: снимок ленты хода — иначе переключение ветки меняло бы только текст. */
    blocks?: TurnBlock[];
    versions?: AssistantVersion[];
    activeVersion?: number;
  };
}

export type ChatSessionKind = 'chat' | 'projects' | 'students';

export interface ChatMessage {
  id: string;
  role: 'user' | 'assistant';
  content: string;
  thinking?: string;
  status: MessageStatus;
  logs?: string[];
  screenshots?: string[];
  error?: string;
  currentAction?: AgentAction | null;
  toolActions?: ToolActionEvent[];
  todos?: TodoItem[];
  problems?: BuildProblem[];
  createdAt: number;
  /** The model that generated this message (used to gate voice features to flash). */
  model?: ConexyModel;
  // ATTACHMENTS_IN_BUBBLE: добавлено 2026-09-21
  /** Files sent with this message. Kept on the message so they render in its bubble and survive
   *  a reload (only a small preview is stored — the original bytes go to the model, not to disk). */
  attachments?: MessageAttachment[];
  // AGENT_TIMELINE: добавлено 2026-09-22
  /** Reasoning segments of the agent run, in order, each with its own start/end so the timeline
   *  shows an honest per-step duration instead of one drifted counter. */
  steps?: AgentStep[];
  // TURN_SCOPE: добавлено 2026-09-24 (H6/H7)
  /** Server task (turn) id of this assistant answer. Every turn gets its own id, so live events,
   *  the watchdog and Stop can target exactly this message — also after a page reload. */
  taskId?: string;
  // INTERLEAVED_STREAM: добавлено 2026-09-24
  /**
   * Chronological feed of an agent turn (see `TurnBlock`). ...
   */
  blocks?: TurnBlock[];
  // ORCHESTRA: команда агентов, работающая над этим ходом (событие AgentTeam). Пусто — обычный
  // одиночный агент; тогда лента рисуется как раньше.
  agents?: TeamAgent[];
  // AGENT_CURSOR: последние действия агентов на экране ПК, по agentId (координируемые курсоры).
  agentCursors?: Record<string, AgentCursorPayload>;
  /** Set while `POST /run` for this answer has not returned yet (the turn has no task id). A message
   *  still carrying it after a reload was never confirmed by the server. */
  awaitingTaskId?: boolean;
  // LOCAL_STORAGE_BUDGET: добавлено 2026-09-24 (M22)
  /** Screenshots are never written to localStorage; this counts the ones dropped from the cache. */
  screenshotsOmitted?: number;
  // WEB_DEVICE: добавлено 2026-10-18 — ход, выполняемый на ПК пользователя.
  /** The turn is queued until the user's PC connects (OnAgentStatus `waiting_device`). */
  waitingDevice?: boolean;
  /** Questions the agent asked from the PC, with the user's answer once given. */
  deviceQuestions?: DeviceQuestion[];
  /** Files the agent changed on the PC (OnDeviceDiff). */
  deviceDiff?: DeviceDiffPayload;
  // BRANCHING: варианты текста пользователя и индекс активной ветки.
  branches?: UserBranch[];
  activeBranch?: number;
  // VERSIONS: варианты ответа ассистента и индекс активной версии.
  versions?: AssistantVersion[];
  activeVersion?: number;
}

// WEB_DEVICE: добавлено 2026-10-18
export interface DeviceQuestion extends DeviceQuestionPayload {
  answer?: string;
}

// AGENT_TIMELINE: добавлено 2026-09-22
/**
 * One reasoning step of an agent run. `afterToolCount` records how many tool actions had already
 * been emitted when the step started, which is what lets the timeline interleave reasoning rows
 * with the tool rows in their true chronological order.
 */
export interface AgentStep {
  id: string;
  stage: string;
  label: string;
  startedAt: number;
  /** Set when the next step (or the end of the run) closes this one; a closed step never ticks. */
  endedAt?: number;
  afterToolCount: number;
  // AGENT_FEED_ZED: добавлено 2026-09-23
  /** Offset into `ChatMessage.thinking` where this step's reasoning text begins. The step's own
   *  reasoning is `thinking.slice(reasoningFrom, reasoningTo)` — that is what the "Размышления"
   *  block expands to, so each step shows the text that was actually produced during it rather
   *  than repeating the backend's generic label. */
  reasoningFrom: number;
  /** End offset; absent while the step is still open (then the slice runs to the end). */
  reasoningTo?: number;
}

// ATTACHMENTS_IN_BUBBLE: добавлено 2026-09-21
export interface MessageAttachment {
  fileName: string;
  contentType: string;
  /** Downscaled data URL for display; absent when the file is not an image. */
  previewUrl?: string;
  /** Original size in bytes, when known. */
  sizeBytes?: number;
  /** Key of the original bytes in attachmentStore (this device only). */
  originalId?: string;
}

export interface AgentAction {
  stage: string;
  label: string;
  file?: string | null;
}

// ORCHESTRA: один агент команды, работающей над ходом.
export interface TeamAgent {
  id: string;
  role: string;
  brief: string;
  scope: string[];
  /** Последний статус агента (из OnAgentStatus), пока ход идёт. */
  status?: string;
}

// INTERLEAVED_STREAM: добавлено 2026-09-24
/**
 * One entry of an agent turn's chronological feed.
 *
 * The agent path has always sent its events in true order, but the client kept them in separate flat
 * fields: every tool call went into `toolActions`, all reasoning text into `thinking` and ALL answer
 * text — including the short lines the model writes between tool calls — into one `content` string.
 * Rendering those three fields meant the answer was glued together at the bottom of the message and
 * the tools piled up above it, out of context.
 *
 * `blocks` keeps the order the events arrived in, so a text block sits exactly where it was written:
 * reasoning → text → tool → text → command → final answer.
 */
export type TurnBlock = TurnThoughtBlock | TurnTextBlock | TurnToolBlock | TurnPlanBlock;

export interface TurnThoughtBlock {
  id: string;
  type: 'thought';
  content: string;
  /** When this reasoning block opened — what the duration below is measured from. */
  startedAt: number;
  /** Filled in when the block is closed; absent while the agent is still thinking in it. */
  durationMs?: number;
  isCollapsed?: boolean;
}

export interface TurnTextBlock {
  id: string;
  type: 'text';
  content: string;
}

export type TurnToolStatus = 'pending_approval' | 'running' | 'success' | 'error' | 'rejected' | 'unconfirmed';

export interface TurnToolBlock {
  id: string;
  type: 'tool';
  /**
   * Correlation key of this invocation. The backend's `ToolActionEvent` carries no tool-call id, so
   * the pair (name, path, command) is what ties a `started` event to its later `completed` one.
   */
  toolCallId: string;
  name: string;
  command: string;
  path: string;
  status: TurnToolStatus;
  output?: string;
  summary?: string;
  /** BASH_DESCRIPTION: человеческое описание шага — над командой в карточке подтверждения. */
  description?: string;
  workingDirectory?: string;
  /** Set for a command that needs the user's decision: the buttons render inside this block. */
  actionId?: string;
  isDangerous?: boolean;
  // ORCHESTRA: чей агент выполнил шаг ("lead" или роль помощника).
  agentId?: string;
  agentRole?: string;
}

export interface TurnPlanBlock {
  id: string;
  type: 'plan';
  items: TodoItem[];
}

export interface ChatSession {
  id: string;
  taskId?: string;
  title: string;
  status: TaskStatus;
  model: ConexyModel;
  kind?: ChatSessionKind;
  messages: ChatMessage[];
  createdAt: number;
  isPinned?: boolean;
  // CHAT_HIDE: скрытый чат есть только в «Настройки → Общие → Скрытые чаты».
  isHidden?: boolean;
  // CHAT_DELETE: добавлено 2026-09-23
  /**
   * True once this chat exists on the server (it was created by a sync, or a turn of it was
   * persisted). Only such chats may be pruned when the server no longer lists them — a local draft
   * that was never sent has no server row at all and must never be swept away.
   */
  remote?: boolean;
  // INCOGNITO_CHAT: добавлено 2026-09-20
  /** Local-only chat: hidden from the sidebar and never written to localStorage. */
  incognito?: boolean;
  // CHAT_OWNERSHIP: добавлено 2026-09-24 (C-2 403 / C-6)
  /** The server said this chat belongs to another account: nothing can be sent or joined here. */
  forbidden?: boolean;
  // LOCAL_STORAGE_BUDGET: добавлено 2026-09-24 (M22)
  /** The messages are not cached on this device (evicted to save space, or never downloaded); the
   *  transcript is loaded from the server when the chat is opened. */
  needsTranscript?: boolean;
  // TRANSCRIPT_REFRESH: добавлено 2026-09-24 (M25)
  /** The server's `lastActivityAt` / `messageCount` as of the last sync. A different value later
   *  means the chat was continued somewhere else and its transcript has to be refreshed. */
  serverActivityAt?: string;
  serverMessageCount?: number;
  /** Turns this device started since that sync: such a change on the server is our own. */
  unsyncedTurns?: number;
}
