import { useSyncExternalStore } from 'react';
import http, { type SessionBoundRequest } from '../api/client';
import { userIdFromToken } from '../utils/authToken';
import { getNativePlugin, listenForAppState } from '../utils/mobile';
import {
  CallDedupe,
  DEVICE_OUTCOME_UNKNOWN,
  errorToOutcome,
  normalizeToolOutcome,
  parsePhoneToolCall,
  withTimeout,
  type PhoneToolOutcome,
} from '../utils/phoneTool';
import { HubMethods } from '../types/hubProtocol';
import { signalrService } from './signalrService';

// PHONE_AGENT: мост «серверный агент → нативный плагин PhoneAgent». Контракт — frontend/PHONE_AGENT.md.
//
//   агент (сервер) ──PhoneTool──▶ этот модуль ──execute──▶ PhoneAgentPlugin (Java)
//                ◀─PhoneToolResult──                 ◀──{output,isError}──
//
// Всё здесь — no-op, пока плагина нет (сайт); старый APK может принимать push, но не инструмент виджета.
// Второго SignalR-соединения не создаём: подписываемся на общее в signalrService.

export type PermissionState = 'granted' | 'denied' | 'prompt' | 'unavailable';

// Notification consent is independent of widgets and desktop approvals. Never enumerate
// device permissions or request them on behalf of an agent.
export type PhonePermissions = { notifications?: PermissionState | string };
const WIDGET_TOOL = 'phone_widget_preview';

export interface PhoneInfo {
  widgetProtocol?: number;
  model?: string;
  manufacturer?: string;
  androidVersion?: string;
  sdk?: number | string;
  appVersion?: string;
}

export interface PhoneNotificationTarget {
  type?: string;
  taskId?: string;
  chatId?: string;
  actionId?: string;
}

interface ListenerHandle {
  remove: () => Promise<void> | void;
}

interface PhoneAgentPlugin {
  execute: (options: { tool: string; args: string; callId?: string }) => Promise<{ output: string; isError: boolean }>;
  cancelTool?: (options: { callId: string }) => Promise<{ accepted: boolean }>;
  info: () => Promise<PhoneInfo>;
  permissions: () => Promise<{ permissions: PhonePermissions }>;
  requestPermission: (options: { permission: string }) => Promise<{ state: string }>;
  // SERVER_ORIGIN: адрес сервера зашит в плагине, baseUrl больше не передаётся.
  setAuth: (options: { token: string | null }) => Promise<unknown>;
  /** NATIVE_AGENT_SWITCH: нативная копия выключателя; в старых APK метода нет. */
  setEnabled?: (options: { enabled: boolean }) => Promise<unknown>;
  getPushToken: () => Promise<{ token: string | null }>;
  showNotification: (options: {
    id?: number;
    title: string;
    body: string;
    type?: 'confirm' | 'completed' | 'phone_needed';
    actionId?: string;
    taskId?: string;
    chatId?: string;
    dangerous?: boolean;
  }) => Promise<unknown>;
  cancelNotification: (options: { actionId?: string; taskId?: string }) => Promise<unknown>;
  getLaunchNotification: () => Promise<PhoneNotificationTarget>;
  addListener: (event: string, callback: (data: never) => void) => Promise<ListenerHandle> | ListenerHandle;
}

const PLUGIN_NAME = 'PhoneAgent';
const ENABLED_KEY = 'conexy.phoneAgent.enabled';

/** The owner can take time to review the preview before dismissing it. */
const INTERACTIVE_TOOL_TIMEOUT_MS = 300_000;

function plugin(): PhoneAgentPlugin | null {
  return getNativePlugin<PhoneAgentPlugin>(PLUGIN_NAME);
}

/** True только в нативном Android-приложении, где зарегистрирован плагин PhoneAgent. */
export function isPhoneAgentAvailable(): boolean {
  return plugin() !== null;
}

