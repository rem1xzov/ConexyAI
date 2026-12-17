import { saveBlobFile } from '../utils/download';
import { useState, useEffect } from 'react';
import { useTranslation } from 'react-i18next';
import type { PodConversation, PodSchedule } from '../types/pods';
import http from '../api/client';

interface Props {
  suggestion?: { prompt: string; minutes: number };
  applied: () => void;
  data: PodConversation;
  view: string;
  url: string;
  refresh: () => Promise<void>;
  failed: () => void;
}

function localTime(time: number) {
  return new Date(time - new Date(time).getTimezoneOffset() * 60000).toISOString().slice(0, 16);
}

export function PodControls({ data, view, url, refresh, failed, suggestion, applied }: Props) {
  const { t, i18n } = useTranslation();
  const l = (k: string) => t('pods.' + k);
  const [busy, setBusy] = useState(false);
  const [saved, setSaved] = useState(false);
  const [editing, edit] = useState<PodSchedule>();
  const [google, setGoogle] = useState(false);
  const [memory, setMemory] = useState(data.pod.memory);
  const [repeat, setRepeat] = useState(false);
  const [resource, setResource] = useState('');
  const [key, setKey] = useState(crypto.randomUUID());
  const zone = Intl.DateTimeFormat().resolvedOptions().timeZone;
  useEffect(() => {
    if (view === 'plugins')
      void http
        .get('/pods/catalog')
        .then((r) => setGoogle(r.data.google))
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
  const done = saved && <small role="status">{l('saved')}</small>;
  if (view === 'memory')
    return (
      <form
        onChange={() => setSaved(false)}
        onSubmit={(e) => {
          e.preventDefault();
          const f = new FormData(e.currentTarget);
          void act(() =>
            http.put(url + '/memory', {
              memory,
              instructions: f.get('instructions'),
              memoryOff: !f.has('enabled'),
            }),
          );
        }}
      >
        <label>
          {l('instructions')}
          <textarea name="instructions" rows={4} maxLength={4000} defaultValue={data.pod.instructions} />
        </label>
        <label>
          <input type="checkbox" name="enabled" defaultChecked={!data.pod.memoryOff} /> {l('remember')}
        </label>
        <label>
          {l('memoryHint')}
          <textarea rows={7} maxLength={8000} value={memory} onChange={(e) => setMemory(e.target.value)} />
        </label>
        <div className="pod-tools">
          <button
            type="button"
            onClick={() =>
              void saveBlobFile(new Blob([memory], { type: 'text/plain' }), 'pod-memory.txt').then((r) => {
                if (!r.ok) failed();
              })
            }
          >
            {l('export')}
          </button>
          <button
            type="button"
            onClick={() => {
              setMemory('');
              setSaved(false);
            }}
          >
            {l('clear')}
          </button>
        </div>
        <button className="dialog-btn dialog-btn--primary" disabled={busy}>
          {l('save')}
        </button>
        {done}
      </form>
    );
  if (view === 'plugins')
    return (
      <>
        <p>{l(google ? 'readOnly' : 'noGoogle')}</p>
        {['gmail', 'calendar', 'docs'].map((source) => {
          const g = data.grants.find((item) => item.source === source);
          return (
            <div className="pod-turn" key={source}>
              <strong>{l(source)}</strong>
              <small>{l(source + 'Hint')}</small>
              {g ? (
                <>
                  <div>
                    {g.account.replace(/^\?/, '') || l('waiting')} · {g.resource}
                  </div>
                  {g.account.startsWith('?') && (
                    <button disabled={busy} onClick={() => void act(() => http.put(url + '/grants/' + g.id))}>
                      {l('enable')}
                    </button>
                  )}
                  <button
                    disabled={busy}
                    onClick={() => void act(() => http.delete(url + '/grants/' + g.id))}
                  >
                    {l('revoke')}
                  </button>
                </>
              ) : (
                google && (
                  <>
                    {source === 'docs' && (
                      <input
                        className="dialog-input"
                        placeholder={l('docId')}
                        value={resource}
                        onChange={(e) => setResource(e.target.value)}
                      />
                    )}
                    <button
                      disabled={busy}
                      onClick={() => {
                        const win = window.open('about:blank', '_blank');
                        if (win) win.opener = null;
                        void act(async () => {
                          const r = await http.post(url + '/sources/' + source, null, {
                            params: { resource },
                          });
                          if (win) win.location.href = r.data.url;
                          else window.location.assign(r.data.url);
                        });
                      }}
                    >
                      {l('connect')}
                    </button>
                  </>
                )
              )}
            </div>
          );
        })}
      </>
    );
  return (
    <>
      <button
        disabled={busy}
        onClick={() =>
          void act(() =>
            http.put(url + '/background', null, { params: { paused: !data.pod.backgroundPaused } }),
          )
        }
      >
        {l(data.pod.backgroundPaused ? 'resumeAll' : 'pauseAll')}
      </button>
      {data.schedules.map((s) => (
        <div key={s.id} className="pod-turn">
          <strong>{s.prompt}</strong>
          <small>
            {new Date(s.next).toLocaleString(i18n.language, { timeZone: s.zone })} · {s.zone} ·{' '}
            {s.minutes ? s.minutes + ' ' + l('minutes') : l('once')} {s.paused && l('paused')}
          </small>
          <div className="pod-tools">
            <button
              onClick={() => {
                edit(s);
                setRepeat(!!s.minutes);
              }}
            >
              {l('edit')}
            </button>
            {[s.paused ? 'resume' : 'pause', 'now', 'delete'].map((a) => (
              <button
                key={a}
                disabled={busy || (a === 'now' && (s.paused || data.pod.backgroundPaused))}
                onClick={() => void act(() => http.post(url + '/schedules/' + s.id + '/' + a))}
              >
                {l(a)}
              </button>
            ))}
          </div>
        </div>
      ))}
      <form
        key={editing?.id ?? key}
        onSubmit={(e) => {
          e.preventDefault();
          const f = new FormData(e.currentTarget);
          void act(async () => {
            await http.put(url + '/schedules/' + (editing?.id ?? key), {
              prompt: f.get('prompt'),
              zone,
              next: new Date(String(f.get('next'))).toISOString(),
              minutes: repeat ? Number(f.get('minutes')) : 0,
              grantId: f.get('source') || null,
            });
            applied();
            edit(undefined);
            setRepeat(false);
            setKey(crypto.randomUUID());
          });
        }}
      >
        <div className="pod-tabs">
          {['once', 'repeat'].map((k, i) => (
            <button
              type="button"
              key={k}
              aria-pressed={repeat === (i === 1)}
              onClick={() => setRepeat(i === 1)}
            >
              {l(k)}
            </button>
          ))}
        </div>
        <label>
          {l(repeat ? 'summary' : 'reminder')}
          <textarea
            name="prompt"
            required
            maxLength={4000}
            rows={3}
            defaultValue={editing?.prompt ?? suggestion?.prompt}
          />
        </label>
        <label>
          {zone}
          <input
            className="dialog-input"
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
            <label>
              {l('minutes')}
              <input
                className="dialog-input"
                type="number"
                name="minutes"
                min={15}
                max={525600}
                defaultValue={editing?.minutes || 1440}
                required
              />
            </label>
            <select name="source" defaultValue={editing?.grantId ?? ''}>
              <option value="">{l('history')}</option>
              {data.grants
                .filter((g) => g.account && !g.account.startsWith('?'))
                .map((g) => (
                  <option key={g.id} value={g.id}>
                    {g.source} · {g.resource}
                  </option>
                ))}
            </select>
          </>
        )}
        <small>{l('recipient')}</small>
        <button disabled={busy} className="dialog-btn dialog-btn--primary">
          {l('save')}
        </button>
        {done}
      </form>
    </>
  );
}
