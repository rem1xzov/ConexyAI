import * as signalR from '@microsoft/signalr';
import { recoverFromUnauthorized } from '../api/client';
import http from '../api/client';
import type { AgentCursorPayload, AgentStatusPayload, AgentTeamPayload, BuildProblemsPayload, DeviceDiffPayload, WorkspaceAddResultPayload, DeviceQuestionPayload, FileCreatedPayload, PendingActionPayload, SearchStatusPayload, SignalrCallbacks, StopGenerationResult, SupportMessagePayload, TaskCompletedPayload, TerminalOutputPayload, TodoUpdatePayload, ToolActionEvent } from '../types/signalr';
// HUB_PROTOCOL: wire names come from protocol/hub-events.json via the generated constants.
import { HUB_PATH, HubEvents, HubMethods, type HubMethodName } from '../types/hubProtocol';

// MULTI_TERMINAL: добавлено 2026-10-05 — вывод терминала адресуется конкретному терминалу чата.
const MAIN_TERMINAL = 'main';
function terminalKey(sessionId: string, terminalId: string): string {
  return `${sessionId}\u0000${terminalId || MAIN_TERMINAL}`;
}

export type ConnectionStatus =
  | 'connected'
  | 'connecting'
  | 'reconnecting'
  // SIGNALR_RESILIENCE: добавлено 2026-09-22 — переподключение идёт слишком долго (прокси/бэкенд
  // недоступны). Отдельное состояние, чтобы UI показал это явно, а не только бесконечный спиннер.
  | 'reconnect-failed'
  | 'disconnecting'
  | 'disconnected';

// SIGNALR_RESILIENCE: добавлено 2026-09-22
// Дефолтная политика withAutomaticReconnect делает всего 4 попытки (~42s) и навсегда сдаётся:
// onclose, и дальше клиент молча ждёт события, которые уже не придут. Для долгой задачи агента это
// и давало «вечное думает». Политика ниже не сдаётся никогда, а задержка растёт экспоненциально
// до 30s со случайным разбросом, чтобы не бить в лежащий бэкенд синхронно со всех вкладок.
const RECONNECT_MAX_DELAY_MS = 30_000;
// После этого времени непрерывных неудач UI говорит пользователю обновить страницу.
const RECONNECT_STALLED_AFTER_MS = 60_000;
// SIGNALR_RELIABILITY: добавлено 2026-09-23
// Сколько ждать, пока идущий процесс (пере)соединения сам завершится, прежде чем что-то трогать.
const CONNECT_SETTLE_WAIT_MS = 5_000;
// Бюджет на ПЕРВИЧНОЕ соединение. `withAutomaticReconnect` покрывает только уже установленное
// соединение: если первый `start()` падает (например negotiate отвечает 502, пока бэкенд
// пересоздаётся), клиент раньше молчал навсегда — до ручной перезагрузки страницы.
const INITIAL_CONNECT_DEADLINE_MS = 60_000;

function backoffDelay(attempt: number): number {
  const capped = Math.min(attempt, 5);
  const base = Math.min(1000 * 2 ** capped, RECONNECT_MAX_DELAY_MS);
  return base + Math.floor(Math.random() * 500);
}

/** Human-readable message for the connection logs (thrown values are not always Error instances). */
function describeError(err: unknown): string {
  return err instanceof Error ? err.message : String(err);
}

// SESSION_REVOKED: добавлено 2026-09-24 (M19) — negotiate с отозванным токеном отвечает 401.
// SignalR заворачивает его в FailedToNegotiateWithServerError с текстом "... Status code '401'".
// Повторять подключение тем же токеном бессмысленно — это бесконечный цикл переподключений.
function isUnauthorizedConnectError(err: unknown): boolean {
  if (err instanceof signalR.HttpError) return err.statusCode === 401;
  const message = describeError(err);
  return /status code '401'/i.test(message) || /\bunauthorized\b/i.test(message);
}

// CHAT_OWNERSHIP: добавлено 2026-09-24 — контракт C-6. Хаб бросает HubException со словом
// «forbidden», если id задачи/чата принадлежит другому пользователю.
function isForbiddenHubError(err: unknown): boolean {
  return describeError(err).toLowerCase().includes('forbidden');
}

