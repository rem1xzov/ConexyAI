import { PodCallScreen } from './PodCallScreen';
import { usePodCall, callTime } from '../hooks/usePodCall';
import { saveBlobFile } from '../utils/download';
import { useEffect, useRef, useState } from 'react';
import { useTranslation } from 'react-i18next';
import http from '../api/client';
import type { PodConversation, PodMessage, ReleasePod } from '../types/pods';
import { useVoiceRecording } from '../hooks/useVoiceRecording';
import { recognizeRecordedAudio, isServerSttRecordingSupported } from '../utils/dictation';
import { PodAvatar } from './PodAvatar';
import { Markdown } from './Markdown';
import {
  AlertCircleIcon,
  CalendarIcon,
  CheckSquareIcon,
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
  SparklesIcon,
  StopIcon,
  UserIcon,
} from './Icons';
import { PodControls } from './PodControls';

function Handset() {
  return (
    <svg
      aria-hidden="true"
      width="22"
      height="22"
      fill="none"
      stroke="currentColor"
      strokeWidth="1.85"
      strokeLinejoin="round"
      viewBox="0 0 24 24"
    >
      <path d="M5 3.2c.9-.7 2-.5 2.6.4l2.2 3.6c.4.7.3 1.4-.2 2L8 10.8c1.1 2.2 3 4.1 5.2 5.2l1.6-1.6c.6-.5 1.3-.6 2-.2l3.6 2.2c.9.6 1.1 1.7.4 2.6l-1.3 1.5c-1.1 1.2-3.1 1.1-5.3.2A21 21 0 0 1 3.3 9.8C2.4 7.6 2.3 5.6 3.5 4.5Z" />
    </svg>
  );
}

