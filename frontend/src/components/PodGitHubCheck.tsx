import { useEffect, useRef, useState } from 'react';
import { isAxiosError } from 'axios';
import { useTranslation } from 'react-i18next';
import http from '../api/client';
import type { ReleasePod } from '../types/pods';
import { ClockIcon, GitHubIcon } from './Icons';
import './PodGitHubCheck.css';

type Status = 'queued' | 'failed' | 'success' | 'in_progress' | 'no_run' | 'other'
  | 'access' | 'unavailable' | 'cancelled' | 'plan';
type Check = {
  id: string;
  repo: string;
  workflow: string;
  due: string;
  checkedAt?: string;
  status: Status;
  runUrl?: string;
  failureDetail?: string;
  delivery?: 'pending' | 'sent' | 'off' | 'failed' | 'unknown';
};
type CheckList = { connected: boolean; checks: Check[] };

function workflowRunLink(value?: string) {
  if (!value) return null;
  try {
    const url = new URL(value);
    return url.origin === 'https://github.com' && /^\/[^/]+\/[^/]+\/actions\/runs\/\d+\/?$/.test(url.pathname)
      && !url.username && !url.password ? url.href : null;
  } catch {
    return null;
  }
}

export function PodGitHubCheck({ pod, focusCheckId }: { pod: ReleasePod; focusCheckId?: string }) {
  const { t, i18n } = useTranslation();
  const url = '/pods/' + encodeURIComponent(pod.id) + '/github-checks';
  const l = (key: string) => t('pods.githubCheck.' + key);
  const [data, setData] = useState<CheckList>();
  const [loadError, setLoadError] = useState(false);
  const [actionError, setActionError] = useState('');
  const [busy, setBusy] = useState(false);
  const [delay, setDelay] = useState('60');
  const [refresh, setRefresh] = useState(0);
  const attempt = useRef<{ payload: string; id: string }>();
  const loadingVersion = useRef(0);
  const mutation = useRef(false);
  const focusedRow = useRef<HTMLLIElement>(null);
  const didFocus = useRef('');
  useEffect(() => {
    if (!focusCheckId || !focusedRow.current || didFocus.current === focusCheckId) return;
    didFocus.current = focusCheckId;
    focusedRow.current.focus({ preventScroll: true });
    focusedRow.current.scrollIntoView({ block: 'nearest' });
  }, [focusCheckId, data]);

  useEffect(() => {
    const controller = new AbortController();
    let timer: number | undefined;
    async function poll() {
      const version = ++loadingVersion.current;
      try {
        const result = await http.get<CheckList>(url, { signal: controller.signal, timeout: 10000 });
        if (controller.signal.aborted || version !== loadingVersion.current) return;
        setData(result.data);
        setLoadError(false);
      } catch {
        if (!controller.signal.aborted && version === loadingVersion.current) setLoadError(true);
      } finally {
        if (!controller.signal.aborted) timer = window.setTimeout(poll, 5000);
      }
    }
    void poll();
    return () => {
      controller.abort();
      window.clearTimeout(timer);
    };
  }, [url, refresh]);

  async function act(check?: Check) {
    if (mutation.current) return;
    mutation.current = true;
    setBusy(true);
    setActionError('');
    try {
      if (check) {
        await http.delete(url + '/' + encodeURIComponent(check.id), { timeout: 10000 });
        setData((current) => current && { ...current, checks: current.checks.map((row) =>
          row.id === check.id ? { ...row, status: 'cancelled' } : row) });
      } else {
        const body = { repo: pod.repo, workflow: pod.workflow, delayMinutes: Number(delay) };
        const payload = JSON.stringify(body);
        if (attempt.current?.payload !== payload) attempt.current = { payload, id: crypto.randomUUID() };
        const id = attempt.current.id;
        await http.put(url + '/' + id, body, { timeout: 10000 });
        attempt.current = undefined;
        // Hold the Schedule button until server data arrives even on a slow reload.
        setData(undefined);
      }
      ++loadingVersion.current;
    } catch (e) {
      const status = isAxiosError(e) ? e.response?.status : undefined;
      if (status === 422) setActionError('connect');
      else if (status === 409) setActionError(check ? 'alreadyChecked' : 'activeExists');
      else setActionError('actionError');
    } finally {
      mutation.current = false;
      setBusy(false);
      setRefresh((n) => n + 1);
    }
  }

  const time = (value: string) => new Date(value).toLocaleString(i18n.language, { dateStyle: 'short', timeStyle: 'short' });
  const queued = data?.checks.some((check) => check.status === 'queued');
  const validDelay = /^\d+$/.test(delay) && Number(delay) >= 1 && Number(delay) <= 10080;
  return (
    <section className="pod-panel pod-github-check" aria-label={l('title')}>
      <div className="pod-panel__head">
        <span className="pod-panel__icon"><GitHubIcon size={18} /></span>
        <div className="pod-panel__title"><strong>{l('title')}</strong><small>{pod.repo} · {pod.workflow}</small></div>
      </div>
      <p className="pod-hint"><ClockIcon size={15} /><span>{l('help')}</span></p>
      {!data && !loadError && <p className="pod-meta" role="status">{l('loading')}</p>}
      {loadError && <p className="pod-meta" role="status">{l('loadError')}</p>}
      {data && !data.connected && <p className="pod-meta">{l('connect')}</p>}
      {data?.connected && !queued && !loadError && (
        <form className="pod-github-check__schedule" onSubmit={(event) => {
          event.preventDefault();
          if (validDelay) void act();
        }}>
          <label className="pod-field">
            <span className="pod-field__label">{l('delay')}</span>
            <input type="number" min={1} max={10080} step={1} required value={delay} onChange={(event) => setDelay(event.target.value)} />
          </label>
          <button type="submit" className="pod-btn pod-btn--primary" disabled={busy || !validDelay}>{l('schedule')}</button>
        </form>
      )}
      {actionError && <p className="pod-meta" role="alert">{l(actionError)}</p>}
      {!!data?.checks.length && (
        <ul className="pod-github-check__history" aria-label={l('history')}>
          {data.checks.map((check) => {
            const link = workflowRunLink(check.runUrl);
            return (
              <li key={check.id} className="pod-github-check__row"
                ref={check.id === focusCheckId ? focusedRow : undefined}
                tabIndex={check.id === focusCheckId ? -1 : undefined}>
                <div>
                  <strong>{l('state.' + check.status)}</strong>
                  <small>{time(check.checkedAt || check.due)}</small>
                  {check.repo !== pod.repo || check.workflow !== pod.workflow
                    ? <small>{check.repo} · {check.workflow}</small> : null}
                  {check.status === 'failed' && check.failureDetail && <small>{l('failureDetail')}: {check.failureDetail}</small>}
                  {check.status === 'failed' && check.delivery && <small>{l('delivery.' + check.delivery)}</small>}
                </div>
                {check.status === 'queued' && <button className="pod-btn" disabled={busy || loadError} type="button" onClick={() => void act(check)}>{l('cancel')}</button>}
                {link && <a className="pod-github-check__run" href={link} target="_blank" rel="noopener noreferrer">{l('openRun')}</a>}
              </li>
            );
          })}
        </ul>
      )}
    </section>
  );
}