/** Thrown by {@link SignalrService.joinTask} when the server refused the group for good (C-6). */
export class ForbiddenJoinError extends Error {
  constructor(readonly id: string) {
    super(`Joining task_${id} is forbidden for this account`);
    this.name = 'ForbiddenJoinError';
  }
}

export function isForbiddenJoinError(err: unknown): err is ForbiddenJoinError {
  return err instanceof ForbiddenJoinError;
}

function toStatus(state: signalR.HubConnectionState): ConnectionStatus {
  switch (state) {
    case signalR.HubConnectionState.Connected:
      return 'connected';
    case signalR.HubConnectionState.Connecting:
      return 'connecting';
    case signalR.HubConnectionState.Reconnecting:
      return 'reconnecting';
    case signalR.HubConnectionState.Disconnecting:
      return 'disconnecting';
    default:
      return 'disconnected';
  }
}

/**
 * Sole owner of the raw SignalR connection. UI components never touch
 * @microsoft/signalr directly; they go through this manager.
 */
class SignalrService {
  private connection: signalR.HubConnection | null = null;
  private token: string | null = null;
  private callbacks: SignalrCallbacks = {};
  private terminalOutputHandlers = new Map<string, (data: string) => void>();
  private stateListeners = new Set<(state: ConnectionStatus) => void>();
  // SIGNALR_RESILIENCE: когда началась текущая серия неудачных переподключений (0 — не идёт).
  private reconnectStartedAt = 0;
  private stalledTimer: number | null = null;
  // SIGNALR_RELIABILITY: сколько прямо сейчас идёт вызовов start() (startWithRetry). Пока этот
  // счётчик не ноль, никто другой не имеет права вызывать start() — второй вызов на том же
  // соединении бросает исключение, и вместо восстановления связи получался бы новый разрыв.
  private startInFlight = 0;
  // Groups the client is supposed to belong to. Re-joined after every (re)connect so a
  // stale/restarted connection never silently drops the stream (the connection id changes
  // on reconnect, but SignalR groups are per-connection and must be re-added).
  private joinedTaskIds = new Set<string>();
  // SUPPORT_REJOIN: добавлено 2026-09-24 (M16) — группы тикетов поддержки тоже живут на уровне
  // соединения. Раньше после переподключения их никто не восстанавливал, и ответы саппорта
  // молча переставали приходить.
  private joinedSupportTicketIds = new Set<string>();
  // CHAT_OWNERSHIP: добавлено 2026-09-24 (C-6) — id, в которые сервер отказал навсегда. Повторный
  // JoinTask по ним (сторож, rejoin после reconnect) был бы бесконечным циклом отказов.
  private forbiddenIds = new Set<string>();
  // SUPPORT: добавлено 2026-09-19 — live subscribers for support messages (the support chat
  // opens/closes dynamically, so it subscribes/unsubscribes instead of using the static callbacks).
  private supportHandlers = new Set<(payload: SupportMessagePayload) => void>();
  // SESSION_REVOKED: одна обработка 401 за раз.
  private unauthorizedInFlight = false;
  // PHONE_AGENT: подписчики на инструменты телефона и на каждое (пере)подключение хаба. Живут вне
  // колбэков connect(): их ставит не App, а services/phoneAgent.ts, и disconnect() их не трогает.
  private phoneToolHandlers = new Set<(payload: unknown) => void>();
  private phoneToolCancelHandlers = new Set<(callId: string) => void>();
  private connectedListeners = new Set<() => void>();

  async connect(token: string, callbacks: SignalrCallbacks): Promise<void> {
    this.token = token;
    this.callbacks = callbacks;

    const current = this.connection?.state;
    if (current === signalR.HubConnectionState.Connected) {
      await this.rejoinGroups();
      return;
    }

    // SIGNALR_RELIABILITY: добавлено 2026-09-23 — не трогать соединение, чьё (пере)соединение уже
    // идёт. Раньше здесь безусловно вызывался disconnect() → stop(), и это выбрасывало здоровое
    // переподключение на помойку (клиент потом заново проходил negotiate и получал 502).
    if (
      current === signalR.HubConnectionState.Connecting ||
      current === signalR.HubConnectionState.Reconnecting
    ) {
      const settled = await this.waitForSettled(this.connection!, CONNECT_SETTLE_WAIT_MS);
      if (settled === signalR.HubConnectionState.Connected) {
        await this.rejoinGroups();
        return;
      }
    }

    await this.teardown();

    this.connection = this.build();
    this.registerCallbacks();
    await this.startWithRetry();
  }