interface Props {
  plugins?: boolean;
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

export function PersonalPod({ plugins, pod, back, profile, settings, releases }: Props) {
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
  const [data, setData] = useState<PodConversation>();
  const [thread, setThread] = useState('');
  const [suggestion, setSuggestion] = useState<{ prompt: string; minutes: number }>();
  const [draft, setDraft] = useState('');
  const [more, setMore] = useState(false);
  const [compact, setCompact] = useState(false);
  const [consent, setConsent] = useState(false);
  const [expanded, setExpanded] = useState('');
  const [task, setTask] = useState(false);
  const [grant, setGrant] = useState('');
  const [error, setError] = useState('');
  const [busy, setBusy] = useState(false);
  const [file, setFile] = useState<File>();
  const [preview, setPreview] = useState('');
  const [transcript, setTranscript] = useState('');
  const [progress, setProgress] = useState(0);
  const list = useRef<HTMLElement>(null);
  const composer = useRef<HTMLTextAreaElement>(null);
  const upload = useRef<HTMLInputElement>(null);
  const abort = useRef<AbortController>();
  const serial = useRef(0);
  const request = useRef(crypto.randomUUID());
  const nearEnd = useRef(true);
  async function load() {
    const n = ++serial.current;
    try {
      const result = await http.get<PodConversation>(url + '/conversation', {
        params: thread ? { thread } : {},
        timeout: 15000,
      });
      if (n === serial.current) setData(result.data);
    } catch {
      if (n === serial.current) setError('retry');
    }
  }
  const call = usePodCall(url, i18n.language, data?.messages, load);
  useEffect(() => {
    let stopped = false;
    let timer: number | undefined;
    async function poll() {
      await load();
      if (!stopped) timer = window.setTimeout(poll, call.active ? 750 : 3000);
    }
    void poll();
    return () => {
      stopped = true;
      ++serial.current;
      window.clearTimeout(timer);
    };
  }, [thread, call.active]);
  useEffect(() => {
    if (!thread) return;
    return () => {
      void http.delete(url + '/temporary/' + thread).catch(() => undefined);
    };
  }, [thread]);
  useEffect(() => {
    if (view !== 'chat' || !task) return;
    const timer = window.setTimeout(() => composer.current?.focus(), 80);
    return () => window.clearTimeout(timer);
  }, [view, task]);
  const last = data?.messages[data.messages.length - 1];
  useEffect(() => {
    if (view === 'chat' && list.current && nearEnd.current && data?.messages.length)
      list.current.scrollTop = list.current.scrollHeight;
  }, [
    compact,
    call.active,
    last?.id,
    last?.answer,
    last?.state,
    view,
    data?.messages.filter((m) => m.state === 'running').length,
  ]);
  useEffect(() => {
    if (!file?.type.startsWith('audio/')) {
      setPreview('');
      return;
    }
    const link = URL.createObjectURL(file);
    setPreview(link);
    return () => URL.revokeObjectURL(link);
  }, [file]);
  async function attach(f?: File) {
    setError('');
    setTranscript('');
    setFile(undefined);
    if (!f) return;
    if (f.size > 5242880) {
      setError('formats');
      return;
    }
    setFile(f);
    if (f.type.startsWith('audio/')) {
      setBusy(true);
      try {
        setTranscript(await recognizeRecordedAudio(f));
      } catch {
        setError('speechError');
      } finally {
        setBusy(false);
      }
    }
  }
  const voice = useVoiceRecording({
    onBlob: (b) => {
      const ext = b.type.includes('mp4') ? 'm4a' : b.type.includes('ogg') ? 'ogg' : 'webm';
      void attach(new File([b], 'voice.' + ext, { type: b.type }));
    },
  });
  useEffect(() => {
    request.current = crypto.randomUUID();
  }, [draft, file, task, grant, thread, transcript]);
  async function send() {
    if (busy || (!draft.trim() && !transcript.trim())) return;
    if (preview && !transcript.trim()) {
      setError('speechError');
      return;
    }
    const match =
      /^(?:напомни(?: мне)? через|remind me in)\s+(\d+|час|hour)\s*(минут[уы]?|мин|minutes?|час(?:а|ов)?|hours?|день|дня|дней|days?)?[,.: ]+(.+)$/iu.exec(
        draft.trim(),
      );
    if (match && Number(match[1]) !== 0 && !thread && !file && !task && !grant) {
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
    setBusy(true);
    setError('');
    setProgress(0);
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
          grantId: grant || null,
          transcript: transcript || null,
          file: file
            ? { fileName: file.name, contentType: file.type, contentBase64: await readFile(file) }
            : null,
        },
        {
          signal: controller.signal,
          onUploadProgress: (p) => setProgress(Math.round((p.progress ?? 0) * 100)),
        },
      );
      setDraft('');
      setMore(false);
      setFile(undefined);
      setTranscript('');
      setGrant('');
      setTask(false);
      request.current = crypto.randomUUID();
      nearEnd.current = true;
      await load();
    } catch {
      if (!controller.signal.aborted) setError(file ? 'formats' : 'retry');
    } finally {
      setBusy(false);
      abort.current = undefined;
    }
  }
  function changeView(next: string) {
    if (next !== 'schedule') setSuggestion(undefined);
    setView(next);
    setError('');
    nearEnd.current = true;
  }
  function openFromMenu(next: string) {
    setFromMenu(true);
    changeView(next);
  }
  function backView() {
    if (!chat && fromMenu) {
      setFromMenu(false);
      changeView('menu');
      return;
    }
    changeView('chat');
  }
  function temporary() {
    ++serial.current;
    setFromMenu(false);
    setData(undefined);
    setDraft('');
    setFile(undefined);
    setTranscript('');
    setTask(false);
    setGrant('');
    setThread(thread ? '' : crypto.randomUUID());
    changeView('chat');
  }
  function startTask() {
    setFromMenu(false);
    setTask(true);
    changeView('chat');
  }
  function pickSuggestion(text: string, asTask = false) {
    setFromMenu(false);
    setDraft(text);
    setTask(asTask);
    changeView('chat');
    window.setTimeout(() => composer.current?.focus(), 80);
  }
  async function retryMessage(m: PodMessage) {
    if (busy || m.fileName || m.transcript || m.grantId || m.kind === 'reminder') return;
    setBusy(true);
    setError('');
    try {
      await http.post(url + '/messages', {
        request: crypto.randomUUID(),
        prompt: m.prompt,
        kind: m.kind === 'task' ? 'task' : 'chat',
        thread: thread || null,
      });
      nearEnd.current = true;
      await load();
    } catch {
      setError('retry');
    } finally {
      setBusy(false);
    }
  }
  const chat = view === 'chat';
  const completed = new Set(
    data?.messages.filter((m) => m.kind === 'call' && m.finished).map((m) => m.request),
  );
  const taskMessages = data?.messages.filter((m) => m.kind !== 'chat' && m.kind !== 'call') ?? [];
  const releasePod = !!pod.repo;
  const suggestions = releasePod
    ? [
        { prompt: l('suggestReleases'), icon: <SparklesIcon size={17} />, task: false },
        { prompt: l('suggestBuilds'), icon: <CheckSquareIcon size={17} />, task: false },
        { prompt: l('suggestReleaseSummary'), icon: <ClockIcon size={17} />, task: false },
        { prompt: l('suggestReleaseReminder'), icon: <CalendarIcon size={17} />, task: false },
      ]
    : [
        { prompt: l('suggestCapabilities'), icon: <SparklesIcon size={17} />, task: false },
        { prompt: l('suggestPlan'), icon: <CheckSquareIcon size={17} />, task: false },
        { prompt: l('suggestTask'), icon: <ClockIcon size={17} />, task: true },
        { prompt: l('suggestReminder'), icon: <CalendarIcon size={17} />, task: false },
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
  if (call.active && !compact)
    return <PodCallScreen pod={pod} call={call} minimize={() => setCompact(true)} />;
  return (
    <>
      <header className={chat ? 'pod-head pod-head--chat' : 'pod-head'}>
        <button
          className="pod-round"
          aria-label={l(chat ? 'menu' : 'back')}
          disabled={call.active}
          onClick={() => {
            setConsent(false);
            if (chat) {
              setFromMenu(false);
              changeView('menu');
            } else {
              backView();
            }
          }}
        >
          {chat ? <MenuLinesIcon size={20} /> : <ChevronLeftIcon size={22} />}
        </button>
        <h2 id="pod-title">
          {chat ? (
            <button className="pod-identity" disabled={call.active} onClick={profile} aria-label={l('profile')}>
              <PodAvatar value={pod.avatar} size={34} />
              <span className="pod-name">{pod.name}</span>
            </button>
          ) : (
            l(view)
          )}
        </h2>
        {chat && !thread ? (
          <button
            className={'pod-round' + (call.active ? ' pod-round--danger' : '')}
            disabled={!call.active && (busy || voice.isRecording || !!file)}
            aria-label={l(call.active ? 'hangup' : 'call')}
            onClick={() => (call.active ? call.end() : setConsent(!consent))}
          >
            <Handset />
          </button>
        ) : (
          <span aria-hidden="true" />
        )}
      </header>
      {chat && consent && (
        <div className="pod-consent">
          <span className="pod-consent__icon">
            <Handset />
          </span>
          <p>{l('callPrivacy')}</p>
          <div className="pod-consent__actions">
            <button type="button" className="pod-btn pod-btn--ghost pod-btn--sm" onClick={() => setConsent(false)}>
              {l('close')}
            </button>
            <button
              type="button"
              className="pod-btn pod-btn--primary pod-btn--sm"
              onClick={() => {
                setConsent(false);
                setMore(false);
                setTask(false);
                setGrant('');
                setCompact(false);
                void call.start();
              }}
            >
              {l('startCall')}
            </button>
          </div>
        </div>
      )}
      {call.active && (
        <div className="pod-live">
          <button
            type="button"
            className="pod-live__expand"
            onClick={() => setCompact(false)}
            aria-label={l('expandCall')}
          >
            {l('expandCall')} · {l(call.status)} · {callTime(call.duration).padStart(5, '0')}
          </button>
          <div className="pod-live__actions">
            <button
              type="button"
              aria-pressed={call.muted}
              disabled={call.status === 'connecting'}
              onClick={call.mute}
            >
              <MicIcon size={16} /> {l(call.muted ? 'unmute' : 'mute')}
            </button>
            {call.status === 'speaking' && (
              <button type="button" onClick={call.interrupt}>
                {l('interrupt')}
              </button>
            )}
            <button type="button" aria-pressed={call.task} onClick={call.toggleTask}>
              {l(call.task ? 'taskArmed' : 'voiceTask')}
            </button>
          </div>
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
              void load();
            }}
          >
            {l('retryShort')}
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
          nearEnd.current = el.scrollHeight - el.scrollTop - el.clientHeight < 90;
        }}
      >
        {view === 'menu' && (
          <nav className="pod-menu" aria-label={l('menu')}>
            <div className="pod-menu__intro">
              <PodAvatar value={pod.avatar} size={44} />
              <span>
                <strong>{pod.name}</strong>
                <small>{l(releasePod ? 'template' : 'personal')}</small>
              </span>
            </div>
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
                {pod.repo && (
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
                )}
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
        )}
        {chat && data && !last && (
          <div className="pod-welcome">
            <div className="pod-welcome__avatar">
              <PodAvatar value={pod.avatar} size={96} />
            </div>
            <h3>{l(thread ? 'temporary' : 'welcome')}</h3>
            <p>{l(thread ? 'temporaryHint' : releasePod ? 'releaseWelcomeHint' : 'welcomeHint')}</p>
            <div className="pod-suggestions">
              {suggestions.map((s) => (
                <button
                  type="button"
                  key={s.prompt}
                  className="pod-suggestion"
                  onClick={() => pickSuggestion(s.prompt, s.task)}
                >
                  <span className="pod-suggestion__icon">{s.icon}</span>
                  <span>{s.prompt}</span>
                </button>
              ))}
            </div>
          </div>
        )}
        {chat && !data && !error && (
          <div className="pod-loading" role="status">
            <span className="pod-spinner" aria-hidden="true" />
            <span>{l('loading')}</span>
          </div>
        )}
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
        {view === 'task' && !data && !error && (
          <div className="pod-loading" role="status">
            <span className="pod-spinner" aria-hidden="true" />
            <span>{l('loading')}</span>
          </div>
        )}
        {['schedule', 'memory', 'plugins'].includes(view) && !data && !error && (
          <div className="pod-loading" role="status">
            <span className="pod-spinner" aria-hidden="true" />
            <span>{l('loading')}</span>
          </div>
        )}
        {(chat || view === 'task') &&
          data?.messages
            .filter(
              (m) =>
                !(call.active && m.kind === 'call' && !m.finished) &&
                (chat || (m.kind !== 'chat' && m.kind !== 'call')) &&
                !(m.kind === 'chat' && m.callId && completed.has(m.callId) && expanded !== m.callId),
            )
            .map((m, index, items) =>
              m.kind === 'call' ? (
                <div key={m.id} className="pod-call-history">
                  <small>
                    {new Date(m.created).toLocaleString(i18n.language, {
                      dateStyle: 'short',
                      timeStyle: 'short',
                    })}
                  </small>
                  <div className="pod-call-card">
                    <button
                      type="button"
                      onClick={() => setExpanded(expanded === m.request ? '' : m.request)}
                      aria-expanded={expanded === m.request}
                    >
                      <span className="pod-call-card__title">
                        <Handset /> {l(m.finished ? 'callEnded' : 'liveCall')}{' '}
                        {m.finished &&
                          callTime(
                            Math.max(
                              0,
                              Math.round((Date.parse(m.finished) - Date.parse(m.created)) / 1000),
                            ),
                          )}
                      </span>
                      <small>
                        {data.messages
                          .filter((x) => x.callId === m.request)
                          .map((x) => x.prompt)
                          .join(' ')
                          .slice(0, 140)}
                      </small>
                    </button>
                    {expanded === m.request && m.finished && (
                      <button
                        type="button"
                        className="pod-link"
                        onClick={async () => {
                          if (!window.confirm(l('removeCall'))) return;
                          try {
                            await http.delete(url + '/calls/' + m.request);
                            setExpanded('');
                            await load();
                          } catch {
                            setError('retry');
                          }
                        }}
                      >
                        {l('delete')}
                      </button>
                    )}
                  </div>
                </div>
              ) : (
                <div className="pod-turn" key={m.id}>
                  {(!index ||
                    m.kind !== 'chat' ||
                    Date.parse(m.created) - Date.parse(items[index - 1].created) > 600000) && (
                    <small>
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
                  {m.answer && (
                    <div className="pod-reply">
                      <span className="pod-reply__avatar">
                        <PodAvatar value={pod.avatar} size={24} />
                      </span>
                      <div className="pod-answer">
                        <Markdown text={m.answer} />
                        <details className="pod-export">
                          <summary aria-label={l('download')} title={l('download')}>
                            <DownloadIcon size={15} />
                            <span>{l('download')}</span>
                          </summary>
                          <div className="pod-export__menu">
                            {['md', 'docx', 'xlsx', 'pptx'].map((ext) => (
                              <button
                                type="button"
                                key={ext}
                                onClick={async () => {
                                  try {
                                    const blob = (
                                      await http.get<Blob>(url + '/answers/' + m.id + '/' + ext, {
                                        responseType: 'blob',
                                      })
                                    ).data;
                                    if (!(await saveBlobFile(blob, 'Pod-' + m.id + '.' + ext)).ok)
                                      setError('retry');
                                  } catch {
                                    setError('retry');
                                  }
                                }}
                              >
                                {ext.toUpperCase()}
                              </button>
                            ))}
                          </div>
                        </details>
                      </div>
                    </div>
                  )}
                  {m.state !== 'done' && (
                    <div className="pod-state" data-state={m.state} role="status">
                      {['running', 'queued'].includes(m.state) && (
                        <span className="pod-spinner" aria-hidden="true" />
                      )}
                      {['error', 'access'].includes(m.state) && <AlertCircleIcon size={15} />}
                      <span>
                        {l(m.state === 'access' ? 'sourceError' : m.state === 'error' ? 'workError' : m.state)}
                      </span>
                      {m.kind === 'task' && m.state === 'queued' && (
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
                      {m.state === 'error' &&
                        m.kind !== 'reminder' &&
                        !m.fileName &&
                        !m.transcript &&
                        !m.grantId && (
                          <button
                            type="button"
                            disabled={busy}
                            onClick={() => void retryMessage(m)}
                          >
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
              ),
            )}
        {data && !thread && ['memory', 'schedule', 'plugins'].includes(view) && (
          <div className="pod-controls">
            <PodControls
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
        <div className={'pod-compose' + (view === 'task' ? ' pod-compose--task' : '')}>
          {view === 'task' && taskMessages.length > 0 && (
            <button type="button" className="pod-btn pod-btn--primary pod-btn--block" onClick={startTask}>
              <PlusIcon size={18} />
              {l('newTask')}
            </button>
          )}
          {chat && (
            <>
              {!thread && !call.active && (more || task || grant) && (
                <div className="pod-tools">
                  <button
                    type="button"
                    className="pod-chip"
                    disabled={busy || voice.isRecording}
                    onClick={() => upload.current?.click()}
                  >
                    <FileIcon size={15} />
                    {l('attach')}
                  </button>
                  <button
                    type="button"
                    className="pod-chip"
                    aria-pressed={task}
                    onClick={() => setTask(!task)}
                  >
                    <CheckSquareIcon size={15} />
                    {l('asTask')}
                  </button>
                  <button
                    type="button"
                    className="pod-chip"
                    disabled={busy || voice.isRecording}
                    onClick={() => changeView('schedule')}
                  >
                    <CalendarIcon size={15} />
                    {l('remind')}
                  </button>
                  {data?.grants.some((g) => g.account && !g.account.startsWith('?')) && (
                    <select
                      className="pod-chip pod-chip--select"
                      aria-label={l('plugins')}
                      value={grant}
                      onChange={(e) => setGrant(e.target.value)}
                    >
                      <option value="">{l('noSource')}</option>
                      {data.grants
                        .filter((g) => g.account && !g.account.startsWith('?'))
                        .map((g) => (
                          <option key={g.id} value={g.id}>
                            {g.source} · {g.resource}
                          </option>
                        ))}
                    </select>
                  )}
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
                  {preview && (
                    <>
                      <audio controls src={preview} />
                      <textarea
                        aria-label={l('transcript')}
                        value={transcript}
                        placeholder={l('transcript')}
                        onChange={(e) => setTranscript(e.target.value)}
                      />
                    </>
                  )}
                </div>
              )}
              {busy && (
                <div className="pod-busy" role="status">
                  {abort.current ? (
                    <button
                      type="button"
                      className="pod-chip"
                      onClick={() => abort.current?.abort()}
                    >
                      <StopIcon size={15} />
                      {l('stop')} · {progress}%
                    </button>
                  ) : (
                    <>
                      <span className="pod-spinner" aria-hidden="true" />
                      {l('transcribing')}
                    </>
                  )}
                </div>
              )}
              <div className="pod-bar">
                <input
                  type="file"
                  hidden
                  ref={upload}
                  accept=".pdf,.docx,.pptx,.xlsx,.csv,.txt,.md,.json,.py,.cs,.js,.ts,.png,.jpg,.jpeg,.webp,.webm,.ogg,.wav,.m4a"
                  onChange={(e) => {
                    void attach(e.target.files?.[0]);
                    e.target.value = '';
                  }}
                />
                <button
                  type="button"
                  className="pod-bar__btn"
                  disabled={busy || voice.isRecording || call.active}
                  aria-label={l(thread ? 'formats' : 'more')}
                  aria-expanded={more}
                  title={l('formats')}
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
                    voice.isRecording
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
                      !voice.isRecording &&
                      matchMedia('(pointer:fine)').matches
                    ) {
                      e.preventDefault();
                      void send();
                    }
                  }}
                />
                {!call.active && isServerSttRecordingSupported() && (
                  <button
                    type="button"
                    className="pod-bar__btn"
                    disabled={busy}
                    aria-label={l(voice.isRecording ? 'stop' : 'voice')}
                    onClick={() =>
                      voice.isRecording
                        ? voice.stop()
                        : void voice.start().catch(() => setError('speechError'))
                    }
                  >
                    {voice.isRecording ? <StopIcon size={19} /> : <MicIcon size={20} />}
                  </button>
                )}
                <button
                  type="button"
                  disabled={busy || voice.isRecording || (!draft.trim() && !transcript.trim())}
                  className="pod-bar__btn pod-send"
                  aria-label={l('send')}
                  onClick={() => void send()}
                >
                  <SendIcon size={18} />
                </button>
              </div>
            </>
          )}
        </div>
      )}
    </>
  );
}
