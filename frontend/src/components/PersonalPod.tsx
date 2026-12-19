import { StatusLane } from './motion/StatusLane';
import { useSmoothStream } from '../hooks/useSmoothStream';
import { isPodReplyActive, mergePodReply, usePodReplyStream } from '../hooks/usePodReplyStream';
import { closeStreamingInline } from '../utils/streamText';
import { PodGitHubResult } from './PodGitHubCheck';
import { saveBlobFile } from '../utils/download';
import { memo, useCallback, useEffect, useId, useLayoutEffect, useMemo, useRef, useState } from 'react';
import { useTranslation } from 'react-i18next';
import { isAxiosError } from 'axios';
import PodProjects from './PodProjects';
import http from '../api/client';
import type { PodConversation, PodMessage, ReleasePod } from '../types/pods';
import { usePodDictation } from '../hooks/usePodDictation';
import { useDrawerSwipe } from '../hooks/useDrawerSwipe';
import { podRefreshDelay, samePodConversation } from '../hooks/podConversationRefresh';
import { hasSelectionInside } from '../hooks/nativeTextSelection';
import { useIsMobile } from '../hooks/useMediaQuery';
import { prefersReducedMotion } from '../motion/motionConfig';
import { PodAvatar } from './PodAvatar';
import { Markdown } from './Markdown';
import {
  AlertCircleIcon,
  CalendarIcon,
  CheckSquareIcon,
  ChevronDownIcon,
  ChevronLeftIcon,
  ChevronRightIcon,
  ClockIcon,
  CloseIcon,
  DownloadIcon,
  FileIcon,
  GearIcon,
  GhostIcon,
  GitHubIcon,
  GridIcon,
  LightbulbIcon,
  MenuLinesIcon,
  MicIcon,
  PlugIcon,
  PlusIcon,
  SendIcon,
  StopIcon,
  UserIcon,
} from './Icons';
import { PodControls } from './PodControls';

const NO_CHECKS: NonNullable<PodConversation["githubChecks"]> = [];

interface Props {
  plugins?: boolean;
  focusCheckId?: string;
  pod: ReleasePod;
  back: () => void;
  profile: () => void;
  settings: () => void;
  releases: () => void;
}

function readFile(file: Blob): Promise<string> {
  return new Promise((resolve, reject) => {
    const reader = new FileReader();
    reader.onload = () => resolve(String(reader.result).split(',')[1]);
    reader.onerror = reject;
    reader.readAsDataURL(file);
  });
}

function PodFile({ url, m }: { url: string; m: PodMessage }) {
  const [src, setSrc] = useState('');
  const [failed, setFailed] = useState(false);
  const { t } = useTranslation();
  useEffect(
    () => () => {
      if (src) URL.revokeObjectURL(src);
    },
    [src],
  );
  return (
    <>
      <button
        type="button"
        onClick={async () => {
          try {
            const blob = (await http.get<Blob>(url + '/files/' + m.id, { responseType: 'blob' })).data;
            if (m.mime?.startsWith('audio/')) setSrc(URL.createObjectURL(blob));
            else if (!(await saveBlobFile(blob, m.fileName!)).ok) setFailed(true);
          } catch {
            setFailed(true);
          }
        }}
        className="pod-file"
      >
        <FileIcon size={16} />
        <span>{m.fileName}</span>
        <DownloadIcon size={15} />
      </button>
      {src && <audio controls src={src} />}
      {m.transcript && (
        <details className="pod-transcript">
          <summary>{t('pods.transcript')}</summary>
          <p>{m.transcript}</p>
        </details>
      )}
      {failed && <small role="alert">{t('pods.retry')}</small>}
    </>
  );
}

// Same smoother and Markdown stabilization as the regular chat, without its artifact side effects.
const PodReply = memo(function PodReply({ answer, streaming, pausePaint }: {
  answer: string; streaming: boolean; pausePaint?: () => boolean;
}) {
  const display = useSmoothStream(answer, streaming, pausePaint);
  return <Markdown text={streaming || display !== answer ? closeStreamingInline(display) : display} />;
});