  // SESSION_ISOLATION: добавлено 2026-09-24 (H10) — обновление токена того же пользователя не
  // требует переподключения: accessTokenFactory читает this.token при каждом negotiate/reconnect.
  // Раньше каждое обновление токена рвало соединение вместе с подписками на идущий ход.
  setToken(token: string | null): void {
    this.token = token;
  }

  async joinTask(taskId: string): Promise<void> {
    // CHAT_OWNERSHIP: сервер уже отказал — не долбим его снова (C-6).
    if (this.forbiddenIds.has(taskId)) throw new ForbiddenJoinError(taskId);
    this.joinedTaskIds.add(taskId);
    await this.ensureConnected();
    // The (re)connect that ensureConnected waited for may have tried this id already (rejoinGroups).
    if (this.forbiddenIds.has(taskId)) throw new ForbiddenJoinError(taskId);
    console.log('[signalr] joinTask', taskId, 'connId=', this.connection?.connectionId);
    try {
      await this.connection!.invoke(HubMethods.JoinTask, taskId);
    } catch (err) {
      if (isForbiddenHubError(err)) throw this.markForbidden(taskId);
      throw err;
    }
  }

  // TASK_COMPLETION_WATCHDOG: добавлено 2026-09-22 — повторная подписка нужна только если её нет,
  // иначе сторож опрашивал бы хаб каждые несколько секунд без причины.
  async ensureGroup(taskId: string): Promise<void> {
    if (this.forbiddenIds.has(taskId)) throw new ForbiddenJoinError(taskId);
    if (this.joinedTaskIds.has(taskId) && this.connection?.state === signalR.HubConnectionState.Connected) {
      return;
    }
    await this.joinTask(taskId);
  }

  /** True when the server has refused this task/chat id for the current account (C-6). */
  isForbidden(id: string): boolean {
    return this.forbiddenIds.has(id);
  }

  async leaveTask(taskId: string): Promise<void> {
    this.joinedTaskIds.delete(taskId);
    if (!this.connection || this.connection.state !== signalR.HubConnectionState.Connected) return;
    await this.connection.invoke(HubMethods.LeaveTask, taskId);
  }

  // SESSION_ISOLATION: добавлено 2026-09-24 (H10) — выход из аккаунта. Раньше disconnect() оставлял
  // в памяти JWT прошлого пользователя и его группы: следующий вход в том же браузере
  // переподписывался на чужие задачи и ходил в хаб со старым токеном.
  // Состояние чистится ДО await: connect() нового пользователя, вызванный сразу следом (без
  // ожидания), иначе получил бы свой токен и колбэки затёртыми продолжением этого метода.
  async disconnect(): Promise<void> {
    this.token = null;
    this.callbacks = {};
    this.joinedTaskIds.clear();
    this.joinedSupportTicketIds.clear();
    this.forbiddenIds.clear();
    await this.teardown();
  }

  /** Stops the current connection without forgetting who the user is (used by connect()). */
  private async teardown(): Promise<void> {
    // SIGNALR_RELIABILITY: обнуляем ссылку ДО stop(), чтобы никто не увидел полузакрытое
    // соединение как рабочее; stop() же может бросить (например если шёл start()).
    const conn = this.connection;
    this.connection = null;
    if (conn) {
      try {
        await conn.stop();
      } catch (err) {
        console.warn('[signalr] stop() failed', describeError(err));
      }
    }
    this.clearReconnectState();
    this.notifyState('disconnected');
  }

  get state(): signalR.HubConnectionState {
    return this.connection?.state ?? signalR.HubConnectionState.Disconnected;
  }

  /** Subscribe to connection-status changes; fires immediately with the current status. */
  onStateChange(cb: (state: ConnectionStatus) => void): () => void {
    this.stateListeners.add(cb);
    cb(toStatus(this.state));
    return () => {
      this.stateListeners.delete(cb);
    };
  }

  // ---- Interactive terminal (pty) ----