// ── настройка «Агент телефона» ────────────────────────────────────────────────────────────────

function readEnabled(): boolean {
  try {
    return localStorage.getItem(ENABLED_KEY) !== '0'; // по умолчанию включено
  } catch {
    return true;
  }
}

let enabled = readEnabled();

export function isPhoneAgentEnabled(): boolean {
  return enabled;
}

export function setPhoneAgentEnabled(value: boolean): void {
  enabled = value;
  try {
    localStorage.setItem(ENABLED_KEY, value ? '1' : '0');
  } catch {
    // хранилище может быть недоступно
  }
  syncNativeEnabled();
  if (!value) {
    activeTools.forEach((_, id) => requestNativeCancel(id));
    patchState({ registered: false });
  }
  emit();
  void registerPhone();
}

/** NATIVE_AGENT_SWITCH: плагин сам отказывает в execute, когда агент выключен, — держим флаг в синхроне. */
function syncNativeEnabled(): void {
  const native = plugin();
  if (!native?.setEnabled) return;
  void Promise.resolve(native.setEnabled({ enabled: enabled && snapshot.info?.widgetProtocol === 1 })).catch(() => undefined);
}

/**
 * PHONE_AGENT_MODELS: телефонный агент работает только на Pro и Coder. У Flash нет инструментов
 * (он отвечает сразу, без агентского цикла), а Cowork — про исследования и документы, а не про
 * действия на устройстве. Для остальных моделей `usePhone` даже не отправляем: сервер иначе
 * включил бы агентский цикл и телефонные инструменты для хода, которому они не нужны.
 */
export function phoneAgentSupportsModel(model: string): boolean {
  return model === 'ConexyV1-pro' || model === 'conexy-coder';
}

/** Слать ли `usePhone: true` в запросе задачи для выбранной модели. */
export function shouldUsePhone(model: string): boolean {
  return enabled && snapshot.registered && snapshot.info?.widgetProtocol === 1 && phoneAgentSupportsModel(model)
    && isWidgetForeground();
}

// ── состояние для UI ──────────────────────────────────────────────────────────────────────────

export interface PhoneAgentSnapshot {
  available: boolean;
  enabled: boolean;
  /** Телефон зарегистрирован на сервере (RegisterPhone вернул true на текущем соединении). */
  registered: boolean;
  info: PhoneInfo | null;
  permissions: PhonePermissions;
}

let snapshot: PhoneAgentSnapshot = {
  available: false,
  enabled,
  registered: false,
  info: null,
  permissions: {},
};
const stateListeners = new Set<() => void>();

function patchState(patch: Partial<PhoneAgentSnapshot>): void {
  snapshot = { ...snapshot, ...patch, enabled };
  stateListeners.forEach((l) => l());
}

function emit(): void {
  patchState({});
}

function subscribe(listener: () => void): () => void {
  stateListeners.add(listener);
  return () => stateListeners.delete(listener);
}

function getSnapshot(): PhoneAgentSnapshot {
  return snapshot;
}

export function usePhoneAgentState(): PhoneAgentSnapshot {
  return useSyncExternalStore(subscribe, getSnapshot, getSnapshot);
}

// ── выполнение инструментов ───────────────────────────────────────────────────────────────────

const dedupe = new CallDedupe();
const activeTools = new Map<string, { started: boolean; cancelRequested: boolean }>();
const LATE_TOOL_RESULT_MS = 150_000;

function requestNativeCancel(callId: string): void {
  const active = activeTools.get(callId);
  if (!active || active.cancelRequested) return;
  active.cancelRequested = true;
  const native = plugin();
  if (active.started && native?.cancelTool) {
    // Older APKs ignore or reject the new method. Neither response proves that work was undone.
    void Promise.resolve().then(() => native.cancelTool?.({ callId })).catch(() => undefined);
  }
}

