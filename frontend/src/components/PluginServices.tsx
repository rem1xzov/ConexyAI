import { useState } from 'react';
import { getDesktopClientInfo } from '../api/deviceApi';

const services = [
  ['Gmail', 'Gmail', 'google-gmail-2020', 'google', 'Поиск и отправка писем', 'Search and send mail'],
  ['Google Диск', 'Google Drive', 'google-drive-2020', 'google', 'Поиск и чтение файлов', 'Search and read files'],
  ['Google Календарь', 'Google Calendar', 'google-calendar-2020', 'google', 'События и встречи', 'Events and meetings'],
  ['GitHub', 'GitHub', 'github-icon', 'github', 'Репозитории и pull requests', 'Repositories and pull requests'],
  ['Telegram', 'Telegram', 'telegram', 'telegram', 'Личный аккаунт по QR', 'Personal account via QR'],
  ['Figma', 'Figma', 'figma', 'figma-desktop', 'Макеты и компоненты', 'Designs and components'],
  ['Notion', 'Notion', 'notion-icon', 'notion-oauth', 'Страницы и базы данных', 'Pages and databases'],
  ['Яндекс Диск', 'Yandex Disk', 'yandex', 'yandex_disk', 'Файлы и папки', 'Files and folders'],
  ['Mail.ru', 'Mail.ru', 'maildotru', 'mail', 'Письма и вложения', 'Mail and attachments'],
  ['Яндекс Почта', 'Yandex Mail', 'yandex', 'mail', 'Поиск и отправка писем', 'Search and send mail'],
  ['ВКонтакте', 'VK', 'vk', 'vk', 'Сообщения и сообщества', 'Messages and communities'],
] as const;

type Service = typeof services[number];
type Props = { ru: boolean; query: string; hasRemote: boolean; navigate: (section: 'github' | 'telegram' | 'desktop') => void };