  /** Subscribes to one terminal's output (terminalId "main" also receives the agent's mirrored output). */
  onTerminalOutput(sessionId: string, terminalId: string, handler: (data: string) => void): () => void {
    const key = terminalKey(sessionId, terminalId);
    this.terminalOutputHandlers.set(key, handler);
    return () => {
      if (this.terminalOutputHandlers.get(key) === handler) {
        this.terminalOutputHandlers.delete(key);
      }
    };
  }

  async startTerminal(sessionId: string, terminalId: string): Promise<void> {
    await this.ensureConnected();
    await this.connection!.invoke(HubMethods.StartTerminal, sessionId, terminalId);
  }

  async sendTerminalInput(sessionId: string, terminalId: string, data: string): Promise<void> {
    if (!this.connection) return;
    await this.connection.invoke(HubMethods.SendInput, sessionId, data, terminalId);
  }

  async resizeTerminal(sessionId: string, terminalId: string, cols: number, rows: number): Promise<void> {
    if (!this.connection) return;
    await this.connection.invoke(HubMethods.ResizeTerminal, sessionId, cols, rows, terminalId);
  }

  async stopTerminal(sessionId: string, terminalId: string): Promise<void> {
    if (!this.connection) return;
    await this.connection.invoke(HubMethods.StopTerminal, sessionId, terminalId);
  }

  // STOP_CONFIRM: изменено 2026-09-24 (M17, контракт C-5) — хаб теперь подтверждает остановку.
  /**
   * Cancels an in-flight generation (any model) for the given task id and reports what the server
   * did. An older backend that returns nothing is treated as `stopping`.
   */
  async stopGeneration(taskId: string): Promise<StopGenerationResult> {
    await this.ensureConnected();
    const result = await this.connection!.invoke<string | null>(HubMethods.StopGeneration, taskId);
    return result === 'cancelled' || result === 'not_found' ? result : 'stopping';
  }

  // COMMAND_CONFIRM: расширено 2026-09-20 — подтверждение требуется для любой bash-команды.
  /**
   * Resolves a paused bash command with the user's decision. When `approveAll` is set on an
   * approval, every later command of the same task runs without asking again.
   */
  async confirmAction(actionId: string, approved: boolean, approveAll = false): Promise<boolean> {
    await this.ensureConnected();
    return await this.connection!.invoke<boolean>(HubMethods.ConfirmAction, actionId, approved, approveAll);
  }

  // WEB_DEVICE: добавлено 2026-10-18 — ответ на вопрос агента, работающего на ПК.
  async answerDeviceQuestion(requestId: string, answer: string): Promise<void> {
    await this.ensureConnected();
    await this.connection!.invoke(HubMethods.AnswerDeviceQuestion, requestId, answer);
  }

  /** Turns "allow all commands for this task" on or off while the agent task is running. */
  async setTaskAutoApproval(taskId: string, enabled: boolean): Promise<void> {
    await this.ensureConnected();
    await this.connection!.invoke(HubMethods.SetTaskAutoApproval, taskId, enabled);
  }

  // SUPPORT: добавлено 2026-09-19
  async joinSupportTicket(ticketId: string): Promise<void> {
    // SUPPORT_REJOIN: запоминаем тикет, чтобы rejoinGroups вернул его после переподключения.
    this.joinedSupportTicketIds.add(ticketId);
    await this.ensureConnected();
    await this.connection!.invoke(HubMethods.JoinSupportTicket, ticketId);
  }

  async leaveSupportTicket(ticketId: string): Promise<void> {
    this.joinedSupportTicketIds.delete(ticketId);
    if (!this.connection || this.connection.state !== signalR.HubConnectionState.Connected) return;
    await this.connection.invoke(HubMethods.LeaveSupportTicket, ticketId);
  }

  /** Subscribes to live support messages; returns an unsubscribe function. */
  onSupportMessage(cb: (payload: SupportMessagePayload) => void): () => void {
    this.supportHandlers.add(cb);
    return () => this.supportHandlers.delete(cb);
  }

