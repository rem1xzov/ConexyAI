import { samePodSnapshot } from '../hooks/podConversationRefresh';
import { PodGitHubCheck } from './PodGitHubCheck';
import { PersonalPod } from './PersonalPod';
import { useEffect, useRef, useState } from 'react';
import { createPortal } from 'react-dom';
import { isAxiosError } from 'axios';
import { useTranslation } from 'react-i18next';
import http from '../api/client';
import type { ReleasePod } from '../types/pods';
import { AvatarPicker, PodAvatar } from './PodAvatar';
import { DEFAULT_POD_AVATAR } from './PodAvatarModel';
import {
  AlertCircleIcon,
  CalendarIcon,
  CheckSquareIcon,
  ChevronLeftIcon,
  ChevronRightIcon,
  ClockIcon,
  CloseIcon,
  EditIcon,
  GearIcon,
  GitHubIcon,
  LightbulbIcon,
  PlayIcon,
  PlusIcon,
  TrashIcon,
} from './Icons';

type Screen = 'list' | 'chat' | 'activity' | 'create' | 'profile' | 'settings';

interface PodsProps {
  enabled: boolean;
  target?: string;
  clearTarget?: () => void;
  onPlanRequired: () => void;
}

export function Pods({ enabled, target, clearTarget, onPlanRequired }: PodsProps) {
  const { t, i18n } = useTranslation();
  const [screen, setScreen] = useState<Screen>('list');
  const [selected, select] = useState('');
  const [personal, setPersonal] = useState(true);
  const [avatar, setAvatar] = useState(DEFAULT_POD_AVATAR);
  const [avatarName, setAvatarName] = useState('Pod');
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
  const kindLabel = (kind: string) =>
    label(
      kind === 'task'
        ? 'kindTask'
        : kind === 'call'
          ? 'kindCall'
          : kind === 'reminder'
            ? 'kindReminder'
            : 'kindChat',
    );
  const pod = pods.find((p) => p.id === selected);
  const page = !pod && screen !== 'create' ? 'list' : screen;
  const url = '/pods/' + selected;
  const inChat = page === 'chat';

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
    if (!target) return;
    if (!enabled) {
      clearTarget?.();
      onPlanRequired();
      return;
    }
    select(target.split(':')[1]);
    setScreen(target.endsWith(':github-checks') ? 'activity' : 'chat');
    setOpen(true);
  }, [target, enabled]);

  useEffect(() => {
    if (enabled || !open) return;
    close();
    if (!target) onPlanRequired();
  }, [enabled, open]);
  async function refresh() {
    const n = ++version.current;
    try {
      const result = await http.get<ReleasePod[]>('/pods');
      if (n === version.current) {
        setPods((previous) => samePodSnapshot(previous, result.data) ? previous : result.data);
        setLoaded(true);
      }
    } catch (e) {
      if (n !== version.current) return;
      if (isAxiosError(e) && e.response?.status === 403 && e.response.data?.code === 'pods_plan') {
        close();
        onPlanRequired();
        return;
      }
      setError(true);
    }
  }
  useEffect(() => {
    if (!enabled || !open) return;
    if (!dialog.current?.open) dialog.current?.showModal();
    let timer: number | undefined;
    let stopped = false;
    async function poll() {
      if (stopped || document.hidden) return;
      await refresh();
      if (!stopped && !document.hidden) timer = window.setTimeout(poll, inChat ? 15000 : 5000);
    }
    function visibility() {
      window.clearTimeout(timer);
      if (!document.hidden) void poll();
    }
    document.addEventListener('visibilitychange', visibility);
    void poll();
    return () => {
      stopped = true;
      ++version.current;
      window.clearTimeout(timer);
      document.removeEventListener('visibilitychange', visibility);
    };
  }, [enabled, open, inChat]);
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
    setAvatar(DEFAULT_POD_AVATAR);
    setAvatarName('Pod');
    visit('create', '');
  }
  function back() {
    if (page === 'list') close();
    else visit(page === 'create' || page === 'chat' ? 'list' : 'chat');
  }
  const editing = page === 'profile' || page === 'create';
  const next = (p: ReleasePod) =>
    p.next && !p.backgroundPaused ? label('next') + ' ' + date(p.next) : label('paused');
  const meta = (p: ReleasePod) => {
    if (p.repo) {
      return [
        p.runs[0] ? label(p.runs[0].state) : null,
        p.nextReminder ? label('schedule') + ' — ' + date(p.nextReminder) : p.next ? next(p) : label('paused'),
      ].filter(Boolean) as string[];
    }
    return [
      p.lastMessage ? kindLabel(p.lastMessage.kind) + ' — ' + date(p.lastMessage.created) : null,
      p.nextReminder ? label('schedule') + ' — ' + date(p.nextReminder) : null,
      p.backgroundPaused ? label('paused') : null,
    ].filter(Boolean) as string[];
  };
  return (
    <>
      <button
        type="button"
        className="new-chat pod-launch"
        onClick={() => enabled ? visit('list', '') : onPlanRequired()}
      >
        <PodAvatar value={DEFAULT_POD_AVATAR} size={28} animated />
        <span>Pods</span>
        {!enabled && <span className="pod-launch__plan">Max / Ultra</span>}
      </button>
      {enabled && open &&
        createPortal(
          <dialog
            className="pod-window"
            data-screen={page}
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
                  focusCheckId={target?.endsWith(':github-chat') ? target.split(':')[2] : undefined}
                  back={back}
                  profile={() => {
                    setAvatar(pod.avatar);
                    setAvatarName(pod.name);
                    visit('profile');
                  }}
                  releases={() => visit('activity')}
                  settings={() => visit('settings')}
                />
              ) : (
                <>
                  <header className="pod-head">
                    <button
                      className="pod-round"
                      aria-label={label(page === 'list' ? 'close' : 'back')}
                      onClick={back}
                    >
                      {page === 'list' ? <CloseIcon size={20} /> : <ChevronLeftIcon size={22} />}
                    </button>
                    <h2 id="pod-title">
                      {page === 'list' ? (
                        'Pods'
                      ) : page === 'activity' && pod ? (
                        <button
                          className="pod-identity"
                          onClick={() => {
                            setAvatar(pod.avatar);
                            setAvatarName(pod.name);
                            visit('profile');
                          }}
                          aria-label={label('profile')}
                        >
                          <PodAvatar value={pod.avatar} size={34} />
                          <span className="pod-name">{pod.name}</span>
                        </button>
                      ) : (
                        label(page === 'create' ? 'newPod' : page)
                      )}
                    </h2>
                    {page === 'activity' && pod?.repo && (
                      <button
                        className="pod-round"
                        aria-label={label('settings')}
                        onClick={() => visit('settings')}
                      >
                        <GearIcon size={19} />
                      </button>
                    )}
                  </header>
                  {error && (
                    <div className="pod-alert" role="alert">
                      <AlertCircleIcon size={17} />
                      <span>{label('problem')}</span>
                      <button
                        type="button"
                        className="pod-link"
                        onClick={() => {
                          setError(false);
                          void refresh();
                        }}
                      >
                        {label('retryShort')}
                      </button>
                    </div>
                  )}
                  <main className={'pod-main pod-main--' + page}>
                    {page === 'list' && (
                      <>
                        {!loaded && !error && (
                          <div className="pod-loading" role="status">
                            <span className="pod-spinner" aria-hidden="true" />
                            <span>{label('loading')}</span>
                          </div>
                        )}
                        {loaded && !pods.length && (
                          <div className="pod-empty-hero">
                            <div className="pod-aura">
                              <PodAvatar value={DEFAULT_POD_AVATAR} size={112} />
                            </div>
                            <h3>{label('emptyTitle')}</h3>
                            <p>{label('emptyText')}</p>
                            <div className="pod-features">
                              <span className="pod-feature">
                                <LightbulbIcon size={15} />
                                {label('featureMemory')}
                              </span>
                              <span className="pod-feature">
                                <CheckSquareIcon size={15} />
                                {label('featureTasks')}
                              </span>
                              <span className="pod-feature">
                                <CalendarIcon size={15} />
                                {label('featureReminders')}
                              </span>
                            </div>
                          </div>
                        )}
                        {loaded && pods.length > 0 && (
                          <>
                            <div className="pod-list-head">
                              <span>{label('myPods')}</span>
                              <span className="pod-count">{pods.length}</span>
                            </div>
                            <div className="pod-list">
                              {pods.map((p) => {
                                const lines = meta(p);
                                return (
                                  <button
                                    key={p.id}
                                    className="pod-card"
                                    onClick={() => visit('chat', p.id)}
                                  >
                                    <span className="pod-card__avatar">
                                      <PodAvatar value={p.avatar} size={44} />
                                    </span>
                                    <span className="pod-card__body">
                                      <span className="pod-card__title">
                                        <strong>{p.name}</strong>
                                        {p.repo && (
                                          <span className="pod-badge pod-badge--soft">
                                            <GitHubIcon size={12} />
                                            GitHub
                                          </span>
                                        )}
                                      </span>
                                      <span className="pod-card__sub">
                                        {p.repo ? p.repo + ' / ' + p.workflow : label('personal')}
                                      </span>
                                      {lines.length > 0 ? (
                                        <span className="pod-card__meta">
                                          {lines.map((line, i) => (
                                            <span key={i}>{line}</span>
                                          ))}
                                        </span>
                                      ) : (
                                        <span className="pod-card__meta">{label('ready')}</span>
                                      )}
                                    </span>
                                    <span className="pod-card__chevron" aria-hidden="true">
                                      <ChevronRightIcon size={18} />
                                    </span>
                                  </button>
                                );
                              })}
                            </div>
                          </>
                        )}
                      </>
                    )}
                    {editing && (
                      <form
                        id="pod-editor"
                        key={page}
                        className="pod-form pod-editor"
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
                        {page === 'create' && (
                          <>
                            <p className="pod-intro">{label('createIntro')}</p>
                            <div className="pod-segment" role="group" aria-label={label('type')}>
                              {['personal', 'template'].map((k, i) => (
                                <button
                                  type="button"
                                  key={k}
                                  className="pod-segment__btn"
                                  aria-pressed={personal === (i === 0)}
                                  onClick={() => setPersonal(i === 0)}
                                >
                                  {label(k)}
                                </button>
                              ))}
                            </div>
                          </>
                        )}
                        {page === 'profile' && <p className="pod-intro">{label('profileIntro')}</p>}
                        <AvatarPicker value={avatar} change={setAvatar} name={avatarName.trim()} />
                        <label className="pod-field">
                          <span className="pod-field__label">{label('name')}</span>
                          <input
                            name="name"
                            required
                            maxLength={80}
                            autoComplete="off"
                            placeholder={label('namePlaceholder')}
                            value={avatarName}
                            onChange={(e) => setAvatarName(e.target.value)}
                          />
                        </label>
                        {page === 'create' && !personal && (
                          <>
                            <div className="pod-grid2">
                              <label className="pod-field">
                                <span className="pod-field__label">GitHub</span>
                                <input
                                  name="repo"
                                  required
                                  placeholder="owner/repo"
                                  autoCapitalize="none"
                                  autoCorrect="off"
                                  spellCheck={false}
                                />
                              </label>
                              <label className="pod-field">
                                <span className="pod-field__label">Workflow</span>
                                <input
                                  name="workflow"
                                  required
                                  placeholder="build.yml"
                                  autoCapitalize="none"
                                  autoCorrect="off"
                                  spellCheck={false}
                                />
                              </label>
                            </div>
                            <label className="pod-field">
                              <span className="pod-field__label">{label('minutes')}</span>
                              <input
                                name="minutes"
                                type="number"
                                min={1}
                                max={10080}
                                required
                                defaultValue={60}
                              />
                            </label>
                            <p className="pod-hint">
                              <LightbulbIcon size={15} />
                              <span>{label('help')}</span>
                            </p>
                          </>
                        )}
                      </form>
                    )}
                    {pod && page === 'activity' && (
                      <div className="pod-activity">
                        {pod.repo && <div className="pod-activity__head">
                          <span className="pod-badge pod-badge--soft">
                            <GitHubIcon size={13} />
                            {pod.repo}
                          </span>
                          <strong>{pod.workflow}</strong>
                          <span className="pod-meta">{next(pod)}</span>
                        </div>}
                        <PodGitHubCheck key={pod.id} pod={pod}
                          focusCheckId={target?.endsWith(':github-checks') ? target.split(':')[2] : undefined} />
                        {pod.repo && !pod.runs.length && (
                          <div className="pod-empty">
                            <span className="pod-empty__icon">
                              <PlayIcon size={22} />
                            </span>
                            <p>{label('first')}</p>
                          </div>
                        )}
                        {pod.runs.map((r) => (
                          <article key={r.id} className="pod-run">
                            <div className="pod-run__top">
                              <span className="pod-run__state">{label(r.state)}</span>
                              <small>
                                {date(r.created)} · {label(r.manual ? 'manual' : 'timer')}
                              </small>
                            </div>
                            <div className="pod-run__links">
                              {r.events.map((link) => (
                                <a key={link} href={link} target="_blank" rel="noreferrer">
                                  {label(link.includes('/actions/') ? 'failure' : 'release')} ·{' '}
                                  {decodeURIComponent(link.split('/').pop()!)} ↗
                                </a>
                              ))}
                            </div>
                            {r.delivery && <small>{label(r.delivery)}</small>}
                          </article>
                        ))}
                      </div>
                    )}
                    {pod && page === 'settings' && (
                      <form
                        className="pod-form pod-settings"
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
                          className="pod-profile-row"
                          onClick={() => {
                            setAvatar(pod.avatar);
                            setAvatarName(pod.name);
                            visit('profile');
                          }}
                        >
                          <PodAvatar value={pod.avatar} size={48} />
                          <span className="pod-profile-row__text">
                            <strong>{pod.name}</strong>
                            <small>{label('profile')}</small>
                          </span>
                          <EditIcon size={18} />
                        </button>
                        {pod.repo && (
                          <>
                            <section className="pod-panel">
                              <div className="pod-panel__head">
                                <span className="pod-panel__icon">
                                  <GitHubIcon size={18} />
                                </span>
                                <div className="pod-panel__title">
                                  <strong>{pod.repo}</strong>
                                  <small>{pod.workflow}</small>
                                </div>
                              </div>
                              <p className="pod-hint">
                                <ClockIcon size={15} />
                                <span>
                                  {next(pod)} · {Intl.DateTimeFormat().resolvedOptions().timeZone}
                                </span>
                              </p>
                              <label className="pod-field">
                                <span className="pod-field__label">{label('minutes')}</span>
                                <input
                                  name="minutes"
                                  type="number"
                                  required
                                  min={1}
                                  max={10080}
                                  defaultValue={pod.minutes}
                                />
                              </label>
                              <p className="pod-hint">
                                <LightbulbIcon size={15} />
                                <span>{label('help')}</span>
                              </p>
                              <button
                                className="pod-btn pod-btn--primary pod-btn--block"
                                disabled={busy}
                              >
                                {label('save')}
                              </button>
                            </section>
                          </>
                        )}
                        <section className="pod-panel pod-panel--danger">
                          <div className="pod-panel__head">
                            <span className="pod-panel__icon">
                              <TrashIcon size={18} />
                            </span>
                            <div className="pod-panel__title">
                              <strong>{label('delete')}</strong>
                              <small>{label('deleteHint')}</small>
                            </div>
                          </div>
                          <button
                            type="button"
                            className="pod-btn pod-btn--danger pod-btn--block"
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
                        </section>
                      </form>
                    )}
                  </main>
                  {page !== 'settings' && (page !== 'activity' || pod?.repo) && (
                    <footer className="pod-footer">
                      {editing && (
                        <button
                          form="pod-editor"
                          className="pod-btn pod-btn--primary pod-btn--block"
                          disabled={busy}
                        >
                          {label(page === 'create' ? (personal ? 'createPersonal' : 'create') : 'save')}
                        </button>
                      )}
                      {page === 'list' && (
                        <button
                          className="pod-btn pod-btn--primary pod-btn--block"
                          onClick={create}
                        >
                          <PlusIcon size={18} />
                          {label('newPod')}
                        </button>
                      )}
                      {page === 'activity' && pod && (
                        <>
                          <button
                            className="pod-btn pod-btn--primary"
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
                            className="pod-btn pod-btn--ghost"
                            disabled={busy}
                            onClick={() =>
                              void act(() =>
                                http.put(url, null, {
                                  params: { paused: !!pod.next, minutes: pod.minutes },
                                }),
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
