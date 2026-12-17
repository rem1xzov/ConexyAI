import type { PodConversation } from '../types/pods';

export const ACTIVE_POD_REFRESH_MS = 3_000;
export const IDLE_POD_REFRESH_MS = 15_000;

/** Avoid restarting message animations or rebuilding tree state for an unchanged JSON snapshot. */
export function samePodSnapshot(previous: unknown, incoming: unknown): boolean {
  function equal(a: unknown, b: unknown): boolean {
    if (Object.is(a, b)) return true;
    if (a == null || b == null || typeof a !== 'object' || typeof b !== 'object') return false;
    if (Array.isArray(a)) return Array.isArray(b) && a.length === b.length && a.every((v, i) => equal(v, b[i]));
    if (Array.isArray(b)) return false;
    const entries = Object.entries(a);
    const other = b as Record<string, unknown>;
    return entries.length === Object.keys(other).length &&
      entries.every(([key, value]) => Object.prototype.hasOwnProperty.call(other, key) && equal(value, other[key]));
  }
  return equal(previous, incoming);
}

export const samePodConversation = samePodSnapshot;

export function podRefreshDelay(snapshot?: PodConversation, now = Date.now()): number {
  if (!snapshot) return ACTIVE_POD_REFRESH_MS;
  if (snapshot.messages.some((m) => ['queued', 'running', 'live'].includes(m.state))) return ACTIVE_POD_REFRESH_MS;
  // A check scheduled for hours later is not a running turn. Poll faster only
  // near its due time (or while an overdue check has not yet been claimed).
  const dueAt = (next: number, when: string) => {
    const value = Date.parse(when);
    return Number.isFinite(value) ? Math.min(next, value) : next;
  };
  let due = snapshot.githubChecks?.reduce((next, check) => check.status === 'queued'
    ? dueAt(next, check.due) : next, Infinity) ?? Infinity;
  if (!snapshot.pod.backgroundPaused) {
    due = snapshot.schedules.reduce((next, schedule) => schedule.paused ? next : dueAt(next, schedule.next), due);
  }
  return Math.max(ACTIVE_POD_REFRESH_MS, Math.min(IDLE_POD_REFRESH_MS, due - now));
}
