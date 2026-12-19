import { useEffect, useState } from 'react';
import http from '../api/client';
import './PodPrivacy.css';

const categories: Record<string, string> = {
  profile: 'Обо мне',
  preference: 'Предпочтения',
  project: 'Проекты',
  decision: 'Решения',
  other: 'Другое',
};
const names: Record<string, string> = {
  coder: 'Coder',
  cowork: 'Cowork',
  web: 'Поиск в интернете',
  gmail: 'Gmail',
  calendar: 'Google Календарь',
  docs: 'Google Документы',
  memory: 'Память',
};
const modes: Record<string, string> = { ask: 'Спрашивать', deny: 'Запрещено', allow: 'Разрешено' };
type Fact = {
  id: string;
  text: string;
  category: string;
  message?: string;
  updated: string;
  expires?: string;
  pinned: boolean;
};
type State = {
  version: number;
  facts: Fact[];
  accountMemory: boolean;
  retentionDays: number;
  memoryOff: boolean;
  rules: { tool: string; mode: string; until?: string }[];
  log: { tool: string; at: string; decision: string }[];
};

export function PodPrivacy({ url, reset }: { url: string; reset: number }) {
  const [data, set] = useState<State>();
  const [q, search] = useState('');
  const [editing, edit] = useState<Fact | null>();
  const [busy, wait] = useState(false);
  const [error, fail] = useState('');
  const [push, info] = useState<{ configured: boolean; devices: number }>();
  const api = url + '/controls';
  useEffect(() => {
    const c = new AbortController();
    http
      .get<State>(api, { signal: c.signal })
      .then((r) => {
        if (!c.signal.aborted) set(r.data);
      })
      .catch(() => {
        if (!c.signal.aborted) fail('Не удалось получить настройки.');
      });
    http
      .get('/mobile/push-status', { signal: c.signal })
      .then((r) => info(r.data))
      .catch(() => {});
    return () => c.abort();
  }, [api, reset]);
  async function update(change: Record<string, unknown>) {
    if (busy || !data) return;
    wait(true);
    fail('');
    try {
      await http.put(api, { version: data.version, ...change });
      edit(undefined);
    } catch {
      fail('Изменения не сохранены. Проверьте обновлённые настройки и повторите.');
    } finally {
      try {
        set((await http.get<State>(api)).data);
      } catch {
        fail('Проверьте соединение и откройте настройки заново.');
      }
      wait(false);
    }
  }
  const periods = (value: number) => (
    <select name="days" defaultValue={value}>
      {(value === -1 ? [-1, 0, 1, 7, 30, 90, 365] : [0, 1, 7, 30, 90, 365]).map((n) => (
        <option key={n} value={n}>
          {n === -1 ? 'Оставить прежнюю дату' : n ? n + ' дн.' : 'Без срока'}
        </option>
      ))}
    </select>
  );
  if (!data) return <small>{error || 'Обновляю настройки…'}</small>;
  return (
    <div className="pod-form pod-privacy">
      {error && <p role="alert">{error}</p>}
      <section className="pod-panel">
        <strong>Воспоминания · {data.facts.length}/200</strong>
        {data.memoryOff && <small>Память отключена. Записи не используются.</small>}
        <form
          key={data.version}
          onSubmit={(e) => {
            e.preventDefault();
            const f = new FormData(e.currentTarget);
            void update({ action: 'sharing', enabled: f.has('shared'), days: Number(f.get('days')) });
          }}
        >
          <label className="pod-check-row">
            <input type="checkbox" name="shared" defaultChecked={data.accountMemory} />
            Учитывать память основного аккаунта
          </label>
          <small>Только чтение. Временные чаты исключены. Настройка памяти аккаунта имеет приоритет.</small>
          <label>Срок новых автоматических записей {periods(data.retentionDays)}</label>
          <button className="pod-btn" disabled={busy}>
            Применить
          </button>
        </form>
        <input
          type="search"
          placeholder="Поиск по воспоминаниям"
          value={q}
          onChange={(e) => search(e.target.value)}
        />
        <button className="pod-btn" onClick={() => edit(null)}>
          + Добавить факт
        </button>
        {editing !== undefined && (
          <form
            key={editing?.id || 'new'}
            onSubmit={(e) => {
              e.preventDefault();
              const f = new FormData(e.currentTarget);
              void update({
                action: 'save',
                key: editing?.id,
                text: f.get('text'),
                category: f.get('category'),
                days: Math.max(0, Number(f.get('days'))),
                preserveExpiry: Number(f.get('days')) === -1,
                pinned: f.has('pin'),
              });
            }}
          >
            <select name="category" defaultValue={editing?.category || 'other'}>
              {Object.entries(categories).map(([v, n]) => (
                <option key={v} value={v}>
                  {n}
                </option>
              ))}
            </select>
            <label className="pod-field">
              <textarea
                aria-label="Факт"
                name="text"
                defaultValue={editing?.text}
                required
                maxLength={320}
                rows={3}
              />
            </label>
            <label>Хранить с момента сохранения {periods(editing?.expires ? -1 : 0)}</label>
            <label className="pod-check-row">
              <input type="checkbox" name="pin" defaultChecked={editing?.pinned} />
              Закрепить в контексте
            </label>
            <div>
              <button className="pod-chip" disabled={busy}>
                Сохранить
              </button>{' '}
              <button type="button" className="pod-chip" onClick={() => edit(undefined)}>
                Отмена
              </button>
            </div>
          </form>
        )}
        {data.facts
          .filter((x) => x.text.toLocaleLowerCase().includes(q.toLocaleLowerCase()))
          .map((x) => (
            <article key={x.id}>
              <small>
                {x.pinned ? '★ ' : ''}
                {categories[x.category]} · {x.message ? 'Из чата' : 'Вручную'} ·{' '}
                {new Date(x.updated).toLocaleString()}
              </small>
              <p>{x.text}</p>
              {x.expires && <small>До {new Date(x.expires).toLocaleString()}</small>}
              <div>
                <button className="pod-chip" onClick={() => edit(x)}>
                  Изменить
                </button>{' '}
                <button
                  className="pod-chip"
                  disabled={busy}
                  onClick={() => {
                    if (confirm('Забыть этот факт?')) void update({ action: 'forget', key: x.id });
                  }}
                >
                  Забыть
                </button>
              </div>
            </article>
          ))}
      </section>
      <section className="pod-panel">
        <strong>Разрешения Pod</strong>
        <small>
          По умолчанию запуск агентов и поиск требуют подтверждения в «Поручениях». Временное разрешение действует
          для любых заданий этого Pod и расходует лимиты. Команды, требующие согласования, подтверждаются отдельно.
        </small>
        <small>
          Для Google сохранится доступ по прямому запросу и настроенному расписанию. Запрет отключит чтение через
          облако и ПК.
        </small>
        {['coder', 'cowork', 'web', 'gmail', 'calendar', 'docs'].map((tool) => {
          const rule = data.rules.find((r) => r.tool === tool);
          const external = ['coder', 'cowork', 'web'].includes(tool);
          return (
            <article key={tool}>
              <strong>{names[tool]}</strong>
              <small>
                {rule ? modes[rule.mode] : external ? 'Спрашивать' : 'По запросу и расписанию'}
                {rule?.until ? ' до ' + new Date(rule.until).toLocaleString() : ''}
              </small>
              <select
                aria-label={names[tool]}
                value=""
                disabled={busy}
                onChange={(e) => {
                  const choice = e.target.value;
                  if (!choice) return;
                  if (
                    +choice > 0 &&
                    !confirm(
                      'Разрешить ' +
                        names[tool] +
                        ' без согласования на ' +
                        choice +
                        ' дн. во всех заданиях этого Pod?',
                    )
                  )
                    return;
                  void update({ action: 'rule', tool, mode: +choice > 0 ? 'allow' : choice, days: +choice || 0 });
                }}
              >
                <option value="">Изменить доступ…</option>
                <option value="ask">{external ? 'Спрашивать' : 'По запросу и расписанию'}</option>
                {external &&
                  [1, 7, 30].map((n) => (
                    <option key={n} value={n}>
                      Разрешить на {n} дн.
                    </option>
                  ))}
                <option value="deny">Запретить</option>
              </select>
            </article>
          );
        })}
        <button
          className="pod-btn"
          disabled={busy}
          onClick={() => {
            if (confirm('Сбросить правила, включая запреты, и отключить общую память?'))
              void update({ action: 'reset' });
          }}
        >
          Вернуть стандартные настройки
        </button>
        <details>
          <summary>История изменений</summary>
          {data.log.map((x, i) => (
            <p key={i}>
              {new Date(x.at).toLocaleString()} · {names[x.tool] || x.tool} · {modes[x.decision] || x.decision}
            </p>
          ))}
        </details>
        {push && (
          <small>
            Android · {push.configured ? 'FCM настроен' : 'Сервер FCM не настроен'} · устройств зарегистрировано:{' '}
            {push.devices}
          </small>
        )}
      </section>
    </div>
  );
}