async function sendResult(callId: string, connectionId: string, outcome: PhoneToolOutcome): Promise<boolean> {
  // A fresh SignalR session is not the authenticated connection that received this call.
  for (let attempt = 0; attempt < 3; attempt++) {
    if (signalrService.connectionId !== connectionId) return false;
    try {
      return await signalrService.invokeIfConnected<boolean>(
        HubMethods.PhoneToolResult, callId, outcome.output, outcome.isError,
      );
    } catch {
      await new Promise((resolve) => window.setTimeout(resolve, 750 * (attempt + 1)));
    }
  }
  return false;
}

async function handlePhoneTool(raw: unknown): Promise<void> {
  const call = parsePhoneToolCall(raw);
  const connectionId = signalrService.connectionId;
  if (!call || !connectionId || !dedupe.claim(call.callId)) return;
  const native = plugin();
  // The host may be an older APK. A tool name from a server/model is never itself permission.
  const allowed = () => call.tool === WIDGET_TOOL && enabled && snapshot.info?.widgetProtocol === 1
    && snapshot.registered && !!currentAuth && isWidgetForeground()
    && signalrService.connectionId === connectionId;
  if (!native || !allowed()) {
    await sendResult(call.callId, connectionId, {
      output: 'Этот вызов недоступен. Поддерживается только предпросмотр виджета в открытом приложении.',
      isError: true,
    });
    return;
  }

  const active = { started: false, cancelRequested: false };
  activeTools.set(call.callId, active);
  const execution = Promise.resolve().then(() => {
    if (active.cancelRequested || !allowed()) {
      return { output: 'Вызов отменён до запуска.', isError: true };
    }
    active.started = true;
    return native.execute({ tool: call.tool, args: call.args, callId: call.callId }).then(normalizeToolOutcome);
  }).catch((error: unknown) => {
    // A native/IPC rejection after dispatch doesn't establish that the action never ran.
    return active.started
      ? { output: DEVICE_OUTCOME_UNKNOWN, isError: true }
      : errorToOutcome(error);
  });

  try {
    const timeout = INTERACTIVE_TOOL_TIMEOUT_MS;
    const first = await withTimeout(execution, timeout, call.tool, () => requestNativeCancel(call.callId));
    if (!await sendResult(call.callId, connectionId, first)) return;
    if (first.isError && first.output.startsWith(DEVICE_OUTCOME_UNKNOWN)) {
      const late = await withTimeout(execution, LATE_TOOL_RESULT_MS, call.tool);
      if (!(late.isError && late.output.startsWith(DEVICE_OUTCOME_UNKNOWN)))
        await sendResult(call.callId, connectionId, late);
    }
  } finally {
    activeTools.delete(call.callId);
  }
}

// ── регистрация на сервере ────────────────────────────────────────────────────────────────────

let registerInFlight: Promise<void> | null = null;
let registerAgain = false;

/** RegisterPhone: после каждого (пере)подключения хаба и при смене разрешений. Склеивает частые вызовы. */
export function registerPhone(): Promise<void> {
  if (registerInFlight) {
    registerAgain = true;
    return registerInFlight;
  }
  registerInFlight = (async () => {
    try {
      do {
        registerAgain = false;
        const native = plugin();
        if (!native) return;
        const auth = currentAuth;
        const connectionId = signalrService.connectionId;
        // Never send model/manufacturer/permissions. Old APKs may still provide broad
        // device tools: disable that dispatcher and do not advertise widget capability.
        const info = await native.info().catch(() => null);
        patchState({ info });
        syncNativeEnabled();
        if (!signalrService.isConnected || signalrService.connectionId !== connectionId || currentAuth !== auth) continue;
        const available = !!auth && enabled && info?.widgetProtocol === 1;
        try {
          const ok = await signalrService.invokeIfConnected<boolean>(HubMethods.RegisterPhone,
            available ? '{"widgetProtocol":1}' : '{}');
          patchState({ registered: available && currentAuth === auth && enabled
            && signalrService.connectionId === connectionId && ok === true });
          await reportForeground(true);
        } catch (error) {
          patchState({ registered: false });
          console.warn('[phone] RegisterPhone failed', error);
        }
      } while (registerAgain);
    } finally {
      registerInFlight = null;
    }
  })();
  return registerInFlight;
}

