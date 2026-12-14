// WEB_DEVICE: добавлено 2026-10-18 — где выполняются инструменты агента: в серверной песочнице или
// на ПК пользователя (ConexyAI Desktop). Выбор и проект хранятся отдельно для каждого чата.

export type ExecutionTarget = 'sandbox' | 'device';

/** Pseudo chat id for the composer of a chat that has not been created yet. */
export const DRAFT_CHAT_KEY = 'draft';

const TARGET_PREFIX = 'conexy.deviceTarget.';
const PROJECT_PREFIX = 'conexy.deviceProject.';
// FORGET_FOLDER: последняя выбранная папка помнится глобально — новый чат не откатывается к первой
// папке (обычно «Downloads»), если пользователь уже выбрал рабочую область в другом чате.
const LAST_PROJECT_KEY = 'conexy.deviceProject.last';

function read(key: string): string | null {
  try {
    return localStorage.getItem(key);
  } catch {
    return null;
  }
}

function write(key: string, value: string | null) {
  try {
    if (value === null) localStorage.removeItem(key);
    else localStorage.setItem(key, value);
  } catch {
    /* storage unavailable / full — the choice just is not remembered */
  }
}

export function readExecutionTarget(chatId: string | null | undefined): ExecutionTarget | null {
  const value = read(TARGET_PREFIX + (chatId || DRAFT_CHAT_KEY));
  return value === 'device' || value === 'sandbox' ? value : null;
}

export function writeExecutionTarget(chatId: string | null | undefined, target: ExecutionTarget) {
  write(TARGET_PREFIX + (chatId || DRAFT_CHAT_KEY), target);
}

export function readDeviceProject(chatId: string | null | undefined): string | null {
  return read(PROJECT_PREFIX + (chatId || DRAFT_CHAT_KEY)) ?? read(LAST_PROJECT_KEY);
}

export function writeDeviceProject(chatId: string | null | undefined, projectId: string | null) {
  write(PROJECT_PREFIX + (chatId || DRAFT_CHAT_KEY), projectId);
  // FORGET_FOLDER: запоминаем последнюю выбранную папку — её подхватит новый чат.
  if (projectId) write(LAST_PROJECT_KEY, projectId);
}

/**
 * The execution choice for a chat at send time. A brand-new chat inherits what was picked in the
 * draft composer, and that choice is then pinned to the chat's real id.
 */
export function resolveExecutionChoice(chatId: string): { target: ExecutionTarget; projectId: string | null } {
  const own = readExecutionTarget(chatId);
  if (own) return { target: own, projectId: readDeviceProject(chatId) };
  const draft = readExecutionTarget(DRAFT_CHAT_KEY) ?? 'sandbox';
  const draftProject = readDeviceProject(DRAFT_CHAT_KEY);
  writeExecutionTarget(chatId, draft);
  if (draftProject) writeDeviceProject(chatId, draftProject);
  return { target: draft, projectId: draftProject };
}

/**
 * VISUAL_DESKTOP: в окне визуального десктопа агент ВСЕГДА выполняется на ПК пользователя. У старых
 * чатов в хранилище может лежать 'sandbox' — он игнорируется, а рабочая область (проект на ПК) по-
 * прежнему наследуется: у нового чата — из черновика (`resolveExecutionChoice`), у существующего —
 * из его собственного сохранённого выбора.
 */
export function resolveDesktopExecutionChoice(chatId: string): { target: 'device'; projectId: string | null } {
  return { target: 'device', projectId: resolveExecutionChoice(chatId).projectId };
}

/** Counts added/removed lines of a unified diff (headers excluded). */
export function diffStats(diff: string): { added: number; removed: number } {
  let added = 0;
  let removed = 0;
  for (const line of diff.split('\n')) {
    if (line.startsWith('+++') || line.startsWith('---')) continue;
    if (line.startsWith('+')) added++;
    else if (line.startsWith('-')) removed++;
  }
  return { added, removed };
}

// DEVICE_DIFF_LIVE_ONLY: the backend no longer writes full diff bodies into the stored answer (only a
// short system summary with file paths), so there is no text marker that should hide the live
// DeviceDiff card — it renders from the OnDeviceDiff event alone (see DeviceTurnExtras).
