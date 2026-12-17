import { PersonalPod } from './PersonalPod';
import { useEffect, useRef, useState } from 'react';
import { createPortal } from 'react-dom';
import { useTranslation } from 'react-i18next';
import http from '../api/client';
import type { ReleasePod } from '../types/pods';
import { AvatarPicker, PodAvatar } from './PodAvatar';
import { CloseIcon, EditIcon, GitHubIcon, MenuLinesIcon, PlayIcon, PlusIcon } from './Icons';

type Screen = 'list' | 'chat' | 'activity' | 'create' | 'profile' | 'settings';

export function Pods({ target, clearTarget }: { target?: string; clearTarget?: () => void }) {
  const { t, i18n } = useTranslation();
  const [screen, setScreen] = useState<Screen>('list');
  const [selected, select] = useState('');
  const [personal, setPersonal] = useState(true);
  const [avatar, setAvatar] = useState(0);
  const [pods, setPods] = useState<ReleasePod[]>([]);
  const [loaded, setLoaded] = useState(false);
  const [busy, setBusy] = useState(false);
  const [error, setError] = useState(false);
  const [open, setOpen] = useState(false);
  const dialog = useRef<HTMLDialogElement>(null);
  const keys = useRef(new Map<string, string>());
  const version = useRef(0);
  const label = (key: string) => t('pods.' + key);
  const date = (value: string) =>
    new Date(value).toLocaleString(i18n.language, { dateStyle: 'short', timeStyle: 'short' });
  const pod = pods.find((p) => p.id === selected);
  const page = !pod && screen !== 'create' ? 'list' : screen;
  const url = '/pods/' + selected;

  function visit(next: Screen, id = selected) {
    setError(false);
    select(id);
    setScreen(next);
    setOpen(true);
  }
  function close() {
    dialog.current?.close();
    setOpen(false);
    clearTarget?.();
  }
  useEffect(() => {
    if (target) {
      select(target.split(':')[1]);
      setScreen('chat');
      setOpen(true);
    }
  }, [target]);
  async function refresh() {
    const n = ++version.current;
    try {
      const result = await http.get<ReleasePod[]>('/pods');
      if (n === version.current) {
        setPods(result.data);
        setLoaded(true);
      }
    } catch {
      if (n === version.current) setError(true);
    }
  }
  useEffect(() => {
    if (!open) return;
    dialog.current?.showModal();
    void refresh();
    const timer = window.setInterval(refresh, 5000);
    return () => {
      ++version.current;
      window.clearInterval(timer);
    };
  }, [open]);
  useEffect(() => {
    dialog.current?.querySelector('main')?.scrollTo(0, 0);
  }, [page, selected]);
  async function act(work: () => Promise<unknown>) {
    setBusy(true);
    setError(false);
    try {
      await work();
      await refresh();
    } catch {
      setError(true);
    } finally {
      setBusy(false);
    }
  }
  function create() {
    setPersonal(true);
    setAvatar(0);
    visit('create', '');
  }
  function back() {
    if (page === 'list') close();
    else visit(page === 'create' || page === 'chat' ? 'list' : 'chat');
  }
  const editing = page === 'profile' || page === 'create';
  const next = (p: ReleasePod) =>
    p.next && !p.backgroundPaused ? label('next') + ' ' + date(p.next) : label('paused');
  return (
    <>
      <button className="new-chat pod-launch" onClick={() => visit('list', '')}>
        <PodAvatar value={pods[0]?.avatar ?? 0} size={28} /> Pods
      </button>
      {open &&
        createPortal(
          <dialog
            className="pod-window"
            ref={dialog}
            aria-labelledby="pod-title"
            onCancel={(e) => {
              e.preventDefault();
              const collapse = dialog.current?.querySelector<HTMLButtonElement>('.pod-collapse');
              if (collapse) collapse.click();
              else back();
            }}
            onClick={(e) => {
              if (e.target === dialog.current) close();
            }}
          >
            <section>
              {page === 'chat' && pod ? (
                <PersonalPod
                  key={pod.id}
                  pod={pod}
                  plugins={target?.endsWith(':plugins')}
                  back={back}
                  profile={() => {
                    setAvatar(pod.avatar);
                    visit('profile');
                  }}
                  releases={() => visit('activity')}
                  settings={() => visit('settings')}
                />
              ) : (
                <>
                  <header>
                    <button
                      className="pod-round"
                      aria-label={label(page === 'list' ? 'close' : 'back')}
                      onClick={back}
                    >
                      {page === 'activity' ? <MenuLinesIcon size={20} /> : <CloseIcon size={20} />}
                    </button>
                    <h2 id="pod-title">
                      {page === 'list' ? (
                        'Pods'
                      ) : page === 'activity' && pod ? (
                        <button
                          onClick={() => {
                            setAvatar(pod.avatar);
                            visit('profile');
                          }}
                          aria-label={label('profile')}
                        >
                          <PodAvatar value={pod.avatar} size={68} />
                          {pod.name}
                        </button>
                      ) : (
                        label(page === 'create' ? 'newPod' : page)
                      )}
                    </h2>
                    {page === 'list' && (
                      <button className="pod-round" aria-label={label('create')} onClick={create}>
                        <PlusIcon size={20} />
                      </button>
                    )}
                    {page === 'activity' && (
                      <button
                        className="pod-round"
                        aria-label={label('settings')}
                        onClick={() => visit('settings')}
                      >
                        •••
                      </button>
                    )}
                  </header>
                  {error && <p role="alert">{label('problem')}</p>}
                  <main>
                    {page === 'list' && (
                      <>
                        {!loaded && !error && <progress />}
                        {loaded && !pods.length && (
                          <div className="pod-empty">
                            <PodAvatar value={0} size={122} />
                            <h3>{label('personal')}</h3>
                            <p>{label('intro')}</p>
                          </div>
                        )}
                        {pods.map((p) => (
                          <button key={p.id} className="pod-row" onClick={() => visit('chat', p.id)}>
                            <PodAvatar value={p.avatar} />
                            <span>
                              <strong>{p.name}</strong>
                              <small>{p.repo ? p.repo + ' / ' + p.workflow : label('personal')}</small>
                              {p.lastMessage && (
                                <small>
                                  {label(p.lastMessage.kind)} — {date(p.lastMessage.created)}
                                </small>
                              )}
                              {p.backgroundPaused ? (
                                <small>{label('paused')}</small>
                              ) : (
                                p.nextReminder && (
                                  <small>
                                    {label('schedule')} — {date(p.nextReminder)}
                                  </small>
                                )
                              )}
                              {p.repo && (
                                <small>
                                  {p.runs[0] && label(p.runs[0].state) + ' — '}
                                  {next(p)}
                                </small>
                              )}
                            </span>
                            {p.repo && <GitHubIcon size={22} />}
                          </button>
                        ))}
                      </>
                    )}
                    {editing && (
                      <form
                        id="pod-editor"
                        key={page}
                        onSubmit={(e) => {
                          e.preventDefault();
                          const data = new FormData(e.currentTarget);
                          const profile = { name: data.get('name'), avatar };
                          void act(async () => {
                            if (page === 'profile') await http.put(url + '/profile', profile);
                            else if (personal)
                              select((await http.post<string>('/pods/personal', profile)).data);
                            else {
                              const r = await http.post<string>('/pods', {
                                ...profile,
                                repo: data.get('repo'),
                                workflow: data.get('workflow'),
                                minutes: Number(data.get('minutes')),
                              });
                              select(r.data);
                            }
                            setScreen('chat');
                          });
                        }}
                      >
                        <AvatarPicker value={avatar} change={setAvatar} />
                        <label>
                          {label('name')}
                          <input
                            className="dialog-input"
                            name="name"
                            required
                            maxLength={80}
                            defaultValue={page === 'create' ? 'Pod' : pod?.name}
                          />
                        </label>
                        {page === 'create' && (
                          <div className="pod-tabs">
                            {['personal', 'template'].map((k, i) => (
                              <button
                                type="button"
                                key={k}
                                aria-pressed={personal === (i === 0)}
                                onClick={() => setPersonal(i === 0)}
                              >
                                {label(k)}
                              </button>
                            ))}
                          </div>
                        )}
                        {page === 'create' && !personal && (
                          <>
                            <label>
                              GitHub
                              <input
                                className="dialog-input"
                                name="repo"
                                required
                                placeholder="owner/repo"
                                autoCapitalize="none"
                              />
                            </label>
                            <label>
                              Workflow
                              <input
                                className="dialog-input"
                                name="workflow"
                                required
                                placeholder="build.yml"
                                autoCapitalize="none"
                              />
                            </label>
                            <label>
                              {label('minutes')}
                              <input
                                className="dialog-input"
                                name="minutes"
                                type="number"
                                min={1}
                                max={10080}
                                required
                                defaultValue={60}
                              />
                            </label>
                            <small>{label('help')}</small>
                          </>
                        )}
                      </form>
                    )}
                    {pod && page === 'activity' && (
                      <>
                        <div className="pod-source">
                          <GitHubIcon size={18} /> {pod.repo} · {pod.workflow}
                        </div>
                        <small className="pod-meta">{next(pod)}</small>
                        {!pod.runs.length && <div className="pod-empty">{label('first')}</div>}
                        {pod.runs.map((r) => (
                          <article key={r.id}>
                            <small>
                              {date(r.created)} · {label(r.manual ? 'manual' : 'timer')}
                            </small>
                            <div>
                              {label(r.state)}
                              {r.events.map((link) => (
                                <a key={link} href={link} target="_blank" rel="noreferrer">
                                  {label(link.includes('/actions/') ? 'failure' : 'release')} ·{' '}
                                  {decodeURIComponent(link.split('/').pop()!)} ↗
                                </a>
                              ))}
                              {r.delivery && <small>{label(r.delivery)}</small>}
                            </div>
                          </article>
                        ))}
                      </>
                    )}
                    {pod && page === 'settings' && (
                      <form
                        onSubmit={(e) => {
                          e.preventDefault();
                          const minutes = Number(new FormData(e.currentTarget).get('minutes'));
                          void act(async () => {
                            await http.put(url, null, { params: { paused: !pod.next, minutes } });
                            setScreen('activity');
                          });
                        }}
                      >
                        <button
                          type="button"
                          className="pod-row"
                          onClick={() => {
                            setAvatar(pod.avatar);
                            visit('profile');
                          }}
                        >
                          <PodAvatar value={pod.avatar} />
                          <span>
                            {pod.name}
                            <small>{label('profile')}</small>
                          </span>
                          <EditIcon size={18} />
                        </button>
                        {pod.repo && (
                          <>
                            <strong>
                              {pod.repo} · {pod.workflow}
                            </strong>
                            <small>
                              {next(pod)} · {Intl.DateTimeFormat().resolvedOptions().timeZone}
                            </small>
                            <label>
                              {label('minutes')}
                              <input
                                className="dialog-input"
                                name="minutes"
                                type="number"
                                required
                                min={1}
                                max={10080}
                                defaultValue={pod.minutes}
                              />
                            </label>
                            <button className="dialog-btn dialog-btn--primary" disabled={busy}>
                              {label('save')}
                            </button>
                            <small>{label('help')}</small>
                          </>
                        )}
                        <button
                          type="button"
                          className="dialog-btn"
                          disabled={busy}
                          onClick={() => {
                            if (window.confirm(label('confirm')))
                              void act(async () => {
                                await http.delete(url);
                                setScreen('list');
                              });
                          }}
                        >
                          {label('delete')}
                        </button>
                      </form>
                    )}
                  </main>
                  {page !== 'settings' && (
                    <footer>
                      {editing && (
                        <button form="pod-editor" className="dialog-btn dialog-btn--primary" disabled={busy}>
                          {label(page === 'create' ? 'create' : 'save')}
                        </button>
                      )}
                      {page === 'list' && (
                        <button className="dialog-btn dialog-btn--primary" onClick={create}>
                          <PlusIcon size={18} />
                          {label('newPod')}
                        </button>
                      )}
                      {page === 'activity' && pod && (
                        <>
                          <button
                            className="dialog-btn dialog-btn--primary"
                            disabled={busy || pod.runs[0]?.state === 'queued'}
                            onClick={() =>
                              void act(async () => {
                                const key = keys.current.get(pod.id) ?? crypto.randomUUID();
                                keys.current.set(pod.id, key);
                                await http.post(url + '/run/' + key);
                                keys.current.delete(pod.id);
                              })
                            }
                          >
                            <PlayIcon size={16} />
                            {label('run')}
                          </button>
                          <button
                            className="dialog-btn"
                            disabled={busy}
                            onClick={() =>
                              void act(() =>
                                http.put(url, null, { params: { paused: !!pod.next, minutes: pod.minutes } }),
                              )
                            }
                          >
                            {label(pod.next ? 'pause' : 'resume')}
                          </button>
                        </>
                      )}
                    </footer>
                  )}
                </>
              )}
            </section>
          </dialog>,
          document.body,
        )}
    </>
  );
}
