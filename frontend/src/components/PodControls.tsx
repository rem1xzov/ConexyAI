import { PodPrivacy } from './PodPrivacy';
import { isMobileApp, openExternalUrl } from '../utils/mobile';
import { googleAuthorizationUrl, setupLink } from '../utils/podCloudConnect';
import { saveBlobFile } from '../utils/download';
import { useState, useEffect } from 'react';
import { useTranslation } from 'react-i18next';
import type { PodConversation, PodSchedule } from '../types/pods';
import http from '../api/client';
import {
  CalendarIcon,
  CheckIcon,
  ClockIcon,
  DownloadIcon,
  EditIcon,
  FileIcon,
  GlobeIcon,
  LightbulbIcon,
  PauseIcon,
  PlayIcon,
  PlugIcon,
  TrashIcon,
} from './Icons';

interface Props {
  suggestion?: { prompt: string; minutes: number };
  applied: () => void;
  data: PodConversation;
  podId: string;
  view: string;
  url: string;
  refresh: () => Promise<void>;
  failed: () => void;
}

function localTime(time: number) {
  return new Date(time - new Date(time).getTimezoneOffset() * 60000).toISOString().slice(0, 16);
}

export function PodControls({ data, podId, view, url, refresh, failed, suggestion, applied }: Props) {
  const { t, i18n } = useTranslation();
  const l = (k: string) => t('pods.' + k);
  const [busy, setBusy] = useState(false);
  const [saved, setSaved] = useState(false);
  const [editing, edit] = useState<PodSchedule>();
  const [google, setGoogle] = useState<boolean | null>(null);
  const [setupOrigin, setSetupOrigin] = useState(location.origin);
  const [desktopSources, setDesktopSources] = useState<string[]>([]);
  const [memory, setMemory] = useState(data.pod.memory);
  const [revision, bump] = useState(0);
  const [confirmClear, setConfirmClear] = useState(false);
  const [repeat, setRepeat] = useState(false);
  const [resource, setResource] = useState('');
  const [key, setKey] = useState(crypto.randomUUID());
  const zone = Intl.DateTimeFormat().resolvedOptions().timeZone;
  useEffect(() => {
    if (view === 'plugins')
      void http
        .get('/pods/catalog')
        .then((r) => {
          setGoogle(Boolean(r.data.google));
          setSetupOrigin(r.data.setupOrigin || location.origin);
          setDesktopSources(Array.isArray(r.data.desktopSources) ? r.data.desktopSources : []);
        })
        .catch(failed);
  }, [view]);
  async function act(work: () => Promise<unknown>) {
    setBusy(true);
    setSaved(false);
    try {
      await work();
      await refresh();
      setSaved(true);
    } catch {
      failed();
    } finally {
      setBusy(false);
    }
  }
  const done = saved ? (
    <span className="pod-saved" role="status">
      <CheckIcon size={15} />
      {l('saved')}
    </span>
  ) : null;
  if (view === 'memory')
    return (
      <div className="pod-form">
      <form
        className="pod-form"
        onChange={() => setSaved(false)}
        onSubmit={(e) => {
          e.preventDefault();
          const f = new FormData(e.currentTarget);
          void act(() =>
            http.put(url + '/memory', {
              memory,
              instructions: f.get('instructions'),
              memoryOff: !f.has('enabled'),
              autoMemory: f.has('autoMemory'),
            }),
          );
        }}
      >
        <section className="pod-panel">
          <label className="pod-field">
            <span className="pod-field__label">{l('instructions')}</span>
            <textarea
              name="instructions"
              rows={4}
              maxLength={4000}
              placeholder={l('instructionsPlaceholder')}
              defaultValue={data.pod.instructions}
            />
          </label>
          <p className="pod-hint">
            <LightbulbIcon size={15} />
            <span>{l('instructionsHint')}</span>
          </p>
        </section>
        <section className="pod-panel">
          <div className="pod-panel__head">
            <span className="pod-panel__icon">
              <LightbulbIcon size={18} />
            </span>
            <div className="pod-panel__title">
              <strong>{l('memory')}</strong>
              <small>{l('memoryHint')}</small>
            </div>
          </div>
          <label className="pod-check-row">
            <input type="checkbox" name="enabled" defaultChecked={!data.pod.memoryOff} />
            <span>{l('remember')}</span>
          </label>
          <label className="pod-check-row">
            <input type="checkbox" name="autoMemory" defaultChecked={data.pod.autoMemory} />
            <span>Автоматически добавлять факты и предпочтения из моих сообщений в заметки этого Pod</span>
          </label>
          <label className="pod-field">
            <span className="pod-field__label">{l('memory')}</span>
            <textarea
              rows={7}
              maxLength={8000}
              value={memory}
              placeholder={l('memoryPlaceholder')}
              onChange={(e) => setMemory(e.target.value)}
            />
          </label>
          <div className="pod-actions-row">
            <button
              type="button"
              className="pod-chip"
              onClick={() =>
                void saveBlobFile(new Blob([memory], { type: 'text/plain' }), 'pod-memory.txt').then(
                  (r) => {
                    if (!r.ok) failed();
                  },
                )
              }
            >
              <DownloadIcon size={15} />
              {l('export')}
            </button>
            {confirmClear ? (
              <>
                <span className="pod-meta">{l('memoryClearConfirm')}</span>
                <button type="button" className="pod-chip" disabled={busy} onClick={() =>
                  void act(async () => {
                    await http.delete(url + '/memory');
                    setMemory('');
                    bump(x=>x+1);
                    setConfirmClear(false);
                  })
                }>{l('memoryClearNow')}</button>
                <button type="button" className="pod-chip" disabled={busy} onClick={() => setConfirmClear(false)}>{l('githubCheck.dismiss')}</button>
              </>
            ) : (
              <button type="button" className="pod-chip" disabled={busy}
                onClick={() => setConfirmClear(true)}>
                <TrashIcon size={15} />{l('clear')}
              </button>
            )}
          </div>
        </section>
        <div className="pod-form__footer">
          <button className="pod-btn pod-btn--primary pod-btn--block" disabled={busy}>
            {l('save')}
          </button>
          {done}
        </div>
      </form>
      <PodPrivacy url={url} key={url} reset={revision} />
      </div>
    );
  function connect(source: string) {
    if (isMobileApp() || setupOrigin !== location.origin) {
      // The OAuth session + per-tab state must live on Google's registered HTTPS callback origin,
      // not on the Capacitor WebView or a different Conexy domain alias. No credentials in this URL.
      const link = setupLink(podId, setupOrigin);
      if (isMobileApp()) openExternalUrl(link);
      else window.location.assign(link);
      return;
    }
    void act(async () => {
      const r = await http.post(url + '/sources/' + source, null, { params: { resource } });
      window.location.assign(googleAuthorizationUrl(r.data.url, podId));
    });
  }
  if (view === 'plugins')
    return (
      <div className="pod-controls__stack">
        <div className={'pod-notice' + (google === false ? ' pod-notice--warn' : '')}>
          <PlugIcon size={17} />
          <span>
            {google === null ? l('checkingSources') : google ? l(isMobileApp() ? 'cloudMobile' : 'cloudReady') : l('cloudUnavailable')}
          </span>
        </div>
        {['gmail', 'calendar', 'docs'].map((source) => {
          const g = data.grants.find((item) => item.source === source);
          const fromDesktop = desktopSources.includes(source);
          const icon =
            source === 'gmail' ? (
              <GlobeIcon size={18} />
            ) : source === 'calendar' ? (
              <CalendarIcon size={18} />
            ) : (
              <FileIcon size={18} />
            );
          return (
            <section className="pod-panel" key={source}>
              <div className="pod-panel__head">
                <span className="pod-panel__icon">{icon}</span>
                <div className="pod-panel__title">
                  <strong>{l(source)}</strong>
                  <small>{l(source + 'Hint')}</small>
                </div>
                {g && (
                  <span className={'pod-badge' + (g.account && !g.account.startsWith('?') && !g.needsReconnect ? ' pod-badge--ok' : '')}>
                    {g.needsReconnect ? l('reconnectNeeded') : !g.account ? l('waiting') : g.account.startsWith('?') ? l('verifyAccount') : l('viaCloud')}
                  </span>
                )}
                {!g && fromDesktop && (
                  <span className="pod-badge pod-badge--ok">{l('viaDesktop')}</span>
                )}
              </div>
              {g ? (
                <>
                  <div className="pod-source__account">
                    <span>{g.account.replace(/^\?/, '') || l('waiting')}</span>
                    <small>{g.needsReconnect ? l('reconnectHelp') : g.resource}</small>
                  </div>
                  <div className="pod-actions-row">
                    {!g.account && google && (
                      <button type="button" className="pod-btn pod-btn--primary pod-btn--sm" disabled={busy}
                        onClick={() => connect(source)}>{l('restartConnection')}</button>
                    )}
                    {g.account.startsWith('?') && (
                      <button
                        type="button"
                        className="pod-btn pod-btn--primary pod-btn--sm"
                        disabled={busy}
                        onClick={() => void act(() => http.put(url + '/grants/' + g.id))}
                      >
                        {l('enable')}
                      </button>
                    )}
                    <button
                      type="button"
                      className="pod-btn pod-btn--ghost pod-btn--sm"
                      disabled={busy}
                      onClick={() => void act(() => http.delete(url + '/grants/' + g.id))}
                    >
                      {l('revoke')}
                    </button>
                  </div>
                </>
              ) : google ? (
                <>
                  {source === 'docs' && (
                    <label className="pod-field">
                      <span className="pod-field__label">{l('docId')}</span>
                      <input
                        placeholder={l('docId')}
                        value={resource}
                        onChange={(e) => setResource(e.target.value)}
                      />
                    </label>
                  )}
                  <div className="pod-actions-row">
                    <button
                      type="button"
                      className="pod-btn pod-btn--primary pod-btn--sm"
                      disabled={busy}
                      onClick={() => connect(source)}
                    >
                      <PlugIcon size={15} />
                      {l(isMobileApp() ? 'connectBrowser' : 'connectCloud')}
                    </button>
                  </div>
                </>
              ) : null}
            </section>
          );
        })}
        {done}
      </div>
    );
  const availableGrants = data.grants.filter(g => !g.needsReconnect && g.account && !g.account.startsWith('?'));
  const missingSource = (id?: string) => !!id && !availableGrants.some(g => g.id === id);
  return (
    <div className="pod-controls__stack">
      <div className="pod-schedule-head">
        <div className="pod-panel__title">
          <strong>{l('scheduleTitle')}</strong>
          <small>{l('backgroundHint')}</small>
        </div>
        <button
          type="button"
          className="pod-btn pod-btn--ghost pod-btn--sm"
          disabled={busy}
          onClick={() =>
            void act(() =>
              http.put(url + '/background', null, { params: { paused: !data.pod.backgroundPaused } }),
            )
          }
        >
          {data.pod.backgroundPaused ? <PlayIcon size={15} /> : <PauseIcon size={15} />}
          {l(data.pod.backgroundPaused ? 'resumeAll' : 'pauseAll')}
        </button>
      </div>
      {data.schedules.length > 0 ? (
        <div className="pod-schedule-list">
          {data.schedules.map((s) => (
            <article className="pod-schedule-card" key={s.id}>
              <div className="pod-schedule-card__head">
                <span className="pod-panel__icon">
                  <CalendarIcon size={18} />
                </span>
                <div className="pod-panel__title">
                  <strong>{s.prompt}</strong>
                  <small>
                    {new Date(s.next).toLocaleString(i18n.language, {
                      dateStyle: 'short',
                      timeStyle: 'short',
                      timeZone: s.zone,
                    })}{' '}
                    · {s.zone} · {s.minutes ? s.minutes + ' ' + l('minutes') : l('once')}
                  </small>
                </div>
                {s.paused && <span className="pod-badge">{l('paused')}</span>}
              </div>
              {missingSource(s.grantId) && <small className="pod-hint">{l('scheduleSourceMissing')}</small>}
              <div className="pod-actions-row">
                <button
                  type="button"
                  className="pod-chip"
                  onClick={() => {
                    edit(s);
                    setRepeat(!!s.minutes);
                  }}
                >
                  <EditIcon size={15} />
                  {l('edit')}
                </button>
                {[s.paused ? 'resume' : 'pause', 'now', 'delete'].map((a) => (
                  <button
                    type="button"
                    key={a}
                    className="pod-chip"
                    disabled={busy || ((a === 'now' || a === 'resume') && missingSource(s.grantId)) || (a === 'now' && (s.paused || data.pod.backgroundPaused))}
                    onClick={() => void act(() => http.post(url + '/schedules/' + s.id + '/' + a))}
                  >
                    {a === 'delete' ? (
                      <TrashIcon size={15} />
                    ) : a === 'pause' ? (
                      <PauseIcon size={14} />
                    ) : (
                      <PlayIcon size={14} />
                    )}
                    {l(a)}
                  </button>
                ))}
              </div>
            </article>
          ))}
        </div>
      ) : (
        <div className="pod-schedule-empty">
          <span className="pod-panel__icon">
            <CalendarIcon size={18} />
          </span>
          <span>
            <strong>{l('noSchedules')}</strong>
            <small>{l('noSchedulesHint')}</small>
          </span>
        </div>
      )}
      <form
        key={editing?.id ?? key}
        className="pod-form pod-panel pod-schedule-form"
        onChange={() => setSaved(false)}
        onSubmit={(e) => {
          e.preventDefault();
          const f = new FormData(e.currentTarget);
          void act(async () => {
            await http.put(url + '/schedules/' + (editing?.id ?? key), {
              prompt: f.get('prompt'),
              zone,
              next: new Date(String(f.get('next'))).toISOString(),
              minutes: repeat ? Number(f.get('minutes')) : 0,
              grantId: f.get('source') === 'history' ? null : f.get('source') || null,
            });
            applied();
            edit(undefined);
            setRepeat(false);
            setKey(crypto.randomUUID());
          });
        }}
      >
        <div className="pod-panel__head">
          <span className="pod-panel__icon">
            {editing ? <EditIcon size={18} /> : <ClockIcon size={18} />}
          </span>
          <div className="pod-panel__title">
            <strong>{l(editing ? 'editReminder' : 'newReminder')}</strong>
          </div>
        </div>
        <div className="pod-segment" role="group" aria-label={l('schedule')}>
          {['once', 'repeat'].map((k, i) => (
            <button
              type="button"
              key={k}
              className="pod-segment__btn"
              aria-pressed={repeat === (i === 1)}
              onClick={() => setRepeat(i === 1)}
            >
              {l(k)}
            </button>
          ))}
        </div>
        <label className="pod-field">
          <span className="pod-field__label">{l(repeat ? 'summary' : 'reminder')}</span>
          <textarea
            name="prompt"
            required
            maxLength={4000}
            rows={3}
            placeholder={l('reminderPlaceholder')}
            defaultValue={editing?.prompt ?? suggestion?.prompt}
          />
        </label>
        <label className="pod-field">
          <span className="pod-field__label">
            {l('when')}
            <small className="pod-field__hint">{zone}</small>
          </span>
          <input
            name="next"
            type="datetime-local"
            required
            min={localTime(Date.now() + 60000)}
            defaultValue={localTime(
              editing
                ? Date.parse(editing.next)
                : Date.now() + Math.min(suggestion?.minutes ?? 60, 2628000) * 60000 + 59000,
            )}
          />
        </label>
        {repeat && (
          <>
            <label className="pod-field">
              <span className="pod-field__label">{l('interval')}</span>
              <input
                type="number"
                name="minutes"
                min={15}
                max={525600}
                defaultValue={editing?.minutes || 1440}
                required
              />
            </label>
            {(availableGrants.length > 0 || editing?.grantId) && (
              <label className="pod-field">
                <span className="pod-field__label">{l('source')}</span>
                <select name="source" defaultValue={missingSource(editing?.grantId) ? '' : editing?.grantId ?? 'history'} required>
                  {missingSource(editing?.grantId) && <option value="" disabled>{l('scheduleSourceMissing')}</option>}
                  <option value="history">{l('history')}</option>
                  {availableGrants.map((g) => (
                    <option key={g.id} value={g.id}>
                      {g.source} · {g.resource}
                    </option>
                  ))}
                </select>
              </label>
            )}
          </>
        )}
        <p className="pod-hint">
          <LightbulbIcon size={15} />
          <span>{l('recipient')}</span>
        </p>
        <div className="pod-form__footer">
          <button disabled={busy} className="pod-btn pod-btn--primary pod-btn--block">
            {l(editing ? 'save' : 'createReminder')}
          </button>
          {done}
        </div>
      </form>
    </div>
  );
}