let lastForeground: boolean | null = null;
let foregroundConnectionId: string | null = null;
let foregroundRevision = 0;
function isWidgetForeground(): boolean {
  return appActive && document.visibilityState === 'visible' && !!foregroundConnectionId
    && signalrService.connectionId === foregroundConnectionId;
}

async function reportForeground(force = false): Promise<void> {
  const foreground = document.visibilityState !== 'hidden' && appActive;
  if (!force && foreground === lastForeground) return;
  lastForeground = foreground;
  foregroundConnectionId = null;
  const revision = ++foregroundRevision;
  const connectionId = signalrService.connectionId;
  try {
    await signalrService.invokeIfConnected(HubMethods.SetPhoneForeground, foreground);
    if (revision === foregroundRevision && foreground && connectionId === signalrService.connectionId) {
      foregroundConnectionId = connectionId;
    }
  } catch {
    if (revision === foregroundRevision) lastForeground = null; // не дошло — при следующем подключении отправим заново
  }
}

let appActive = true;

// ── разрешения (для UI) ───────────────────────────────────────────────────────────────────────

export async function refreshPhonePermissions(): Promise<PhonePermissions> {
  const native = plugin();
  if (!native) return {};
  if (snapshot.info?.widgetProtocol !== 1) return {};
  const { permissions: { notifications } } = await native.permissions();
  const permissions = { notifications };
  patchState({ permissions });
  return permissions;
}

export async function requestPhonePermission(permission: string): Promise<string> {
  const native = plugin();
  if (!native || permission !== 'notifications') return 'unavailable';
  try {
    const { state } = await native.requestPermission({ permission });
    return state;
  } finally {
    void refreshPhonePermissions().catch(() => undefined);
    if (permission === 'notifications') wakePushRegistration();
  }
}

export async function sendTestPhoneNotification(title: string, body: string): Promise<boolean> {
  const native = plugin();
  if (!native) return false;
  try {
    await native.showNotification({ id: 9001, title, body, type: 'completed' });
    return true;
  } catch {
    return false;
  }
}

/** Убрать уведомление, когда решение принято в самом приложении (карточка в чате). */
export function cancelPhoneNotification(target: { actionId?: string; taskId?: string }): void {
  const native = plugin();
  if (!native) return;
  void Promise.resolve(native.cancelNotification(target)).catch(() => undefined);
}

// ── авторизация и push-токен ──────────────────────────────────────────────────────────────────

const PUSH_RETRY_DELAYS = [2_000, 8_000, 30_000];
const PUSH_READ_INTERVAL_MS = 60_000;
const PUSH_REGISTER_INTERVAL_MS = 24 * 60 * 60 * 1000;
const PUSH_HTTP_TIMEOUT_MS = 8_000;

let pushToken: string | null = null;
let pushTokenRevision = 0;
let currentAuth: string | null = null;
let registeredPush: { auth: string; token: string; at: number } | null = null;
let lastPushReadAt: number | null = null;
let pushSync: Promise<void> | null = null;
let pushWrite: Promise<unknown> | null = null;
let pushSyncAgain = false;
let pushRetryTimer: number | null = null;
let pushRetryAttempt = 0;

function canSyncPush(): boolean {
  return !!currentAuth && appActive && document.visibilityState !== 'hidden' && navigator.onLine !== false;
}

function stopPushRetries(): void {
  if (pushRetryTimer !== null) window.clearTimeout(pushRetryTimer);
  pushRetryTimer = null;
  pushRetryAttempt = 0;
}