export function PluginServices({ ru, query, hasRemote, navigate }: Props) {
  const visual = document.documentElement.dataset.visualDesktopWindow === 'true';
  const [selected, select] = useState<Service>();
  const [download, setDownload] = useState('');
  const [busy, setBusy] = useState(false);
  const [result, setResult] = useState<{ ok: boolean; message: string }>();
  const [connected, setConnected] = useState<string[]>([]);
  const [googleMissing, setGoogleMissing] = useState(false);
  const matches = services.filter(row => row.join(' ').toLowerCase().includes(query.trim().toLowerCase()));
  const id = selected?.[3];
  const command = 'conexy --connect ' + id;
  const needsForm = id === 'mail' || id === 'yandex_disk' || id === 'vk';
  const [copied, setCopied] = useState(false);
  const text = (a: string, b: string) => ru ? a : b;

  async function connect(row: Service, fields?: FormData) {
    const target = row[3] === 'mail' ? (row[2] === 'maildotru' ? 'mailru' : 'yandex') : row[3];
    setBusy(true);
    setResult(undefined);
    try {
      const match = /^(\d{1,5})\.([A-F0-9]{64})$/.exec(sessionStorage.getItem('plugin-window') || '');
      if (!match) throw new Error();
      const response = await fetch('http://127.0.0.1:' + match[1] + '/plugins/', {
        method: 'POST', credentials: 'omit', redirect: 'error', referrerPolicy: 'no-referrer',
        headers: { 'Content-Type': 'application/json', 'X-Plugin-Window': match[2] },
        body: JSON.stringify({ id: target, email: fields?.get('email'), value: fields?.get('value') }),
        signal: AbortSignal.timeout(330000),
      });
      if (!response.ok) throw new Error();
      const data = await response.json();
      setResult(data);
      if (data.ok === true) setConnected(prev => [...prev.filter(key => key !== 'mailru' && key !== 'yandex' || row[3] !== 'mail'), target]);
    } catch {
      setResult({ ok: false, message: text('Не удалось связаться с Desktop. Обновите клиент, откройте окно заново и разрешите доступ к локальной сети.', 'Update and reopen Desktop and allow local network access.') });
    } finally { setBusy(false); }
  }

  function choose(row: Service) {
    const target = row[3];
    if (target === 'github' || target === 'telegram') return navigate(target);
    setResult(undefined);
    if (visual && (target === 'google' || target === 'figma-desktop' || target === 'notion-oauth')) {
      select(row);
      void connect(row);
      return;
    }
    select(selected === row ? undefined : row);
    setCopied(false);
    if (!visual && !download) void getDesktopClientInfo().then(info => {
      setDownload(info.downloadUrl);
      setGoogleMissing(!info.googleClientId);
    }).catch(() => setDownload(''));
  }

  return <>
    {[matches.filter(row => services.indexOf(row) < 7), matches.filter(row => services.indexOf(row) >= 7)].map((group, i) =>
      group.length > 0 && <div key={i} className="plugin-group">
        <h3>{i ? text('Российские сервисы', 'Russian services') : text('Популярные', 'Popular')}</h3>
        <div className="plugin-grid">
          {group.map(row => {
            const direct = row[3] === 'github' || row[3] === 'telegram';
            const done = connected.includes(row[3] === 'mail' ? (row[2] === 'maildotru' ? 'mailru' : 'yandex') : row[3]);
            return <button key={row[0]} type="button" className="plugin-card" disabled={busy} onClick={() => choose(row)}
              aria-expanded={direct ? undefined : selected === row}>
              <img className="plugin-icon" alt="" src={'/plugins/' + row[2] + '.svg'} />
              <span><b>{row[ru ? 0 : 1]}</b><small>{row[ru ? 4 : 5]}</small>
                {!direct && !visual && <small>Desktop</small>}</span>
              <span aria-hidden="true">{done ? '✓' : selected === row && needsForm ? '−' : '+'}</span>
            </button>;
          })}
        </div>
        {selected && group.includes(selected) && <div className="plugin-guide">
          <strong>{selected[ru ? 0 : 1]} · ConexyAI Desktop</strong>
          {id === 'notion-oauth' && !result?.ok && <small> · Desktop 1.0.11+</small>}
          <p>{id === 'google' ? text('Один вход через Google для Gmail, Диска и Календаря.', 'One Google sign-in for Gmail, Drive and Calendar.')
            : id === 'notion-oauth' ? text('Войдите через браузер и разрешите доступ к страницам Notion.', 'Sign in through the browser and allow access to Notion pages.')
            : id === 'figma-desktop' ? text('В Figma Desktop откройте макет и включите локальный MCP в Dev Mode.', 'Open a design in Figma Desktop and enable the local MCP server in Dev Mode.')
            : id === 'mail' ? text('Введите адрес почты и пароль приложения. Включите IMAP в настройках почты.', 'Enable IMAP and use your email address and app password.')
            : id === 'yandex_disk' ? text('Понадобится OAuth-токен Яндекс Диска.', 'Requires a Yandex Disk OAuth token.')
            : id === 'telegram' ? text('Подготовьте API ID и API Hash для входа в Telegram.', 'Have your Telegram API ID and API Hash ready.')
            : text('Понадобится токен доступа.', 'Requires an access token.')}</p>
          {id === 'google' && googleMissing && <p>{text('На сервере не настроен Google OAuth. Нужен собственный клиент Desktop app.', 'Google OAuth is not configured on the server. Supply your own Desktop app client.')}</p>}
          {!visual && (download ? <a className="dialog-btn dialog-btn--primary" href={download} target="_blank" rel="noopener noreferrer">{text('Скачать Desktop для Windows', 'Download Desktop for Windows')} ↗</a>
            : <button type="button" className="dialog-btn" onClick={() => navigate('desktop')}>{text('Установка Desktop', 'Install Desktop')}</button>)}
          {visual ? <>
            {needsForm && !result?.ok && <form key={selected[0]} className="plugin-login" onSubmit={event => {
              event.preventDefault();
              void connect(selected, new FormData(event.currentTarget));
              event.currentTarget.reset();
            }}>
              {id === 'mail' && <input type="email" name="email" required autoComplete="email" placeholder="Email" aria-label="Email" />}
              <input type="password" name="value" required autoComplete="off" maxLength={4096}
                aria-label={text('Пароль приложения или токен', 'App password or token')}
                placeholder={id === 'mail' ? text('Пароль приложения', 'App password') : text('Токен доступа', 'Access token')} />
              <button type="submit" className="dialog-btn dialog-btn--primary" disabled={busy}>{text('Подключить', 'Connect')}</button>
            </form>}
            <p role="status">{busy ? (id === 'google' || id === 'notion-oauth' ? text('Подтвердите вход в браузере…', 'Complete sign-in in your browser…') : text('Проверяем подключение…', 'Checking connection…')) : result?.message}</p>
          </> : <>
          <p>{text('В терминале ПК выполните команду', 'Run this command in your PC terminal')}</p>
          <code>{command}</code>{' '}
          <button type="button" className="dialog-btn" onClick={async () => {
            try { await navigator.clipboard.writeText(command); setCopied(true); }
            catch { window.prompt(text('Скопируйте команду', 'Copy command'), command); }
          }}>{copied ? '✓' : text('Копировать', 'Copy')}</button>
          </>}
        </div>}
      </div>)}
    {!matches.length && !hasRemote && text('Ничего не найдено', 'No results')}
  </>;
}