  private build(): signalR.HubConnection {
    const connection = new signalR.HubConnectionBuilder()
      .withUrl(HUB_PATH, {
        // HUB_TICKET: never put the long-lived account JWT in a WebSocket URL. The ticket is
        // short-lived, hub-only and obtained through the normal Authorization-header HTTP client.
        accessTokenFactory: async () => {
          const { data } = await http.post<{ token: string }>('/auth/hub-ticket');
          return data.token;
        },
      })
      .withAutomaticReconnect({ nextRetryDelayInMilliseconds: (context) => this.nextReconnectDelay(context) })
      // Aligned with the server: it pings every 15s and waits 120s for us. The client's default
      // 30s server timeout was tight enough to declare a healthy connection dead mid-task.
      .withKeepAliveInterval(15_000)
      .withServerTimeout(120_000)
      .build();

    connection.onreconnecting(() => {
      if (this.reconnectStartedAt === 0) {
        this.reconnectStartedAt = Date.now();
      }
      this.notifyState('reconnecting');
      this.scheduleStalledCheck();
    });

    connection.onreconnected(() => {
      this.clearReconnectState();
      this.notifyState('connected');
      void this.rejoinGroups();
      // Let the app reconcile anything that happened while the socket was down.
      this.callbacks.onReconnected?.();
    });

    connection.onclose(() => {
      this.clearReconnectState();
      this.notifyState('disconnected');
    });

    return connection;
  }

  /** Reconnect policy: back off forever, except after a 401 — a revoked token never gets better. */
  private nextReconnectDelay(context: signalR.RetryContext): number | null {
    if (isUnauthorizedConnectError(context.retryReason)) {
      void this.handleUnauthorized();
      return null;
    }
    return backoffDelay(context.previousRetryCount);
  }

  // SESSION_REVOKED: добавлено 2026-09-24 (M19) — 401 на negotiate/reconnect идёт в ту же единую
  // точку, что и 401 REST-запросов: в Development — один тихий dev-токен того же пользователя и
  // новое соединение (группы переподключаются); иначе приложение выходит из аккаунта.
  private async handleUnauthorized(): Promise<void> {
    if (this.unauthorizedInFlight) return;
    this.unauthorizedInFlight = true;
    try {
      const next = await recoverFromUnauthorized(this.token, 'signalr');
      // Signed out meanwhile (disconnect() cleared the token): nothing to reconnect.
      if (next && this.token !== null) {
        this.token = next;
        await this.connect(next, this.callbacks);
      }
    } catch (err) {
      console.warn('[signalr] recovery after 401 failed', describeError(err));
    } finally {
      this.unauthorizedInFlight = false;
    }
  }

  // SIGNALR_RESILIENCE: переподключение может длиться долго (502 от прокси, перезапуск бэкенда).
  // Через минуту непрерывных неудач переводим UI в явное «не удалось восстановить», продолжая
  // попытки в фоне — так пользователь не гадает, завис агент или отвалилась связь.
  private scheduleStalledCheck(): void {
    if (this.stalledTimer !== null) return;
    this.stalledTimer = window.setInterval(() => {
      if (
        this.connection?.state === signalR.HubConnectionState.Reconnecting &&
        this.reconnectStartedAt > 0 &&
        Date.now() - this.reconnectStartedAt >= RECONNECT_STALLED_AFTER_MS
      ) {
        this.notifyState('reconnect-failed');
      }
    }, 5000);
  }

  private clearReconnectState(): void {
    this.reconnectStartedAt = 0;
    if (this.stalledTimer !== null) {
      window.clearInterval(this.stalledTimer);
      this.stalledTimer = null;
    }
  }

  private notifyState(state: ConnectionStatus): void {
    this.stateListeners.forEach((cb) => cb(state));
    if (state === 'connected') this.connectedListeners.forEach((cb) => cb());
  }

  /** PHONE_AGENT: событие `PhoneTool` сервера (вызов инструмента телефона). */
  onPhoneTool(cb: (payload: unknown) => void): () => void {
    this.phoneToolHandlers.add(cb);
    return () => this.phoneToolHandlers.delete(cb);
  }

  onPhoneToolCancel(cb: (callId: string) => void): () => void {
    this.phoneToolCancelHandlers.add(cb);
    return () => this.phoneToolCancelHandlers.delete(cb);
  }

  get connectionId(): string | null {
    return this.connection?.connectionId ?? null;
  }

  /** PHONE_AGENT: вызывается после каждого успешного (пере)подключения хаба (и сразу, если уже подключён). */
  onConnected(cb: () => void): () => void {
    this.connectedListeners.add(cb);
    if (this.connection?.state === signalR.HubConnectionState.Connected) cb();
    return () => this.connectedListeners.delete(cb);
  }

