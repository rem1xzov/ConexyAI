import { useEffect, useRef, useState } from 'react';
import { isAxiosError } from 'axios';
import { useTranslation } from 'react-i18next';
import http from '../api/client';
import type { ReleasePod, GitHubCheck } from '../types/pods';
import { ClockIcon, GitHubIcon } from './Icons';
import './PodGitHubCheck.css';

type Binding = { repo: string; workflow: string };
type CheckList = { connected: boolean; binding?: Binding | null; checks: GitHubCheck[] };

export function PodGitHubResult({ check, url, cancel, busy = false }: {
  check: GitHubCheck; url: string; cancel?: () => void; busy?: boolean;
}) {
  const { t, i18n } = useTranslation();
  const l = (key: string) => t('pods.githubCheck.' + key);
  const [excerpt, setExcerpt] = useState<{ excerpt: string; truncated: boolean }>();
  const [loading, setLoading] = useState(false);
  const [error, setError] = useState(false);
  const link = workflowRunLink(check.runUrl);
  const date = new Date(check.checkedAt || check.due).toLocaleString(i18n.language, { dateStyle: 'short', timeStyle: 'short' });
  async function toggleLog() {
    if (excerpt) { setExcerpt(undefined); return; }
    setLoading(true);
    setError(false);
    try {
      const result = await http.get<{ excerpt: string; truncated: boolean }>(url + '/' + encodeURIComponent(check.id) + '/log', { timeout: 10000 });
      setExcerpt(result.data);
    } catch { setError(true); }
    finally { setLoading(false); }
  }
  return <div className="pod-github-result">
    <strong>{l('state.' + check.status)}</strong>
    <small>{date} · {check.repo} · {check.workflow}</small>
    {check.failureDetail && <small>{check.failureDetail}</small>}
    {check.status === 'failed' && check.delivery && <small>{l('delivery.' + check.delivery)}</small>}
    <div className="pod-github-result__actions">
      {check.status === 'queued' && cancel && <button className="pod-btn" disabled={busy} type="button" onClick={cancel}>{l('cancel')}</button>}
      {link && <a href={link} target="_blank" rel="noopener noreferrer">{l('openRun')}</a>}
      {check.status === 'failed' && <button className="pod-chip" type="button" disabled={loading} onClick={() => void toggleLog()} aria-expanded={!!excerpt}>{l(excerpt ? 'hideLog' : loading ? 'loading' : 'showLog')}</button>}
    </div>
    {error && <small role="status">{l('logUnavailable')}</small>}
    {excerpt && <><pre>{excerpt.excerpt}</pre>{excerpt.truncated && <small>{l('logTruncated')}</small>}</>}
  </div>;
}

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
  const { t } = useTranslation();
  const url = '/pods/' + encodeURIComponent(pod.id) + '/github-checks';
  const l = (key: string) => t('pods.githubCheck.' + key);
  const [data, setData] = useState<CheckList>();
  const [loadError, setLoadError] = useState(false);
  const [actionError, setActionError] = useState('');
  const [busy, setBusy] = useState(false);
  const [delay, setDelay] = useState('60');
  const [editBinding, setEditBinding] = useState(false);
  const [confirmRevoke, setConfirmRevoke] = useState(false);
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

  async function bind(binding?: Binding) {
    if (mutation.current) return;
    mutation.current = true;
    setBusy(true);
    setActionError('');
    try {
      if (binding) await http.put(url + '/binding', binding, { timeout: 10000 });
      else await http.delete(url + '/binding', { timeout: 10000 });
      setData(undefined);
      setEditBinding(false);
      setConfirmRevoke(false);
    } catch { setActionError('bindingError'); }
    finally {
      mutation.current = false;
      setBusy(false);
      setRefresh((n) => n + 1);
    }
  }

  const binding = data?.binding ?? null;
  async function act(check?: GitHubCheck) {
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
        if (!binding) return;
        const body = { ...binding, delayMinutes: Number(delay) };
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

  const queued = data?.checks.some((check) => check.status === 'queued');
  const validDelay = /^\d+$/.test(delay) && Number(delay) >= 1 && Number(delay) <= 10080;
  return (
    <section className="pod-panel pod-github-check" aria-label={l('title')}>
      <div className="pod-panel__head">
        <span className="pod-panel__icon"><GitHubIcon size={18} /></span>
        <div className="pod-panel__title"><strong>{l('title')}</strong><small>{binding ? binding.repo + ' · ' + binding.workflow : l('notBound')}</small></div>
      </div>
      <p className="pod-hint"><ClockIcon size={15} /><span>{l('help')}</span></p>
      {!data && !loadError && <p className="pod-meta" role="status">{l('loading')}</p>}
      {loadError && <p className="pod-meta" role="status">{l('loadError')}</p>}
      {data && !data.connected && <p className="pod-meta">{l('connect')}</p>}
      {data?.connected && !loadError && (
        <div className="pod-github-check__binding">
          <p className="pod-meta">{l('permission')}</p>
          {editBinding ? (
            <form className="pod-form" onSubmit={(event) => {
              event.preventDefault();
              const fields = new FormData(event.currentTarget);
              void bind({ repo: String(fields.get('repo') || '').trim(), workflow: String(fields.get('workflow') || '').trim() });
            }}>
              <label className="pod-field"><span className="pod-field__label">{l('repo')}</span>
                <input name="repo" required maxLength={201} placeholder="owner/repo" defaultValue={binding?.repo} />
              </label>
              <label className="pod-field"><span className="pod-field__label">{l('workflow')}</span>
                <input name="workflow" required maxLength={128} placeholder="build.yml" defaultValue={binding?.workflow} />
              </label>
              <div className="pod-github-result__actions">
                <button className="pod-btn pod-btn--primary" disabled={busy} type="submit">{l('grant')}</button>
                <button className="pod-chip" disabled={busy} type="button" onClick={() => setEditBinding(false)}>{l('dismiss')}</button>
              </div>
            </form>
          ) : confirmRevoke ? (
            <>
              <p className="pod-meta">{l('revokeHint')}</p>
              <div className="pod-github-result__actions">
                <button className="pod-btn" disabled={busy} type="button" onClick={() => void bind()}>{l('revoke')}</button>
                <button className="pod-chip" disabled={busy} type="button" onClick={() => setConfirmRevoke(false)}>{l('dismiss')}</button>
              </div>
            </>
          ) : (
            <div className="pod-github-result__actions">
              <button className="pod-chip" disabled={busy} type="button" onClick={() => setEditBinding(true)}>{l(binding ? 'editScope' : 'grant')}</button>
              {binding && <button className="pod-chip" disabled={busy} type="button" onClick={() => setConfirmRevoke(true)}>{l('revoke')}</button>}
            </div>
          )}
        </div>
      )}
      {data?.connected && binding && !editBinding && !confirmRevoke && !queued && !loadError && (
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
            return (
              <li key={check.id} className="pod-github-check__row"
                ref={check.id === focusCheckId ? focusedRow : undefined}
                tabIndex={check.id === focusCheckId ? -1 : undefined}>
                <PodGitHubResult check={check} url={url} busy={busy || loadError} cancel={() => void act(check)} />
              </li>
            );
          })}
        </ul>
      )}
    </section>
  );
}