export function PersonalPod({ plugins, focusCheckId, pod, back, profile, settings, releases }: Props) {
  const { t, i18n } = useTranslation();
  const l = (k: string) => t('pods.' + k);
  const kindLabel = (kind: string) =>
    l(
      kind === 'task'
        ? 'kindTask'
        : kind === 'call'
          ? 'kindCall'
          : kind === 'reminder'
            ? 'kindReminder'
            : 'kindChat',
    );
  const url = '/pods/' + pod.id;
  const [view, setView] = useState(plugins ? 'plugins' : 'chat');
  const [fromMenu, setFromMenu] = useState(false);
  const [menuOpen, setMenuOpen] = useState(false);
  const [data, setData] = useState<PodConversation>();
  const [thread, setThread] = useState('');
  const [suggestion, setSuggestion] = useState<{ prompt: string; minutes: number }>();
  const [draft, setDraft] = useState('');
  const [more, setMore] = useState(false);
  const [task, setTask] = useState(false);
  const [error, setError] = useState('');
  const [busy, setBusy] = useState(false);
  const [syncFailed, setSyncFailed] = useState(false);
  const [sendFailed, setSendFailed] = useState(false);
  const [file, setFile] = useState<File>();
  const [showScroll, setShowScroll] = useState(false);
  const list = useRef<HTMLElement>(null);
  const frame = useRef<HTMLDivElement>(null);
  const content = useRef<HTMLDivElement>(null);
  const drawer = useRef<HTMLElement>(null);
  const backdrop = useRef<HTMLDivElement>(null);
  const menuButton = useRef<HTMLButtonElement>(null);
  const menuClose = useRef<HTMLButtonElement>(null);
  const menuHadFocus = useRef(false);
  const drawerId = useId();
  const isMobile = useIsMobile();
  const chat = view === 'chat';
  useDrawerSwipe({
    enabled: chat && isMobile,
    open: menuOpen,
    onOpen: () => setMenuOpen(true),
    onClose: () => setMenuOpen(false),
    scopeRef: frame,
    panelRef: drawer,
    backdropRef: backdrop,
    pushRefs: [content],
  });
  useLayoutEffect(() => {
    if (content.current) content.current.inert = menuOpen;
    if (drawer.current) drawer.current.inert = !menuOpen;
    if (menuOpen) {
      menuHadFocus.current = true;
      menuClose.current?.focus({ preventScroll: true });
    } else if (menuHadFocus.current) {
      menuHadFocus.current = false;
      if (chat) menuButton.current?.focus({ preventScroll: true });
    }
  }, [menuOpen, chat]);
  const composer = useRef<HTMLTextAreaElement>(null);
  const moreButton = useRef<HTMLButtonElement>(null);
  const toolsId = useId();
  const upload = useRef<HTMLInputElement>(null);
  const abort = useRef<AbortController>();
  const serial = useRef(0);
  const request = useRef(crypto.randomUUID());
  const nearEnd = useRef(true);
  const firstScroll = useRef(true);
  const animatedFollowUntil = useRef(0);
  // The text selection range and native copy menu belong to the browser. Refreshes can
  // finish under a hold, but neither a replacement nor automatic scrolling may disturb it.
  const scope = url + ':' + thread;
  const liveScope = useRef(scope);
  liveScope.current = scope;
  const feedTouch = useRef(false);
  const resumeStreamPaint = useRef<(() => void)>();
  const resumePoll = useRef<((delay: number) => void)>();
  const missedPoll = useRef(false);
  const activeLoad = useRef<{ scope: string; abort: AbortController; work: Promise<void> }>();
  const deferredLoad = useRef<{ scope: string; data?: PodConversation }>();
  const snapshot = useRef<{ scope: string; data: PodConversation }>();
  const arrivals = useRef<{ turns: Set<string>; replies: Set<string> }>({ turns: new Set(), replies: new Set() });

  const isFeedInteractionActive = useCallback(() => feedTouch.current || hasSelectionInside(list.current), []);
  const pauseReplyPaint = useCallback(() => document.hidden || isFeedInteractionActive(), [isFeedInteractionActive]);

  function applyConversation(next?: PodConversation) {
    if (!next) {
      setSyncFailed(true);
      return;
    }
    const previous = snapshot.current;
    if (previous?.scope !== scope || !samePodConversation(previous.data, next)) {
      arrivals.current = { turns: new Set(), replies: new Set() };
      if (previous?.scope === scope) {
        const seen = new Map(previous.data.messages.map((m) => [m.id, m]));
        for (const m of next.messages) {
          const old = seen.get(m.id);
          if (!old) arrivals.current.turns.add(m.id);
          else if (!old.answer && m.answer) arrivals.current.replies.add(m.id);
        }
      }
      snapshot.current = { scope, data: next };
      setData(next);
    }
    setSyncFailed(false);
  }

  function flushFeedUpdates() {
    if (scope !== liveScope.current || document.hidden || isFeedInteractionActive()) return;
    const pending = deferredLoad.current;
    deferredLoad.current = undefined;
    if (pending?.scope === scope) applyConversation(pending.data);
    resumeStreamPaint.current?.();
    if (missedPoll.current) resumePoll.current?.(0);
  }

  function load() { return loadConversation(false); }

  async function loadConversation(background: boolean) {
    if (scope !== liveScope.current) return;
    const pending = activeLoad.current;
    if (background && pending?.scope === scope) return pending.work;
    pending?.abort.abort();
    const controller = new AbortController();
    const n = ++serial.current;
    const work = (async () => {
      let next: PodConversation | undefined;
      try {
        const result = await http.get<PodConversation>(url + '/conversation', {
          params: thread ? { thread } : {},
          timeout: 15000,
          signal: controller.signal,
        });
        next = result.data;
      } catch {
        if (controller.signal.aborted) return;
      }
      if (n !== serial.current) return;
      if (document.hidden || isFeedInteractionActive()) deferredLoad.current = { scope, data: next };
      else {
        deferredLoad.current = undefined;
        applyConversation(next);
      }
      // A sent message can start a turn while the timer was waiting on an idle
      // chat: speed up its next check without another immediate network request.
      if (!background && next) resumePoll.current?.(podRefreshDelay(next));
    })();
    activeLoad.current = { scope, abort: controller, work };
    try { await work; }
    finally {
      if (activeLoad.current?.abort === controller) activeLoad.current = undefined;
    }
  }

  useEffect(() => {
    let stopped = false;
    let timer: number | undefined;
    let due = Infinity;
    let polling = false;
    function disarm() {
      window.clearTimeout(timer);
      timer = undefined;
      due = Infinity;
    }
    function schedule(delay: number) {
      disarm();
      if (stopped || document.hidden) return;
      due = performance.now() + delay;
      timer = window.setTimeout(() => {
        timer = undefined;
        due = Infinity;
        void poll();
      }, delay);
    }
    async function poll() {
      if (stopped || document.hidden || polling) return;
      if (isFeedInteractionActive()) {
        missedPoll.current = true;
        return;
      }
      missedPoll.current = false;
      polling = true;
      try { await loadConversation(true); }
      finally { polling = false; }
      if (!stopped) schedule(podRefreshDelay(snapshot.current?.scope === scope ? snapshot.current.data : undefined));
    }
    resumePoll.current = (delay) => {
      if (!polling && performance.now() + delay < due) schedule(delay);
    };
    function visibility() {
      if (document.hidden) disarm();
      else {
        flushFeedUpdates();
        if (!polling) schedule(0);
      }
    }
    document.addEventListener('visibilitychange', visibility);
    void poll();
    return () => {
      stopped = true;
      ++serial.current;
      disarm();
      document.removeEventListener('visibilitychange', visibility);
      resumePoll.current = undefined;
      missedPoll.current = false;
      if (activeLoad.current?.scope === scope) {
        activeLoad.current.abort.abort();
        activeLoad.current = undefined;
      }
      deferredLoad.current = undefined;
    };
  }, [scope]);

  useEffect(() => {
    const el = list.current;
    if (!el) return;
    let releaseTimer: number | undefined;
    function begin() {
      window.clearTimeout(releaseTimer);
      feedTouch.current = true;
      if (performance.now() < animatedFollowUntil.current) {
        // Freeze an in-progress app-initiated follow, not the user's native scroll.
        animatedFollowUntil.current = 0;
        if (el) el.scrollTo({ top: el.scrollTop, behavior: 'instant' });
      }
    }
    function end(event?: TouchEvent) {
      if (event?.touches.length || !feedTouch.current) return;
      window.clearTimeout(releaseTimer);
      // Some mobile engines deliver selectionchange just after touchcancel/end.
      // Keep the native interaction stable until that event can be observed.
      releaseTimer = window.setTimeout(() => {
        feedTouch.current = false;
        flushFeedUpdates();
      }, 100);
    }
    const blur = () => end();
    el.addEventListener('touchstart', begin, { passive: true });
    window.addEventListener('touchend', end, { passive: true });
    window.addEventListener('touchcancel', end, { passive: true });
    window.addEventListener('blur', blur);
    document.addEventListener('selectionchange', flushFeedUpdates);
    flushFeedUpdates();
    return () => {
      window.clearTimeout(releaseTimer);
      feedTouch.current = false;
      el.removeEventListener('touchstart', begin);
      window.removeEventListener('touchend', end);
      window.removeEventListener('touchcancel', end);
      window.removeEventListener('blur', blur);
      document.removeEventListener('selectionchange', flushFeedUpdates);
    };
  }, [scope, view]);
  useEffect(() => {
    if (!thread) return;
    return () => {
      void http.delete(url + '/temporary/' + thread).catch(() => undefined);
    };
  }, [thread]);
  // KEYBOARD: при открытии клавиатуры/изменении высоты окна держим последнее сообщение над композером.
  useEffect(() => {
    if (view !== 'chat' || !list.current) return;
    const el = list.current;
    const observer = new ResizeObserver(() => {
      if (nearEnd.current && !isFeedInteractionActive()) el.scrollTop = el.scrollHeight;
    });
    observer.observe(el);
    return () => observer.disconnect();
  }, [view]);
  const currentMessages = useMemo(() => (data?.messages ?? []).filter((m) =>
    m.kind !== 'call' && !m.callId), [data?.messages]);
  const activeReply = useMemo(() => {
    if (!chat && view !== 'task') return;
    for (let i = currentMessages.length - 1; i >= 0; i--) {
      const m = currentMessages[i];
      if ((m.kind === 'task' || (chat && m.kind === 'chat')) && isPodReplyActive(m)) return m;
    }
  }, [chat, view, currentMessages]);
  const replyFrame = usePodReplyStream(url, thread, activeReply?.id, pauseReplyPaint, resumeStreamPaint);
  const messages = useMemo(() => replyFrame
    ? currentMessages.map((message) => mergePodReply(message, replyFrame)) : currentMessages,
  [currentMessages, replyFrame]);
  const last = messages[messages.length - 1];
  const githubChecks = !thread ? data?.githubChecks ?? NO_CHECKS : NO_CHECKS;
  const turns = useMemo(() => [
    ...messages.filter((m) => chat || m.kind !== 'chat').map((m) => ({ m, created: m.created, check: undefined })),
    ...(chat ? githubChecks.map((check) => ({ check, created: check.created, m: undefined })) : []),
  ].sort((a, b) => Date.parse(a.created) - Date.parse(b.created)), [messages, githubChecks, chat]);
  const focusCheck = useRef<HTMLDivElement>(null);
  const lastFocused = useRef('');
  useEffect(() => {
    if (!focusCheckId || !focusCheck.current || lastFocused.current === focusCheckId || isFeedInteractionActive()) return;
    lastFocused.current = focusCheckId;
    focusCheck.current.focus({ preventScroll: true });
    focusCheck.current.scrollIntoView({ block: 'center' });
  }, [focusCheckId, data]);
  const [cancellingCheck, setCancellingCheck] = useState('');
  async function cancelCheck(id: string) {
    setCancellingCheck(id);
    try { await http.delete(url + '/github-checks/' + encodeURIComponent(id), { timeout: 10000 }); }
    catch (e) { if (!isAxiosError(e) || e.response?.status !== 409) setError('retry'); }
    finally { await load(); setCancellingCheck(''); }
  }
  useEffect(() => {
    if (view !== 'chat' || !list.current || !nearEnd.current || !messages.length || isFeedInteractionActive()) return;
    const el = list.current;
    const id = requestAnimationFrame(() => {
      if (!nearEnd.current || isFeedInteractionActive()) return;
      const target = Math.max(0, el.scrollHeight - el.clientHeight);
      if (Math.abs(el.scrollTop - target) < 1) return;
      const smooth = !firstScroll.current && !prefersReducedMotion();
      if (smooth) animatedFollowUntil.current = performance.now() + 500;
      el.scrollTo({ top: target, behavior: smooth ? 'smooth' : 'auto' });
      firstScroll.current = false;
    });
    return () => cancelAnimationFrame(id);
  }, [
    last?.id,
    last?.answer,
    last?.state,
    last?.finished,
    view,
    messages.length,
    githubChecks.length,
  ]);
  async function attach(f?: File) {
    setError('');
    setFile(undefined);
    if (!f) return;
    if (f.size > 5242880) {
      setError('formats');
      return;
    }
    setFile(f);
  }
  const dictation = usePodDictation({ value: draft, setValue: setDraft });
  useEffect(() => {
    request.current = crypto.randomUUID();
    setSendFailed(false);
  }, [draft, file, task, thread]);
  async function send() {
    if (busy || abort.current || !draft.trim() || dictation.isTranscribing) return;
    const match =
      /^(?:напомни(?: мне)? через|remind me in)\s+(\d+|час|hour)\s*(минут[уы]?|мин|minutes?|час(?:а|ов)?|hours?|день|дня|дней|days?)?[,.: ]+(.+)$/iu.exec(
        draft.trim(),
      );
    if (match && Number(match[1]) !== 0 && !thread && !file && !task) {
      const unit = match[2] ?? match[1];
      const minutes =
        (Number(match[1]) || 1) * (/^(час|hour)/iu.test(unit) ? 60 : /^(д|day)/iu.test(unit) ? 1440 : 1);
      if (minutes > 2628000) {
        setError('retry');
        return;
      }
      setSuggestion({ prompt: match[3], minutes });
      changeView('schedule');
      return;
    }
    dictation.stopForSend();
    setBusy(true);
    setError('');
    setSendFailed(false);
    const controller = new AbortController();
    abort.current = controller;
    try {
      await http.post(
        url + '/messages',
        {
          request: request.current,
          prompt: draft,
          kind: task ? 'task' : 'chat',
          thread: thread || null,
          file: file
            ? { fileName: file.name, contentType: file.type, contentBase64: await readFile(file) }
            : null,
        },
        {
          signal: controller.signal,
        },
      );
      setDraft('');
      setMore(false);
      setFile(undefined);
      setTask(false);
      request.current = crypto.randomUUID();
      nearEnd.current = true;
      await load();
    } catch (e) {
      if (!controller.signal.aborted) {
        const code = isAxiosError(e) ? e.response?.data?.code : undefined;
        if (code === 'pods_github_scope') setError('githubCheck.notBound');
        else if (code === 'pods_github_connection') setError('githubCheck.connect');
        else if (code === 'pods_github_check_active') setError('githubCheck.activeExists');
        else if (code === 'pods_github_check_phrase') setError('githubCheck.invalidPhrase');
        else if (code === 'pods_github_check_mode') setError('githubCheck.invalidMode');
        else if (file && isAxiosError(e) && e.response?.status === 400) setError('formats');
        else setSendFailed(true);
      }
    } finally {
      setBusy(false);
      abort.current = undefined;
    }
  }
  function changeView(next: string) {
    if (next !== 'schedule') setSuggestion(undefined);
    firstScroll.current = true;
    nearEnd.current = true;
    setShowScroll(false);
    setView(next);
    arrivals.current = { turns: new Set(), replies: new Set() };
    setMenuOpen(false);
    setMore(false);
    setError('');
  }
  function openFromMenu(next: string) {
    setFromMenu(true);
    changeView(next);
  }
  function backView() {
    if (!chat && fromMenu) {
      setFromMenu(false);
      changeView('chat');
      setMenuOpen(true);
      return;
    }
    changeView('chat');
  }
  function temporary() {
    dictation.stopForSend();
    ++serial.current;
    setFromMenu(false);
    setData(undefined);
    setSyncFailed(false);
    setDraft('');
    setFile(undefined);
    setTask(false);
    setThread(thread ? '' : crypto.randomUUID());
    changeView('chat');
  }
  function startTask() {
    setFromMenu(false);
    setTask(true);
    changeView('chat');
    window.setTimeout(() => composer.current?.focus(), 80);
  }
  function pickSuggestion(text: string, asTask = false) {
    setFromMenu(false);
    setDraft(text);
    setTask(asTask);
    changeView('chat');
    window.setTimeout(() => composer.current?.focus(), 80);
  }
  async function retryMessage(m: PodMessage) {
    if (busy || m.state !== 'error' || !['chat', 'task'].includes(m.kind) || m.callId) return;
    setBusy(true);
    setError('');
    try {
      await http.post(url + '/messages/' + m.id + '/retry');
    } catch (e) {
      // A retry already accepted by another client is reflected in the next refresh.
      if (!isAxiosError(e) || e.response?.status !== 409) setError('retry');
    } finally {
      await load();
      setBusy(false);
    }
  }
  const taskMessages = messages.filter((m) => m.kind !== 'chat');
  const activeTasks = taskMessages.some((m) => m.state === 'queued' || m.state === 'running');
  const releasePod = !!pod.repo;
  const suggestions = releasePod
    ? [
        { prompt: l('suggestReleases'), icon: <LightbulbIcon size={17} />, task: false },
        { prompt: l('githubCheck.chatExample'), icon: <CheckSquareIcon size={17} />, task: false },
        { prompt: l('suggestReleaseReminder'), icon: <CalendarIcon size={17} />, task: false },
      ]
    : [
        { prompt: l('suggestPlan'), icon: <CheckSquareIcon size={17} />, task: false },
        { prompt: l('suggestTask'), icon: <ClockIcon size={17} />, task: true },
        { prompt: l('githubCheck.chatExample'), icon: <GitHubIcon size={17} />, task: false },
      ];
  const menu = [
    {
      key: 'task',
      icon: <CheckSquareIcon size={19} />,
      hint: l('tasksMenuHint'),
      run: () => openFromMenu('task'),
    },
    {
      key: 'schedule',
      icon: <CalendarIcon size={19} />,
      hint: l('scheduleMenuHint'),
      run: () => openFromMenu('schedule'),
    },
    {
      key: 'memory',
      icon: <LightbulbIcon size={19} />,
      hint: l('memoryMenuHint'),
      run: () => openFromMenu('memory'),
    },
    {
      key: 'plugins',
      icon: <PlugIcon size={19} />,
      hint: l('connectionsMenuHint'),
      run: () => openFromMenu('plugins'),
    },
  ];
  const extra = [
    {
      key: 'temporary',
      icon: <GhostIcon size={19} />,
      hint: l('temporaryMenuHint'),
      run: temporary,
    },
    {
      key: 'settings',
      icon: <GearIcon size={19} />,
      hint: l('settingsMenuHint'),
      run: settings,
    },
    {
      key: 'profile',
      icon: <UserIcon size={19} />,
      hint: l('profileMenuHint'),
      run: profile,
    },
  ];
  return (
    <div
      ref={frame}
      data-drawer-swipe-scope
      className={'pod-chat-frame' + (chat ? ' pod-chat-frame--conversation' : '') + (menuOpen ? ' pod-chat-frame--drawer-open' : '')}
      onKeyDown={(e) => {
        if (e.key !== 'Escape' || !menuOpen) return;
        e.preventDefault();
        e.stopPropagation();
        setMenuOpen(false);
      }}
    >
      {chat && (
        <>
          <aside
            id={drawerId}
            className="pod-drawer"
            ref={drawer}
            aria-label={l('menu')}
            aria-hidden={!menuOpen}
          >
            <div className="pod-drawer__head">
              <strong>{pod.name}</strong>
              <button
                type="button"
                ref={menuClose}
                className={'pod-round' + (menuOpen ? ' pod-collapse' : '')}
                aria-label={l('close')}
                onClick={() => setMenuOpen(false)}
              >
                <CloseIcon size={20} />
              </button>
            </div>
            <nav className="pod-menu" aria-label={l('menu')}>
              <button type="button" className="pod-menu__item pod-menu__all" onClick={back}>
                <span className="pod-menu__icon">
                  <GridIcon size={19} />
                </span>
                <span className="pod-menu__text">
                  <strong>{l('allPods')}</strong>
                  <small>{l('allPodsHint')}</small>
                </span>
                <span className="pod-menu__chev" aria-hidden="true">
                  <ChevronRightIcon size={17} />
                </span>
              </button>
              {!thread && (
                <div className="pod-menu__group">
                  <span className="pod-menu__label">{l('assistantSection')}</span>
                  {menu.map((item) => (
                    <button type="button" key={item.key} className="pod-menu__item" onClick={item.run}>
                      <span className="pod-menu__icon">{item.icon}</span>
                      <span className="pod-menu__text">
                        <strong>{l(item.key)}</strong>
                        <small>{item.hint}</small>
                      </span>
                      <span className="pod-menu__chev" aria-hidden="true">
                        <ChevronRightIcon size={17} />
                      </span>
                    </button>
                  ))}
                  <button type="button" className="pod-menu__item" onClick={releases}>
                      <span className="pod-menu__icon">
                        <GitHubIcon size={19} />
                      </span>
                      <span className="pod-menu__text">
                        <strong>GitHub · {l('activity')}</strong>
                        <small>{l('activityMenuHint')}</small>
                      </span>
                      <span className="pod-menu__chev" aria-hidden="true">
                        <ChevronRightIcon size={17} />
                      </span>
                    </button>
                </div>
              )}
              <div className="pod-menu__group">
                <span className="pod-menu__label">{l('moreSection')}</span>
                {(thread ? extra.filter((item) => item.key === 'profile') : extra).map((item) => (
                  <button type="button" key={item.key} className="pod-menu__item" onClick={item.run}>
                    <span className="pod-menu__icon">{item.icon}</span>
                    <span className="pod-menu__text">
                      <strong>{l(item.key)}</strong>
                      <small>{item.hint}</small>
                    </span>
                    <span className="pod-menu__chev" aria-hidden="true">
                      <ChevronRightIcon size={17} />
                    </span>
                  </button>
                ))}
              </div>
            </nav>
          </aside>
          <div className="pod-drawer__backdrop" ref={backdrop} aria-hidden="true" onClick={() => setMenuOpen(false)} />
        </>
      )}
      <div className="pod-chat-content" ref={content} aria-hidden={menuOpen || undefined}>
        <header className={chat ? 'pod-head pod-head--chat' : 'pod-head'}>
          <button
            type="button"
            className="pod-round"
            ref={chat ? menuButton : undefined}
            aria-label={l(chat ? 'menu' : 'back')}
            aria-controls={chat ? drawerId : undefined}
            aria-expanded={chat ? menuOpen : undefined}
            onClick={() => chat ? setMenuOpen(true) : backView()}
          >
            {chat ? <MenuLinesIcon size={20} /> : <ChevronLeftIcon size={22} />}
          </button>
          <h2 id="pod-title">
            {chat ? (
              <span className="pod-identity pod-identity--static">
                <PodAvatar value={pod.avatar} size={30} idle />
                <span className="pod-identity__text">
                  <span className="pod-name">{pod.name}</span>
                </span>
              </span>
            ) : (
              l(view)
            )}
          </h2>
          {chat && !thread ? (
            <button
              type="button"
              className="pod-round pod-task-jump"
              aria-label={l('task')}
              title={l('task')}
              onClick={() => {
                setFromMenu(false);
                changeView('task');
              }}
            >
              <CheckSquareIcon size={19} />
              {activeTasks && <span className="pod-task-jump__active" aria-hidden="true" />}
            </button>
          ) : <span aria-hidden="true" />}
        </header>
        {syncFailed && (
          <div className="pod-alert" role="status">
            <AlertCircleIcon size={17} />
            <span>{l(data ? 'syncPaused' : 'syncUnavailable')}</span>
            <button type="button" className="pod-link" onClick={() => void load()}>
              {l('retryShort')}
            </button>
          </div>
        )}
        {error && (
          <div className="pod-alert" role="alert">
            <AlertCircleIcon size={17} />
            <span>{l(error)}</span>
            <button
              type="button"
              className="pod-link"
              onClick={() => {
                setError('');
                if (error === 'githubCheck.notBound' || error === 'githubCheck.connect') releases();
                else void load();
              }}
            >
              {l(error === 'githubCheck.notBound' || error === 'githubCheck.connect' ? 'githubCheck.openSettings' : 'retryShort')}
            </button>
          </div>
        )}
        {thread && (
          <div className="pod-banner pod-banner--temp">
            <GhostIcon size={16} />
            <span>{l('temporary')}</span>
            <button type="button" className="pod-pill-btn" onClick={temporary} disabled={busy}>
              {l('endTemp')}
            </button>
          </div>
        )}
        <main
          key={view}
          ref={list}
          className={chat ? 'pod-chat' : 'pod-main pod-main--panel pod-main--' + view}
          onScroll={(e) => {
            const el = e.currentTarget;
            const distance = el.scrollHeight - el.scrollTop - el.clientHeight;
            const atEnd = distance < 90;
            nearEnd.current = atEnd;
            if (view === 'chat') setShowScroll((prev) => (prev === !atEnd ? prev : !atEnd));
          }}
        >
          {chat && data && !last && !githubChecks.length && (
            <div className="pod-welcome">
              <div className="pod-welcome__avatar">
                <PodAvatar value={pod.avatar} size={54} />
              </div>
              <h3>{l(thread ? 'temporary' : 'welcome')}</h3>
              <p>{l(thread ? 'temporaryHint' : releasePod ? 'releaseWelcomeHint' : 'welcomeHint')}</p>
              {!thread && (
                <div className="pod-suggestions" role="group" aria-label={l('suggestionsTitle')}>
                  {suggestions.map((s) => (
                    <button
                      type="button"
                      key={s.prompt}
                      className="pod-suggestion"
                      onClick={() => pickSuggestion(s.prompt, s.task)}
                    >
                      <span className="pod-suggestion__icon">{s.icon}</span>
                      <span>{s.prompt}</span>
                      <ChevronRightIcon size={15} aria-hidden="true" />
                    </button>
                  ))}
                </div>
              )}
            </div>
          )}
          {chat && !data && !syncFailed && !error && (
            <div className="pod-loading" role="status">
              <span className="pod-spinner" aria-hidden="true" />
              <span>{l('loading')}</span>
            </div>
          )}
          {view === 'task' && data && !thread && <PodProjects key={url} url={url} paused={data.pod.backgroundPaused} />}
          {view === 'task' && data && !taskMessages.length && (
            <div className="pod-empty pod-empty--tasks">
              <span className="pod-empty__icon">
                <CheckSquareIcon size={26} />
              </span>
              <h3>{l('tasksEmptyTitle')}</h3>
              <p>{l('tasksEmptyText')}</p>
              <button type="button" className="pod-btn pod-btn--primary" onClick={startTask}>
                <PlusIcon size={18} />
                {l('newTask')}
              </button>
            </div>
          )}
          {view === 'task' && !data && !syncFailed && !error && (
            <div className="pod-loading" role="status">
              <span className="pod-spinner" aria-hidden="true" />
              <span>{l('loading')}</span>
            </div>
          )}
          {['schedule', 'memory', 'plugins'].includes(view) && !data && !syncFailed && !error && (
            <div className="pod-loading" role="status">
              <span className="pod-spinner" aria-hidden="true" />
              <span>{l('loading')}</span>
            </div>
          )}
          {(chat || view === 'task') &&
            turns.map(({ m, check }, index, items) => check ? (
              <div className="pod-turn" key={'github-check:' + check.id}
                ref={check.id === focusCheckId ? focusCheck : undefined} tabIndex={check.id === focusCheckId ? -1 : undefined}>
                <div className="pod-question">{check.prompt}</div>
                <div className="pod-reply">
                  <span className="pod-reply__avatar"><PodAvatar value={pod.avatar} size={24} /></span>
                  <div className="pod-answer">
                    <PodGitHubResult check={check} url={url + '/github-checks'} busy={!!cancellingCheck} cancel={() => void cancelCheck(check.id)} />
                  </div>
                </div>
              </div>
            ) : m && (
                <div
                  className={'pod-turn' + (chat && arrivals.current.turns.has(m.id) ? ' msg-enter' : '')}
                  key={m.id}
                >
                  {(!index ||
                    m.kind !== 'chat' ||
                    Date.parse(m.created) - Date.parse(items[index - 1].created) > 600000) && (
                    <small className="pod-turn__date">
                      {new Date(m.created).toLocaleString(i18n.language, {
                        dateStyle: 'short',
                        timeStyle: 'short',
                      })}{' '}
                      {m.kind !== 'chat' && kindLabel(m.kind)}
                    </small>
                  )}
                  {m.kind === 'reminder' ? (
                    <div className="pod-reminder">
                      <CalendarIcon size={16} />
                      {m.fileName && <PodFile url={url} m={m} />}
                      <span>{m.prompt}</span>
                    </div>
                  ) : (
                    <div className="pod-question">
                      {m.fileName && <PodFile url={url} m={m} />}
                      {m.prompt}
                    </div>
                  )}
                  {(Boolean(m.answer) || ((m.kind === 'chat' || m.kind === 'task') && isPodReplyActive(m))) && (
                    <div className={'pod-reply' + (chat && !isPodReplyActive(m) && !activeReply && arrivals.current.replies.has(m.id) ? ' msg-enter' : '')}>
                      <span className="pod-reply__avatar">
                        <PodAvatar value={pod.avatar} size={24} />
                      </span>
                      <div className="pod-answer">
                        {isPodReplyActive(m) && !m.answer?.trim() && (
                          <StatusLane label={t('message.working')} />
                        )}
                        <PodReply answer={m.answer ?? ''} streaming={isPodReplyActive(m)} pausePaint={pauseReplyPaint} />
                      </div>
                    </div>
                  )}
                  {m.state !== 'done' && (
                    <div className="pod-state" data-state={m.state} role="status">
                      {isPodReplyActive(m) && m.kind !== 'chat' && m.kind !== 'task' && (
                        <span className="pod-spinner" aria-hidden="true" />
                      )}
                      {['error', 'access', 'plan'].includes(m.state) && <AlertCircleIcon size={15} />}
                      {(!isPodReplyActive(m) || (m.kind !== 'chat' && m.kind !== 'task')) && <span>
                        {l(
                          m.state === 'access'
                            ? 'sourceError'
                            : m.state === 'error'
                              ? 'workError'
                              : m.state === 'plan'
                                ? 'plan'
                                : m.state,
                        )}
                      </span>}
                      {view === 'task' && m.kind === 'task' && m.state === 'queued' && (
                        <button
                          type="button"
                          onClick={() =>
                            void http
                              .post(url + '/messages/' + m.id + '/first')
                              .then(load)
                              .catch(() => setError('retry'))
                          }
                        >
                          {l('priority')}
                        </button>
                      )}
                      {m.state === 'error' && ['chat', 'task'].includes(m.kind) && !m.callId && (
                        <button type="button" disabled={busy} onClick={() => void retryMessage(m)}>
                          {l('retryShort')}
                        </button>
                      )}
                      {['running', 'queued'].includes(m.state) && (
                        <button
                          type="button"
                          onClick={() =>
                            void http
                              .delete(url + '/messages/' + m.id)
                              .then(load)
                              .catch(() => setError('retry'))
                          }
                        >
                          {l('stop')}
                        </button>
                      )}
                    </div>
                  )}
                  {m.delivery && m.delivery !== 'off' && (
                    <small className="pod-delivery">{l(m.delivery)}</small>
                  )}
                </div>
              ))}
          {data && !thread && ['memory', 'schedule', 'plugins'].includes(view) && (
            <div className="pod-controls">
              <PodControls
                podId={pod.id}
                suggestion={suggestion}
                applied={() => {
                  if (suggestion) setDraft('');
                  setSuggestion(undefined);
                }}
                view={view}
                data={data}
                url={url}
                refresh={load}
                failed={() => setError('retry')}
              />
            </div>
          )}
        </main>
        {(chat || view === 'task') && (
          <div
            className={'pod-compose' + (view === 'task' ? ' pod-compose--task' : '')}
            onKeyDown={(e) => {
              if (e.key !== 'Escape' || !more || thread) return;
              e.preventDefault();
              e.stopPropagation();
              setMore(false);
              moreButton.current?.focus();
            }}
          >
            {view === 'task' && taskMessages.length > 0 && (
              <button type="button" className="pod-btn pod-btn--primary pod-btn--block" onClick={startTask}>
                <PlusIcon size={18} />
                {l('newTask')}
              </button>
            )}
            {chat && (
              <>
                {!thread && more && (
                  <div id={toolsId} className="pod-tools" role="group" aria-label={l('more')}>
                    <button
                      type="button"
                      className="pod-chip"
                      disabled={busy || dictation.isRecording}
                      onClick={() => upload.current?.click()}
                    >
                      <FileIcon size={15} />
                      {l('attach')}
                    </button>
                    <button
                      type="button"
                      className="pod-chip"
                      aria-pressed={task}
                      onClick={() => {
                        setTask(!task);
                        setMore(false);
                        if (task) moreButton.current?.focus();
                        else composer.current?.focus();
                      }}
                    >
                      <CheckSquareIcon size={15} />
                      {l('asTask')}
                    </button>
                    <button
                      type="button"
                      className="pod-chip"
                      disabled={busy || dictation.isRecording}
                      onClick={() => changeView('schedule')}
                    >
                      <CalendarIcon size={15} />
                      {l('remind')}
                    </button>
                  </div>
                )}
                {task && !more && (
                  <button type="button" className="pod-mode" onClick={() => setTask(false)} disabled={busy}>
                    <CheckSquareIcon size={16} />
                    <span>{l('asTask')}</span>
                    <CloseIcon size={14} />
                    <span className="pod-sr-only"> ({l('exitTaskMode')})</span>
                  </button>
                )}
                {sendFailed && (
                  <div className="pod-send-error" role="alert">
                    <span>{l('sendFailed')}</span>
                    <button type="button" className="pod-link" onClick={() => void send()}>
                      {l('retryShort')}
                    </button>
                  </div>
                )}
                {file && (
                  <div className="pod-preview">
                    <div className="pod-preview__head">
                      <FileIcon size={16} />
                      <span className="pod-preview__name">{file.name}</span>
                      <button
                        type="button"
                        className="pod-round"
                        disabled={busy}
                        onClick={() => void attach()}
                        aria-label={l('delete')}
                      >
                        <CloseIcon size={16} />
                      </button>
                    </div>
                  </div>
                )}
                {dictation.micError && (
                  <div className="pod-mic-error" role="alert">
                    <AlertCircleIcon size={15} />
                    <span>{dictation.micError}</span>
                    <button type="button" className="pod-link" onClick={dictation.dismissError}>
                      {l('close')}
                    </button>
                  </div>
                )}
                {dictation.isTranscribing && (
                  <div className="pod-busy" role="status">
                    <span className="pod-spinner" aria-hidden="true" />
                    {l('transcribing')}
                  </div>
                )}
                {busy && abort.current && (
                  <div className="pod-busy" role="status">
                    <span className="pod-spinner" aria-hidden="true" />
                    <span>{l('sending')}</span>
                    <button type="button" className="pod-link" onClick={() => abort.current?.abort()}>
                      {l('stop')}
                    </button>
                  </div>
                )}
                <div className="pod-bar">
                  <input
                    type="file"
                    hidden
                    ref={upload}
                    accept=".pdf,.docx,.pptx,.xlsx,.csv,.txt,.md,.json,.py,.cs,.js,.ts,.png,.jpg,.jpeg,.webp"
                    onChange={(e) => {
                      void attach(e.target.files?.[0]);
                      e.target.value = '';
                    }}
                  />
                  <button
                    type="button"
                    className="pod-bar__btn"
                    ref={moreButton}
                    disabled={busy || dictation.isRecording}
                    aria-label={l(thread ? 'attach' : 'more')}
                    aria-expanded={thread ? undefined : more}
                    aria-controls={!thread && more ? toolsId : undefined}
                    title={l(thread ? 'attach' : 'more')}
                    onClick={() => (thread ? upload.current?.click() : setMore(!more))}
                  >
                    <PlusIcon size={21} />
                  </button>
                  <textarea
                    ref={composer}
                    rows={1}
                    value={draft}
                    disabled={busy}
                    aria-label={l('chatWith') + ' ' + pod.name}
                    placeholder={
                      dictation.isRecording
                        ? l('recording')
                        : task
                          ? l('taskPlaceholder')
                          : l('messagePlaceholder')
                    }
                    onChange={(e) => setDraft(e.target.value)}
                    onKeyDown={(e) => {
                      if (
                        e.key === 'Enter' &&
                        !e.shiftKey &&
                        !e.nativeEvent.isComposing &&
                        !dictation.isTranscribing &&
                        !dictation.isRecording &&
                        matchMedia('(pointer:fine)').matches
                      ) {
                        e.preventDefault();
                        void send();
                      }
                    }}
                  />
                  <button
                    type="button"
                    className={'pod-bar__btn pod-mic' + (dictation.isRecording ? ' pod-mic--recording' : '')}
                    disabled={busy || dictation.isTranscribing}
                    aria-label={l(dictation.isRecording ? 'stop' : 'voice')}
                    aria-pressed={dictation.isRecording}
                    title={l(dictation.isRecording ? 'stop' : 'voice')}
                    onClick={() => void dictation.toggle()}
                  >
                    {dictation.isRecording ? <StopIcon size={19} /> : <MicIcon size={20} />}
                  </button>
                  <button
                    type="button"
                    disabled={busy || dictation.isTranscribing || !draft.trim()}
                    className="pod-bar__btn pod-send"
                    aria-label={l('send')}
                    onClick={() => void send()}
                  >
                    <SendIcon size={18} />
                  </button>
                </div>
                {showScroll && (
                  <button
                    type="button"
                    className="pod-scroll-bottom"
                    aria-label={l('scrollToBottom')}
                    title={l('scrollToBottom')}
                    onClick={() => {
                      const el = list.current;
                      if (!el) return;
                      nearEnd.current = true;
                      setShowScroll(false);
                      el.scrollTo({
                        top: el.scrollHeight,
                        behavior: prefersReducedMotion() ? 'auto' : 'smooth',
                      });
                    }}
                  >
                    <ChevronDownIcon size={18} />
                  </button>
                )}
              </>
            )}
          </div>
        )}
      </div>
    </div>
  );
}