  /** True, когда хаб прямо сейчас подключён. */
  get isConnected(): boolean {
    return this.connection?.state === signalR.HubConnectionState.Connected;
  }

  /** Вызов хаба без попытки поднимать соединение: false/ошибка, если хаб не подключён. */
  async invokeIfConnected<T = unknown>(method: HubMethodName, ...args: unknown[]): Promise<T> {
    if (!this.connection || this.connection.state !== signalR.HubConnectionState.Connected) {
      throw new Error('Hub is not connected');
    }
    return await this.connection.invoke<T>(method, ...args);
  }

  /** Re-adds this (now-current) connection to every previously joined group. */
  private async rejoinGroups(): Promise<void> {
    if (!this.connection || this.connection.state !== signalR.HubConnectionState.Connected) {
      return;
    }
    for (const taskId of [...this.joinedTaskIds]) {
      try {
        console.log('[signalr] rejoinTask', taskId, 'connId=', this.connection.connectionId);
        await this.connection.invoke(HubMethods.JoinTask, taskId);
      } catch (e) {
        // CHAT_OWNERSHIP: отказ по владельцу не лечится повтором — забываем группу (C-6).
        if (isForbiddenHubError(e)) {
          this.markForbidden(taskId);
          continue;
        }
        console.warn('[signalr] failed to rejoin group', taskId, e);
      }
    }
    // SUPPORT_REJOIN: добавлено 2026-09-24 (M16).
    for (const ticketId of [...this.joinedSupportTicketIds]) {
      try {
        await this.connection.invoke(HubMethods.JoinSupportTicket, ticketId);
      } catch (e) {
        if (isForbiddenHubError(e)) this.joinedSupportTicketIds.delete(ticketId);
        console.warn('[signalr] failed to rejoin support ticket', ticketId, describeError(e));
      }
    }
  }

  /** Remembers a refused id, drops it from the rejoin set and tells the app (C-6). */
  private markForbidden(id: string): ForbiddenJoinError {
    this.joinedTaskIds.delete(id);
    if (!this.forbiddenIds.has(id)) {
      this.forbiddenIds.add(id);
      console.warn('[signalr] JoinTask forbidden for this account; not retrying', { id });
      this.callbacks.onJoinForbidden?.(id);
    }
    return new ForbiddenJoinError(id);
  }