async function reconcilePushToken(native: PhoneAgentPlugin, auth: string, userId: string): Promise<boolean> {
  const now = Date.now();
  if (!pushToken || lastPushReadAt === null || now - lastPushReadAt >= PUSH_READ_INTERVAL_MS) {
    // A native token rotation event may arrive while getPushToken is in flight. Its token wins.
    const revision = pushTokenRevision;
    try {
      const { token } = await native.getPushToken();
      if (revision === pushTokenRevision) {
        if (!token) return false;
        pushToken = token;
        lastPushReadAt = Date.now();
      }
    } catch {
      if (revision === pushTokenRevision) return false;
    }
  }

  if (currentAuth !== auth || !canSyncPush()) return true;
  const token = pushToken;
  if (!token) return false;
  if (registeredPush?.auth === auth && registeredPush.token === token
      && now - registeredPush.at < PUSH_REGISTER_INTERVAL_MS) return true;

  // If 401 recovery or a login switches users, the Axios interceptor must not replay
  // this registration for the other account. Never log the exception (JWT and token).
  const session: SessionBoundRequest = { expectedUserId: userId, timeout: PUSH_HTTP_TIMEOUT_MS };
  try {
    pushWrite = http.post('/mobile/push-token', { token, platform: 'android' }, session);
    await pushWrite;
    if (currentAuth === auth && pushToken === token) registeredPush = { auth, token, at: Date.now() };
    return true;
  } catch {
    return false;
  } finally {
    pushWrite = null;
  }
}

/** Push registration is independent of SignalR and the optional phone-agent switch. */
function wakePushRegistration(resetAttempts = true): void {
  if (resetAttempts) stopPushRetries();
  const native = plugin();
  const auth = currentAuth;
  const userId = userIdFromToken(auth);
  if (!native || !auth || !userId || !canSyncPush()) return;
  if (pushSync) {
    pushSyncAgain = true;
    return;
  }
  pushSync = reconcilePushToken(native, auth, userId).then((success) => {
    pushSync = null;
    if (pushSyncAgain) {
      pushSyncAgain = false;
      wakePushRegistration(false);
      return;
    }
    if (success) {
      pushRetryAttempt = 0;
      return;
    }
    if (!canSyncPush() || currentAuth !== auth) return;
    const delay = PUSH_RETRY_DELAYS[pushRetryAttempt++];
    if (delay === undefined) {
      console.warn('[phone] FCM registration not ready; will retry on next app wake');
      return;
    }
    pushRetryTimer = window.setTimeout(() => {
      pushRetryTimer = null;
      wakePushRegistration(false);
    }, delay);
  });
}

/**
 * Передаёт плагину JWT (кнопки уведомления отвечают серверу сами); null — выход.
 * Вызывать ПОСЛЕ setAuthToken: регистрация push-токена идёт через общий http-клиент.
 */
export function setPhoneAuth(token: string | null): void {
  const native = plugin();
  if (!native) return;
  if (token === null) {
    registeredPush = null;
    pushSyncAgain = false;
    stopPushRetries();
  } else if (token !== currentAuth && userIdFromToken(token) !== userIdFromToken(currentAuth)) {
    // Re-read FCM in case the previous session had been idle during a rotation.
    lastPushReadAt = null;
  }
  if (userIdFromToken(currentAuth) !== userIdFromToken(token)) {
    activeTools.forEach((_, id) => requestNativeCancel(id));
    patchState({ registered: false });
  }
  currentAuth = token;
  void registerPhone();
  void Promise.resolve(native.setAuth({ token })).catch(() => undefined);
  if (token) wakePushRegistration();
}

