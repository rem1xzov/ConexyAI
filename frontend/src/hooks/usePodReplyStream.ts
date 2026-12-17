import { useEffect, useRef, useState, useSyncExternalStore, type MutableRefObject } from 'react';
import { getAuthToken, recoverFromUnauthorized } from '../api/client';
import type { PodMessage } from '../types/pods';

type WireFrame = { id: string; state: string; answer?: string; append?: string; offset?: number };
type Frame = Pick<PodMessage, 'id' | 'state'> & { answer: string; reset: boolean };
const MAX_PENDING_CHARS = 2_500_000;
const ACTIVE_STATES = ['queued', 'running'];
export const isPodReplyActive = (message: Pick<PodMessage, 'state'>) => ACTIVE_STATES.includes(message.state);

async function getStream(url: string, signal: AbortSignal) {
  const request = (token: string | null) => fetch(url, {
    signal,
    headers: {
      Accept: 'text/event-stream',
      ...(token ? { Authorization: 'Bearer ' + token } : {}),
    },
  });
  const token = getAuthToken();
  const response = await request(token);
  if (response.status !== 401 || !token || signal.aborted) return response;
  const refreshed = await recoverFromUnauthorized(token, 'pods-stream');
  return refreshed && !signal.aborted ? request(refreshed) : response;
}

function readFrame(event: string, id: string): WireFrame | undefined {
  const payload = event.split(/\r?\n/).filter((line) => line.startsWith('data:'))
    .map((line) => line.slice(5).trimStart()).join('\n');
  if (!payload) return;
  try {
    const value = JSON.parse(payload);
    if (value?.id === id && typeof value.state === 'string' && (
      typeof value.answer === 'string' || (typeof value.append === 'string' && Number.isSafeInteger(value.offset))
    ))
      return value;
  } catch {
    // Ignore malformed/unknown events; the conversation snapshot remains authoritative.
  }
}

const subscribeVisibility = (changed: () => void) => {
  document.addEventListener('visibilitychange', changed);
  return () => document.removeEventListener('visibilitychange', changed);
};
const pageIsVisible = () => !document.hidden;

/** Subscribe to one active message. Polls remain the fallback when the stream is unavailable. */
export function usePodReplyStream(
  path: string, thread: string, id?: string,
  isPaintPaused?: () => boolean, resumePaint?: MutableRefObject<(() => void) | undefined>,
): Frame | undefined {
  const paused = useRef(isPaintPaused);
  paused.current = isPaintPaused;
  const key = id ? JSON.stringify([path, thread, id]) : '';
  const visible = useSyncExternalStore(subscribeVisibility, pageIsVisible, () => true);
  const [snapshot, setSnapshot] = useState<{ key: string; frame: Frame }>();
  useEffect(() => {
    if (!id) {
      setSnapshot(undefined);
      return;
    }
    if (!visible) return;
    const controller = new AbortController();
    let deferred: Frame | undefined;
    function flush() {
      if (!deferred || controller.signal.aborted || paused.current?.() || document.hidden) return;
      setSnapshot({ key, frame: deferred });
      deferred = undefined;
    }
    if (resumePaint) resumePaint.current = flush;
    const url = '/api' + path + '/messages/' + encodeURIComponent(id) + '/stream'
      + (thread ? '?' + new URLSearchParams({ thread }) : '');
    let latest: Frame | undefined;
    let retryTimer: number | undefined;
    let reconnectPending = false;
    let reconnectAttempts = 0;
    function retry() {
      if (controller.signal.aborted || !reconnectPending || document.hidden || retryTimer !== undefined) return;
      if (reconnectAttempts >= 3) return;
      const wait = 500 * (2 ** reconnectAttempts++);
      retryTimer = window.setTimeout(() => {
        retryTimer = undefined;
        if (document.hidden || controller.signal.aborted) return;
        reconnectPending = false;
        start();
      }, wait);
    }
    function onVisibility() {
      flush();
      retry();
    }
    document.addEventListener('visibilitychange', onVisibility);
    async function read() {
      const response = await getStream(url, controller.signal);
      if (!response.ok || !response.body || !response.headers.get('content-type')?.includes('text/event-stream')) {
        // Old server/unavailable auth: fall back to polling. A transient reconnect can retry, bounded.
        return response.status >= 500 && Boolean(latest && isPodReplyActive(latest));
      }
      const reader = response.body.getReader();
      const decode = new TextDecoder();
      let pending = '';
      const opened = performance.now();
      let advanced = false;
      try {
        for (;;) {
          const chunk = await reader.read();
          if (controller.signal.aborted) return false;
          pending += decode.decode(chunk.value, { stream: !chunk.done });
          if (pending.length > MAX_PENDING_CHARS) return false;
          for (;;) {
            const boundary = /\r?\n\r?\n/.exec(pending);
            if (!boundary) break;
            const event = readFrame(pending.slice(0, boundary.index), id!);
            pending = pending.slice(boundary.index + boundary[0].length);
            if (!event) continue;
            const full = typeof event.answer === 'string' ? event.answer : undefined;
            const patch = latest && event.offset === latest.answer.length ? event.append : undefined;
            if (full === undefined && patch === undefined) continue;
            const answer = full ?? (latest!.answer + patch!);
            const frame: Frame = {
              id: event.id, state: event.state, answer,
              reset: latest?.reset || (latest !== undefined && !answer.startsWith(latest.answer)),
            };
            advanced ||= !latest || latest.answer !== frame.answer || latest.state !== frame.state;
            latest = frame;
            deferred = frame;
            flush();
            if (!isPodReplyActive(frame)) return false;
          }
          if (chunk.done) {
            // Server intentionally rotates the stream. An accepted active frame makes this
            // a known stream; reset the budget only on real progress or a stable connection.
            if (advanced || performance.now() - opened > 10000) reconnectAttempts = 0;
            return Boolean(latest && isPodReplyActive(latest));
          }
        }
      } finally {
        await reader.cancel().catch(() => undefined);
        reader.releaseLock();
      }
    }
    function start() {
      void read().catch(() => Boolean(latest && isPodReplyActive(latest))).then((shouldReconnect) => {
        reconnectPending = shouldReconnect;
        retry();
      });
    }
    start();
    return () => {
      controller.abort();
      window.clearTimeout(retryTimer);
      document.removeEventListener('visibilitychange', onVisibility);
      if (resumePaint?.current === flush) resumePaint.current = undefined;
    };
  }, [path, thread, id, key, resumePaint, visible]);
  return snapshot?.key === key ? snapshot.frame : undefined;
}

export function mergePodReply(message: PodMessage, frame?: Frame): PodMessage {
  if (!frame || message.id !== frame.id || !isPodReplyActive(message)) return message;
  // A stale poll may arrive after an SSE frame; a stale frame may also arrive after a newer poll.
  // Never regress a cumulative prefix; a terminal conversation snapshot is always authoritative.
  const polled = message.answer ?? '';
  const streamed = frame.answer ?? '';
  const answer = frame.reset || streamed.startsWith(polled) || !isPodReplyActive(frame) ? streamed : polled;
  const state = message.state === 'running' && frame.state === 'queued' ? message.state : frame.state;
  return { ...message, answer, state };
}