  private registerCallbacks(): void {
    if (!this.connection) return;

    // STREAM_SCOPE: добавлено 2026-09-24 (C-1) — последний аргумент каждого события группы — её id.
    this.connection.on(HubEvents.OnContentToken, (delta: string, scopeId?: string) => this.callbacks.onContentToken?.(delta, scopeId));
    this.connection.on(HubEvents.OnThinkingToken, (delta: string, scopeId?: string) => this.callbacks.onThinkingToken?.(delta, scopeId));
    this.connection.on(HubEvents.OnLog, (message: string, scopeId?: string) => this.callbacks.onLog?.(message, scopeId));
    this.connection.on(HubEvents.OnScreenshot, (base64: string, scopeId?: string) => this.callbacks.onScreenshot?.(base64, scopeId));
    this.connection.on(HubEvents.OnAgentStatus, (payload: AgentStatusPayload, scopeId?: string) => this.callbacks.onAgentStatus?.(payload, scopeId));
    // AGENT_CURSOR: где агент действует на экране — карточка агента показывает цвет и точку.
    this.connection.on(HubEvents.AgentCursor, (payload: AgentCursorPayload, scopeId?: string) => this.callbacks.onAgentCursor?.(payload, scopeId));
    this.connection.on(HubEvents.AgentTeam, (payload: AgentTeamPayload, scopeId?: string) => this.callbacks.onAgentTeam?.(payload, scopeId));
    this.connection.on(HubEvents.OnFileCreated, (payload: FileCreatedPayload, scopeId?: string) => this.callbacks.onFileCreated?.(payload, scopeId));
    this.connection.on(HubEvents.ToolAction, (event: ToolActionEvent, scopeId?: string) => this.callbacks.onToolAction?.(event, scopeId));
    this.connection.on(HubEvents.TodoUpdate, (payload: TodoUpdatePayload, scopeId?: string) => this.callbacks.onTodoUpdate?.(payload, scopeId));
    this.connection.on(HubEvents.OnCompleted, (payload: TaskCompletedPayload, scopeId?: string) => this.callbacks.onCompleted?.(payload, scopeId));
    this.connection.on(HubEvents.OnError, (error: string, scopeId?: string) => this.callbacks.onError?.(error, scopeId));
    this.connection.on(HubEvents.OnStopped, (taskId: string, scopeId?: string) => this.callbacks.onStopped?.(taskId, scopeId));
    this.connection.on(HubEvents.SearchStatus, (payload: SearchStatusPayload, scopeId?: string) => this.callbacks.onSearchStatus?.(payload, scopeId));
    this.connection.on(HubEvents.BuildProblems, (payload: BuildProblemsPayload, scopeId?: string) => this.callbacks.onProblems?.(payload, scopeId));
    // DANGEROUS_CMD_CONFIRM: добавлено 2026-09-17
    this.connection.on(HubEvents.OnPendingActionCreated, (payload: PendingActionPayload, scopeId?: string) => this.callbacks.onPendingActionCreated?.(payload, scopeId));
    // WEB_DEVICE: добавлено 2026-10-18
    this.connection.on(HubEvents.OnDeviceQuestion, (payload: DeviceQuestionPayload, scopeId?: string) => this.callbacks.onDeviceQuestion?.(payload, scopeId));
    this.connection.on(HubEvents.OnDeviceDiff, (payload: DeviceDiffPayload, scopeId?: string) => this.callbacks.onDeviceDiff?.(payload, scopeId));
    // VISUAL_DESKTOP: результат добавления рабочей области (успех/отмена/ошибка).
    this.connection.on(HubEvents.OnWorkspaceAddResult, (payload: WorkspaceAddResultPayload) => this.callbacks.onWorkspaceAddResult?.(payload));
    // PHONE_AGENT: инструмент телефона. Разбор и ответ — в services/phoneAgent.ts.
    this.connection.on(HubEvents.PhoneTool, (payload: unknown) => this.phoneToolHandlers.forEach((h) => h(payload)));
    this.connection.on(HubEvents.CancelPhoneTool, (callId: string) => this.phoneToolCancelHandlers.forEach((h) => h(callId)));
    this.connection.on(HubEvents.OnDeviceCallState, (payload) => this.callbacks.onDeviceCallState?.(payload));
    // SUPPORT: добавлено 2026-09-19
    this.connection.on(HubEvents.OnSupportMessageReceived, (payload: SupportMessagePayload) => {
      this.callbacks.onSupportMessageReceived?.(payload);
      this.supportHandlers.forEach((h) => h(payload));
    });
    this.connection.on(HubEvents.TerminalOutput, (payload: TerminalOutputPayload) => {
      this.terminalOutputHandlers.get(terminalKey(payload.sessionId, payload.terminalId ?? 'main'))?.(payload.data);
    });
  }

  private async ensureConnected(): Promise<void> {
    if (!this.connection) {
      this.connection = this.build();
      this.registerCallbacks();
    }
    const conn = this.connection;

    // SIGNALR_RELIABILITY: добавлено 2026-09-23.
    // Раньше здесь стояло `if (state !== Connected) await start()`. Это ГЛАВНАЯ причина, по которой
    // во время переподключения отваливалась вся работа через хаб — включая кнопку «Запустить»:
    // start() на соединении в состоянии Reconnecting бросает
    //   "Cannot start a HubConnection that is not in the 'Disconnected' state."
    // Поэтому и StopGeneration, и JoinTask падали ровно тогда, когда связь как раз
    // восстанавливалась. Теперь: дожидаемся, что идущий процесс сам разрешится, и только по-настоящему
    // разорванное соединение поднимаем вручную.
    const settled = await this.waitForSettled(conn, CONNECT_SETTLE_WAIT_MS);
    if (this.connection !== conn) return; // connect()/disconnect() заменили соединение, пока мы ждали

    if (settled === signalR.HubConnectionState.Connected) return;

    if (settled === signalR.HubConnectionState.Disconnected) {
      // Сюда попадаем, если соединение вообще не поднималось (первый start() ещё не вызван или
      // провалился). Ретрай-цикл живёт в connect(); здесь одна попытка, а ошибка должна дойти до
      // вызывающего, чтобы кнопка показала понятное сообщение, а не молчала.
      try {
        await conn.start();
      } catch (err) {
        if (isUnauthorizedConnectError(err)) void this.handleUnauthorized();
        throw err;
      }
      await this.rejoinGroups();
    }

    if (conn.state !== signalR.HubConnectionState.Connected) {
      this.notifyState(toStatus(conn.state));
      throw new Error('Подключение к серверу восстанавливается — повторите через несколько секунд.');
    }

    this.notifyState('connected');
  }