/** Выход: прекратить регистрацию и снять push-токен, пока JWT ещё действует. */
export async function phoneAgentSignOut(token: string | null): Promise<void> {
  if (!plugin()) return;
  setPhoneAuth(null);
  patchState({ registered: false });
  // Wait only on a POST already on the wire, not on a native lookup that can no longer register.
  await pushWrite?.catch(() => undefined);
  const userId = userIdFromToken(token);
  const oldPushToken = pushToken;
  if (!token || !userId || !oldPushToken || currentAuth) return;
  try {
    const session: SessionBoundRequest = {
      data: { token: oldPushToken },
      headers: { Authorization: `Bearer ${token}` },
      expectedUserId: userId,
      timeout: PUSH_HTTP_TIMEOUT_MS,
    };
    await http.delete('/mobile/push-token', session);
  } catch {
    console.warn('[phone] push-token removal failed');
  }
}

// ── нажатие на уведомление ────────────────────────────────────────────────────────────────────

type OpenHandler = (target: PhoneNotificationTarget) => void;
let openHandler: OpenHandler | null = null;
let pendingOpen: PhoneNotificationTarget | null = null;

function deliverOpen(target: PhoneNotificationTarget | null | undefined): void {
  if (!target || (!target.chatId && target.type !== 'admin_payment' && !target.taskId?.startsWith('pod:'))) return;
  if (openHandler) openHandler(target);
  else pendingOpen = target;
}

/** Регистрирует обработчик тапа по уведомлению; если тап был раньше (холодный старт) — вызывает сразу. */
export function setPhoneNotificationHandler(handler: OpenHandler | null): void {
  openHandler = handler;
  if (handler && pendingOpen) {
    const target = pendingOpen;
    pendingOpen = null;
    handler(target);
  }
}

// ── запуск ────────────────────────────────────────────────────────────────────────────────────

let started = false;

/** Однократная инициализация: подписки на плагин, приложение и общий хаб. На сайте — no-op. */
export function startPhoneAgent(): void {
  if (started) return;
  const native = plugin();
  if (!native) return;
  started = true;
  patchState({ available: true });
  // NATIVE_AGENT_SWITCH: миграция — переносим текущую настройку из localStorage в плагин при каждом старте.
  syncNativeEnabled();

  const listen = (event: string, callback: (data: never) => void) => {
    try {
      void Promise.resolve(native.addListener(event, callback)).catch(() => undefined);
    } catch {
      // старый плагин без этого события — не критично
    }
  };

  signalrService.onPhoneTool((payload) => void handlePhoneTool(payload));
  signalrService.onPhoneToolCancel(requestNativeCancel);
  signalrService.onStateChange((state) => {
    if (state !== 'connected') activeTools.forEach((_, callId) => requestNativeCancel(callId));
  });
  signalrService.onConnected(() => {
    void registerPhone();
    wakePushRegistration();
  });
  signalrService.onStateChange((state) => {
    if (state !== 'connected') {
      lastForeground = null;
      foregroundConnectionId = null;
      ++foregroundRevision;
      if (snapshot.registered) patchState({ registered: false });
    }
  });

  listen('permissionsChanged', ((data: { permissions?: PhonePermissions }) => {
    if (data?.permissions) patchState({ permissions: { notifications: data.permissions.notifications } });
    wakePushRegistration();
  }) as (data: never) => void);

  listen('pushToken', ((data: { token?: string | null }) => {
    if (data?.token) {
      pushToken = data.token;
      pushTokenRevision++;
      lastPushReadAt = Date.now();
      wakePushRegistration();
    }
  }) as (data: never) => void);

  listen('notificationOpened', ((data: PhoneNotificationTarget) => deliverOpen(data)) as (data: never) => void);

  void native.getLaunchNotification().then((target) => deliverOpen(target), () => undefined);

  void listenForAppState((active) => {
    appActive = active;
    void reportForeground();
    if (active) wakePushRegistration();
  });
  document.addEventListener('visibilitychange', () => {
    void reportForeground();
    if (document.visibilityState !== 'hidden') wakePushRegistration();
  });
  window.addEventListener('online', () => wakePushRegistration());
  wakePushRegistration();

  void registerPhone().then(() => refreshPhonePermissions()).catch(() => undefined);
}
