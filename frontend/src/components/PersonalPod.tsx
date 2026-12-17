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
      });
      if (n === serial.current) setData(result.data);
    } catch {
      if (n === serial.current) setError('retry');
    }
  }
  useEffect(() => {
    void load();
    const timer = setInterval(load, 3000);
    return () => {
      ++serial.current;
      clearInterval(timer);
    };
  }, [thread]);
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
  }, [last?.id, last?.state, view, data?.messages.filter((m) => m.state === 'running').length]);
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
  const actions = ['task', 'schedule', 'memory', 'plugins', 'temporary', 'settings'];
  return (
    <>
      <header>
        <button
          className="pod-round"
          aria-label={l('back')}
          onClick={() => (chat ? back() : changeView('chat'))}
        >
          {chat ? <MenuLinesIcon size={20} /> : <CloseIcon size={19} />}
        </button>
        <h2 id="pod-title">
          {chat ? (
            <button onClick={profile} aria-label={l('profile')}>
              <PodAvatar value={pod.avatar} size={64} />
              {pod.name}
            </button>
          ) : (
            l(view)
          )}
        </h2>
        <button
          className="pod-round"
          disabled={busy || voice.isRecording}
          aria-label={l('menu')}
          onClick={() => changeView(view === 'menu' ? 'chat' : 'menu')}
        >
          •••
        </button>
      </header>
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
            .filter((m) => chat || m.kind !== 'chat')
            .map((m) => (
              <div className="pod-turn" key={m.id}>
                <small>
                  {new Date(m.created).toLocaleString(i18n.language, {
                    dateStyle: 'short',
                    timeStyle: 'short',
                  })}{' '}
                  · {l(m.kind)}
                </small>
                <div className={m.kind === 'reminder' ? 'pod-answer' : 'pod-question'}>
                  {m.fileName && <PodFile url={url} m={m} />}
                  {m.prompt}
                </div>
                {m.answer && (
                  <div className="pod-answer">
                    <Markdown text={m.answer} />
                    <details className="pod-export">
                      <summary>{l('download')}</summary>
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
            ))}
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
              {!thread && (
                <div className="pod-tools">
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
                  disabled={busy || voice.isRecording}
                  aria-label={l('formats')}
                  title={l('formats')}
                  onClick={() => upload.current?.click()}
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
                {isServerSttRecordingSupported() && (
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
