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
import { CloseIcon, MenuLinesIcon, MicIcon, PlusIcon, SendIcon, StopIcon } from './Icons';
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
        {m.fileName} ↓
      </button>
      {src && <audio controls src={src} />}
      {m.transcript && (
        <details>
          <summary>{t('pods.transcript')}</summary>
          {m.transcript}
        </details>
      )}
      {failed && <small>{t('pods.retry')}</small>}
    </>
  );
}

export function PersonalPod({ plugins, pod, back, profile, settings, releases }: Props) {
  const { t, i18n } = useTranslation();
  const l = (k: string) => t('pods.' + k);
  const url = '/pods/' + pod.id;
  const [view, setView] = useState(plugins ? 'plugins' : 'chat');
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
  const last = data?.messages[data.messages.length - 1];
  useEffect(() => {
    if (view === 'chat' && list.current && nearEnd.current)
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
  function temporary() {
    ++serial.current;
    setData(undefined);
    setDraft('');
    setFile(undefined);
    setTranscript('');
    setTask(false);
    setGrant('');
    setThread(thread ? '' : crypto.randomUUID());
    changeView('chat');
  }
  const chat = view === 'chat';
  const completed = new Set(
    data?.messages.filter((m) => m.kind === 'call' && m.finished).map((m) => m.request),
  );
  if (call.active && !compact)
    return <PodCallScreen pod={pod} call={call} minimize={() => setCompact(true)} />;
  const actions = ['task', 'schedule', 'memory', 'plugins', 'temporary', 'settings'];
  return (
    <>
      <header className={chat ? 'pod-floating' : ''}>
        <button
          className="pod-round"
          aria-label={l(chat ? 'menu' : 'back')}
          disabled={call.active}
          onClick={() => {
            setConsent(false);
            changeView(chat ? 'menu' : 'chat');
          }}
        >
          {chat ? <MenuLinesIcon size={20} /> : <CloseIcon size={19} />}
        </button>
        <h2 id="pod-title">
          {chat ? (
            <button disabled={call.active} onClick={profile} aria-label={l('profile')}>
              <PodAvatar value={pod.avatar} size={64} />
              <span className="pod-name">{pod.name}</span>
            </button>
          ) : (
            l(view)
          )}
        </h2>
        {chat && !thread && (
          <button
            className={'pod-round' + (call.active ? ' hangup' : '')}
            disabled={!call.active && (busy || voice.isRecording || !!file)}
            aria-label={l(call.active ? 'hangup' : 'call')}
            onClick={() => (call.active ? call.end() : setConsent(!consent))}
          >
            <Handset />
          </button>
        )}
      </header>
      {chat && consent && (
        <div className="pod-consent">
          <p>{l('callPrivacy')}</p>
          <button onClick={() => setConsent(false)}>{l('close')}</button>
          <button
            className="dialog-btn dialog-btn--primary"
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
      )}
      {call.active && (
        <div className="pod-live">
          <button onClick={() => setCompact(false)} aria-label={l('expandCall')}>
            {l('expandCall')} · {l(call.status)} · {callTime(call.duration).padStart(5, '0')}
          </button>
          <div>
            <button aria-pressed={call.muted} disabled={call.status === 'connecting'} onClick={call.mute}>
              <MicIcon size={16} /> {l(call.muted ? 'unmute' : 'mute')}
            </button>
            {call.status === 'speaking' && <button onClick={call.interrupt}>{l('interrupt')}</button>}
            <button aria-pressed={call.task} onClick={call.toggleTask}>
              {l(call.task ? 'taskArmed' : 'voiceTask')}
            </button>
          </div>
        </div>
      )}
      {error && (
        <button
          role="alert"
          onClick={() => {
            setError('');
            void load();
          }}
        >
          {l(error)}
        </button>
      )}
      {thread && (
        <button onClick={temporary} disabled={busy}>
          {l('endTemp')}
        </button>
      )}
      <main
        key={view}
        ref={list}
        className={chat ? 'pod-stream pod-chat' : 'pod-stream'}
        onScroll={(e) => {
          const el = e.currentTarget;
          nearEnd.current = el.scrollHeight - el.scrollTop - el.clientHeight < 90;
        }}
      >
        {view === 'menu' && (
          <nav>
            <button onClick={back}>{l('allPods')}</button>
            {!thread &&
              actions.map((a) => (
                <button
                  key={a}
                  onClick={() =>
                    a === 'temporary' ? temporary() : a === 'settings' ? settings() : changeView(a)
                  }
                >
                  {l(a)}
                </button>
              ))}
            {pod.repo && !thread && <button onClick={releases}>GitHub · {l('activity')}</button>}
            <button onClick={profile}>{l('profile')}</button>
          </nav>
        )}
        {chat && data && !last && <div className="pod-empty">{l(thread ? 'temporaryHint' : 'welcome')}</div>}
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
                      onClick={() => setExpanded(expanded === m.request ? '' : m.request)}
                      aria-expanded={expanded === m.request}
                    >
                      <Handset /> {l(m.finished ? 'callEnded' : 'liveCall')}{' '}
                      {m.finished &&
                        callTime(
                          Math.max(0, Math.round((Date.parse(m.finished) - Date.parse(m.created)) / 1000)),
                        )}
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
                      {m.kind !== 'chat' && l(m.kind)}
                    </small>
                  )}
                  <div className={m.kind === 'reminder' ? 'pod-answer' : 'pod-question'}>
                    {m.fileName && <PodFile url={url} m={m} />}
                    {m.prompt}
                  </div>
                  {m.answer && (
                    <div className="pod-answer">
                      <Markdown text={m.answer} />
                      <details className="pod-export">
                        <summary aria-label={l('download')} title={l('download')}>
                          •••
                        </summary>
                        {['md', 'docx', 'xlsx', 'pptx'].map((ext) => (
                          <button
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
                      </details>
                    </div>
                  )}
                  {m.state !== 'done' && (
                    <div className="pod-state" role="status">
                      {l(m.state === 'access' ? 'sourceError' : m.state === 'error' ? 'workError' : m.state)}
                      {m.kind === 'task' && m.state === 'queued' && (
                        <button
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
                      {['running', 'queued'].includes(m.state) && (
                        <button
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
                  {m.delivery && m.delivery !== 'off' && <small>{l(m.delivery)}</small>}
                </div>
              ),
            )}
        {data && !thread && ['memory', 'schedule', 'plugins'].includes(view) && (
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
        )}
      </main>
      {(chat || view === 'task') && (
        <div className="pod-compose">
          {view === 'task' && (
            <button
              onClick={() => {
                setTask(true);
                changeView('chat');
              }}
            >
              {l('newTask')}
            </button>
          )}
          {chat && (
            <>
              {!thread && !call.active && (more || task || grant) && (
                <div className="pod-tools">
                  <button disabled={busy || voice.isRecording} onClick={() => upload.current?.click()}>
                    {l('attach')}
                  </button>
                  <button aria-pressed={task} onClick={() => setTask(!task)}>
                    {l('asTask')}
                  </button>
                  <button disabled={busy || voice.isRecording} onClick={() => changeView('schedule')}>
                    {l('remind')}
                  </button>
                  {data?.grants.some((g) => g.account && !g.account.startsWith('?')) && (
                    <select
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
                  {file.name}
                  <button disabled={busy} onClick={() => void attach()} aria-label={l('delete')}>
                    <CloseIcon size={16} />
                  </button>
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
                <div role="status">
                  {abort.current ? (
                    <button onClick={() => abort.current?.abort()}>
                      {l('stop')} · {progress}%
                    </button>
                  ) : (
                    l('transcribing')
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
                  disabled={busy || voice.isRecording || call.active}
                  aria-label={l(thread ? 'formats' : 'more')}
                  aria-expanded={more}
                  title={l('formats')}
                  onClick={() => (thread ? upload.current?.click() : setMore(!more))}
                >
                  <PlusIcon size={21} />
                </button>
                <textarea
                  rows={1}
                  value={draft}
                  disabled={busy}
                  placeholder={
                    voice.isRecording ? l('recording') : l(task ? 'newTask' : 'message') + ' ' + pod.name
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
                {(draft.trim() || transcript.trim()) && (
                  <button
                    disabled={busy || voice.isRecording}
                    className="pod-send"
                    aria-label={l('send')}
                    onClick={() => void send()}
                  >
                    <SendIcon size={18} />
                  </button>
                )}
              </div>
            </>
          )}
        </div>
      )}
    </>
  );
}
