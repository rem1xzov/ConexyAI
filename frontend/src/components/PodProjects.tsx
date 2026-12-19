import { useEffect, useRef, useState } from 'react';
import http from '../api/client';
import './PodProjects.css';

type Row = { id: string; version: number; state: string; goal: string };
type Step = {
  tool: string;
  task: string;
  result?: string;
  run?: string;
  sources: { url: string; title: string; read: string; excerpt: string }[];
};
type Detail = Row & {
  plan: {
    steps: Step[];
    report?: string;
    events: { at: string; text: string }[];
  };
};
const labels: Record<string, string> = {
  planning: 'Составляю план',
  queued: 'В очереди',
  ready: 'В работе',
  dispatch: 'Запуск агента',
  running: 'В работе',
  paused: 'Пауза',
  review: 'Нужно подтверждение',
  error: 'Требует внимания',
  done: 'Готово',
  stopped: 'Остановлено',
};

export default function PodProjects({ url, paused }: { url: string; paused: boolean }) {
  const base = url + '/projects';
  const [rows, setRows] = useState<Row[]>([]);
  const [selected, select] = useState('');
  const [actions, setActions] = useState<{ id: string; command: string; taskId: string }[]>([]);
  useEffect(() => {
    setActions([]);
    if (!selected || busy) return;
    const c = new AbortController();
    let t: ReturnType<typeof setTimeout>;
    async function poll() {
      try {
        const r = await http.get(base + '/' + selected + '/approvals', { signal: c.signal });
        if (!c.signal.aborted) setActions(Array.isArray(r.data) ? r.data : []);
      } catch {
        if (!c.signal.aborted) setActions([]);
      } finally {
        if (!c.signal.aborted) t = setTimeout(poll, 4000);
      }
    }
    void poll();
    return () => {
      c.abort();
      clearTimeout(t);
    };
  }, [selected, busy, base]);

  async function decide(id: string, approved: boolean) {
    if (lock.current) return;
    lock.current = true;
    setBusy(true);
    fail('');
    try {
      await http.post(base + '/' + selected + '/approvals/' + id, { approved });
    } catch {
      fail('Команда уже обработана или разрешение недоступно. Проверьте проект.');
    } finally {
      lock.current = false;
      setBusy(false);
    }
  }
  const [detail, show] = useState<Detail>();
  const [goal, setGoal] = useState('');
  const [research, setResearch] = useState(false);
  const [busy, setBusy] = useState(false);
  const [error, fail] = useState('');
  const [sync, setSync] = useState(false);
  const lock = useRef(false);
  useEffect(() => {
    if (busy) return;
    const c = new AbortController();
    let timer: ReturnType<typeof setTimeout>;
    async function refresh() {
      try {
        const { data } = await http.get<Row[]>(base, { signal: c.signal });
        if (c.signal.aborted) return;
        setRows(data);
        const row = data.find((x) => x.id === selected);
        if (selected && !row) select('');
        if (row && (detail?.id !== selected || detail.version !== row.version)) {
          const r = await http.get<Detail>(base + '/' + selected, {
            signal: c.signal,
          });
          if (!c.signal.aborted) show({ ...r.data, id: selected });
        }
        if (!c.signal.aborted) setSync(false);
      } catch {
        if (!c.signal.aborted) setSync(true);
      } finally {
        if (!c.signal.aborted) timer = setTimeout(refresh, document.hidden ? 15000 : 3500);
      }
    }
    void refresh();
    return () => {
      c.abort();
      clearTimeout(timer);
    };
  }, [base, busy, selected, detail?.id, detail?.version]);

  async function send(action: string, form?: FormData) {
    if (lock.current) return;
    lock.current = true;
    setBusy(true);
    fail('');
    try {
      if (action === 'create') {
        const { data } = await http.post<{ id: string }>(base, {
          goal,
          research,
        });
        select(data.id);
        setGoal('');
      } else {
        await http.post(base + '/' + selected, {
          version: detail?.version,
          action,
          tasks: form?.getAll('task'),
          note: form?.get('note'),
        });
        if (action === 'delete') select('');
      }
      show(undefined);
    } catch (e: any) {
      fail(
        e.response?.status === 403
          ? 'Проверьте разрешения Pod в разделе «Память».'
          : e.response?.status === 409
            ? 'Состояние изменилось. Проверьте обновлённый план.'
            : e.response?.status === 429
              ? 'Лимит проектов. Завершите текущие или попробуйте завтра.'
              : 'Не удалось сохранить. Проверьте список, длину запросов и доступ к сети.',
      );
    } finally {
      lock.current = false;
      setBusy(false);
    }
  }

  const d = detail?.id === selected ? detail : undefined;
  const steps = d?.plan.steps ?? [];
  const sources = steps.flatMap((x) => x.sources);
  const completed = steps.filter((x) => x.result).length;
  return (
    <section className="pod-panel pod-projects">
      <strong>Проекты Pod</strong>
      {paused && <small>Фоновая работа приостановлена в настройках Pod.</small>}
      {sync && <small role="alert">Связь прервана. Обновляю данные…</small>}
      {error && <small role="alert">{error}</small>}
      {selected ? (
        <button
          className="pod-btn"
          onClick={() => {
            select('');
            show(undefined);
            fail('');
          }}
        >
          ← Все проекты
        </button>
      ) : (
        <>
          <form
            onSubmit={(e) => {
              e.preventDefault();
              void send('create');
            }}
          >
            <label className="pod-field">
              Цель проекта
              <textarea
                required
                rows={3}
                maxLength={4000}
                value={goal}
                onChange={(e) => setGoal(e.target.value)}
                placeholder="Сравни тарифы конкурентов и подготовь рекомендации"
              />
            </label>
            <label className="pod-check-row">
              <input type="checkbox" checked={research} onChange={(e) => setResearch(e.target.checked)} />
              Deep Research · минимум три поисковых запроса
            </label>
            <button className="pod-btn pod-btn--primary" disabled={busy || !goal.trim()}>
              Составить план
            </button>
          </form>
          {rows.map((x) => (
            <button
              className="pod-project-row"
              key={x.id}
              onClick={() => {
                select(x.id);
                fail('');
              }}
            >
              <small>{labels[x.state]}</small>
              {x.goal.slice(0, 160)}
            </button>
          ))}
        </>
      )}
      {selected && !d && !sync && <small>Загрузка…</small>}
      {d && (
        <>
          <strong>{d.goal}</strong>
          {actions.map((a) => (
            <section className="pod-command" key={a.id}>
              <strong>{steps.find((s) => s.run === a.taskId)?.tool} · Подтвердите команду в песочнице</strong>
              <pre>{a.command.replace(/[\u202a-\u202e\u2066-\u2069]/g, '�')}</pre>
              <button
                type="button"
                className="pod-btn pod-btn--primary"
                disabled={busy || paused || !['ready', 'running', 'dispatch'].includes(d.state)}
                onClick={() => void decide(a.id, true)}
              >
                Разрешить один раз
              </button>
              <button type="button" className="pod-btn" disabled={busy} onClick={() => void decide(a.id, false)}>
                Отклонить
              </button>
            </section>
          ))}
          <span role="status">
            {labels[d.state]} · {completed} из {steps.length} этапов
          </span>
          {!!steps.length && <progress max={steps.length} value={completed} />}
          <form
            key={d.id + ':' + d.state}
            onSubmit={(e) => {
              e.preventDefault();
              if (d.state === 'review') void send('approve', new FormData(e.currentTarget));
            }}
          >
            {steps.map((s, i) => (
              <div key={i}>
                <b>
                  {i + 1}. {s.tool} {s.result ? '✓' : s.run ? '• ' + s.run : ''}
                </b>
                {d.state === 'review' && !s.result && !s.run ? (
                  <label className="pod-field">
                    <textarea
                      aria-label={s.tool + ' ' + (i + 1)}
                      required
                      name="task"
                      maxLength={s.tool === 'web' ? 280 : 1500}
                      rows={3}
                      defaultValue={s.task}
                    />
                  </label>
                ) : (
                  <p>{s.task}</p>
                )}
                {s.result && (
                  <details>
                    <summary>Результат</summary>
                    <p>{s.result}</p>
                  </details>
                )}
              </div>
            ))}
            {d.state === 'review' && (
              <>
                <small>
                  Запросы web будут отправлены поисковику. Coder и Cowork получат цель и своё задание, расходуя
                  лимит агентов. Пауза остановит новые этапы. Для отмены используйте «Остановить».
                </small>
                <button className="pod-btn pod-btn--primary" disabled={busy}>
                  Разрешить выполнение плана
                </button>
              </>
            )}
          </form>
          {d.plan.report && (
            <article>
              <h3>Отчёт</h3>
              <p>{d.plan.report}</p>
              <button
                className="pod-btn"
                onClick={() => {
                  const body = [
                    d.goal,
                    d.plan.report,
                    ...sources.map((s, i) => '[S' + (i + 1) + '] ' + s.url),
                  ].join('\n\n');
                  const a = document.createElement('a');
                  a.href = URL.createObjectURL(new Blob([body], { type: 'text/plain;charset=utf-8' }));
                  a.download = 'pod-report.txt';
                  a.click();
                  setTimeout(() => URL.revokeObjectURL(a.href), 5000);
                }}
              >
                Скачать отчёт
              </button>
            </article>
          )}
          {sources.map((s, i) => (
            <details key={i}>
              <summary>
                [S{i + 1}] {s.title} · {new Date(s.read).toLocaleDateString()}
              </summary>
              <a href={s.url} target="_blank" rel="noreferrer">
                {s.url}
              </a>
              <p>{s.excerpt}</p>
            </details>
          ))}
          <details open>
            <summary>Хронология</summary>
            {d.plan.events
              .slice()
              .reverse()
              .map((e, i) => (
                <p key={i}>
                  <small>{new Date(e.at).toLocaleString()}</small> {e.text}
                </p>
              ))}
          </details>
          <div className="pod-project-actions">
            {['ready', 'running', 'queued'].includes(d.state) && (
              <button className="pod-btn" disabled={busy} onClick={() => void send('pause')}>
                Пауза
              </button>
            )}
            {['paused', 'error'].includes(d.state) && (
              <button className="pod-btn" disabled={busy} onClick={() => void send('resume')}>
                Возобновить
              </button>
            )}
            {['done', 'stopped'].includes(d.state) ? (
              <button
                className="pod-btn"
                disabled={busy}
                onClick={() => {
                  if (confirm('Удалить проект и отчёт?')) void send('delete');
                }}
              >
                Удалить
              </button>
            ) : (
              <button className="pod-btn" disabled={busy} onClick={() => void send('stop')}>
                {d.state === 'review' ? 'Отклонить' : 'Остановить'}
              </button>
            )}
          </div>
          {['paused', 'review', 'error', 'done'].includes(d.state) &&
            completed < 8 &&
            !steps.some((s) => s.run && !s.result) && (
              <form
                onSubmit={(e) => {
                  e.preventDefault();
                  void send('revise', new FormData(e.currentTarget));
                }}
              >
                <label className="pod-field">
                  Уточнить цель
                  <textarea required name="note" rows={2} maxLength={Math.max(0, 3999 - d.goal.length)} />
                </label>
                <button disabled={busy} className="pod-btn">
                  Обновить план с учётом выполненного
                </button>
              </form>
            )}
        </>
      )}
    </section>
  );
}