  /**
   * Waits until the connection leaves the transient Connecting/Reconnecting/Disconnecting states
   * (and until no start() of ours is in flight) and reports the state it settled in. Bounded, so a
   * wedged transport can never block a click handler forever.
   */
  private async waitForSettled(
    conn: signalR.HubConnection,
    timeoutMs: number,
  ): Promise<signalR.HubConnectionState> {
    const transient = [
      signalR.HubConnectionState.Connecting,
      signalR.HubConnectionState.Reconnecting,
      signalR.HubConnectionState.Disconnecting,
    ];
    const deadline = Date.now() + timeoutMs;

    for (;;) {
      if (this.connection !== conn) return conn.state; // replaced while we waited

      const state = conn.state;
      // A retry loop of ours owns start() right now: between attempts the state reads as
      // Disconnected, and acting on that would race the next start().
      const ownedByStartLoop = this.startInFlight > 0 && state === signalR.HubConnectionState.Disconnected;
      if (!transient.includes(state) && !ownedByStartLoop) return state;

      if (Date.now() >= deadline) return conn.state;
      await new Promise((resolve) => window.setTimeout(resolve, 200));
    }
  }

  /**
   * The FIRST connection needs its own retry loop: `withAutomaticReconnect` only covers a connection
   * that was established once, so a failing negotiate (502 while the backend is being redeployed)
   * used to leave the app permanently offline until a manual reload.
   *
   * Never rejects — callers fire this off and rely on the connection-status banner for feedback.
   */
  private async startWithRetry(): Promise<void> {
    const conn = this.connection;
    if (!conn) return;

    this.notifyState('connecting');
    const deadline = Date.now() + INITIAL_CONNECT_DEADLINE_MS;
    let attempt = 0;

    this.startInFlight += 1;
    try {
      for (;;) {
        if (this.connection !== conn) return; // replaced by connect()/disconnect() meanwhile

        try {
          await conn.start();
          this.clearReconnectState();
          this.notifyState('connected');
          console.info('[signalr] connected', { attempt, connectionId: conn.connectionId });
          await this.rejoinGroups();
          return;
        } catch (err) {
          // SESSION_REVOKED: 401 — повтор тем же токеном не поможет; решает единая обработка 401.
          if (isUnauthorizedConnectError(err)) {
            this.notifyState('disconnected');
            void this.handleUnauthorized();
            return;
          }
          attempt += 1;
          console.warn('[signalr] initial connect failed', { attempt, error: describeError(err) });

          if (Date.now() >= deadline) {
            console.error('[signalr] giving up on the initial connect after', attempt, 'attempt(s)');
            this.notifyState('reconnect-failed');
            return;
          }

          if (this.reconnectStartedAt === 0) this.reconnectStartedAt = Date.now();
          this.notifyState('reconnecting');
          this.scheduleStalledCheck();
          await new Promise((resolve) => window.setTimeout(resolve, backoffDelay(attempt)));
        }
      }
    } finally {
      this.startInFlight -= 1;
    }
  }

  // SANDBOX_TERMINAL: добавлено 2026-09-24 — хаб-методы терминала песочницы (контракт C-8:
  // GetTerminalMode / RunSandboxCommand / CancelSandboxCommand) вызываются из services/terminalHub.ts
  // через этот общий вызов, чтобы не расширять сервис под каждый новый метод.
  /** Invokes a hub method once the connection is up and returns its result. */
  async invokeHub<T = unknown>(method: HubMethodName, ...args: unknown[]): Promise<T> {
    await this.ensureConnected();
    return await this.connection!.invoke<T>(method, ...args);
  }
}

export const signalrService = new SignalrService();
