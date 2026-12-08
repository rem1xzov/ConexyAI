// VISUAL_DESKTOP: визуальный десктоп консольного клиента — тот же самый веб-клиент, который
// консоль открывает по пути `/desktop` в своём отдельном окне Chromium (Edge/Chrome `--app`).
// Уникальный заголовок документа нужен, чтобы клиент находил и фокусировал ровно своё окно по
// заголовку, а публичные ссылки «Поделиться» должны по-прежнему вести на обычный корень сайта,
// а не на служебный `/desktop`.
export const VISUAL_DESKTOP_TITLE = 'ConexyAI Desktop';

/** Убирает завершающие слеши, чтобы `/desktop/`, `/desktop//` и `/desktop` считались одним путём. */
function normalizePath(pathname: string): string {
  const trimmed = pathname.replace(/\/+$/, '');
  return trimmed === '' ? '/' : trimmed;
}

/** true, если приложение открыто в окне визуального десктопа (путь `/desktop`). */
export function isVisualDesktopPath(pathname: string): boolean {
  return normalizePath(pathname) === '/desktop';
}

// ISLAND_WINDOW: окно-компаньон демона — отдельное окно Chromium поверх всех приложений, в котором
// живёт только островок (как раньше круглый пузырёк). Страница `/island` рисует исключительно его:
// остальной интерфейс в этом окне не нужен, а сам островок визуально не меняется.
export const ISLAND_TITLE = 'ConexyAI Island';

/** true, если путь — окно-компаньон демона (`/island`). */
export function isIslandPath(pathname: string): boolean {
  return normalizePath(pathname) === '/island';
}

/** true, если документ открыт как окно-компаньон демона (путь `/island`). */
export function isIslandDocument(pathname: string): boolean {
  return isIslandPath(pathname);
}

/** Публичный путь для ссылок: служебный `/desktop` превращаем в корень сайта, остальное не трогаем. */
export function publicPath(pathname: string): string {
  return isVisualDesktopPath(pathname) ? '/' : pathname;
}

// VISUAL_DESKTOP_RETURN: визуальное окно — отдельный Chromium-профиль (`--app` + свой
// `--user-data-dir`), но внешние редиректы (GitHub OAuth, возврат с оплаты) приводят на корень
// сайта, а не на `/desktop`: окно теряло режим — пропадали заголовок, кнопка «В консоль» и пилюли,
// хотя терминал оставался скрытым. Запоминаем в sessionStorage, что эта вкладка открыта как
// визуальный десктоп, и на корне ведём себя так же.
// Именно sessionStorage, а не localStorage: флаг не протечёт в обычные вкладки того же браузера
// (в том числе когда Edge/Chrome не найден и клиент открыл `/desktop` в обычном браузере), а
// переход на внешний сайт OAuth и обратно в этой же вкладке его сохраняет.
const VISUAL_WINDOW_KEY = 'conexy_visual_window';

/** Запоминает, что эта вкладка — окно визуального десктопа (см. VISUAL_DESKTOP_RETURN). */
export function rememberVisualDesktopWindow(): void {
  try {
    window.sessionStorage.setItem(VISUAL_WINDOW_KEY, '1');
  } catch {
    // Storage может быть недоступен (приватный режим) — тогда редирект просто вернёт корень сайта.
  }
}

/** true, если вкладка была открыта как визуальный десктоп и вернулась с внешнего редиректа. */
function isRememberedVisualDesktopWindow(): boolean {
  try {
    return window.sessionStorage.getItem(VISUAL_WINDOW_KEY) === '1';
  } catch {
    return false;
  }
}

/**
 * true, если текущий документ — визуальный десктоп: либо это `/desktop`, либо эта вкладка была
 * открыта как визуальное окно и внешний редирект вернул её на корень сайта.
 */
export function isVisualDesktopDocument(pathname: string): boolean {
  return isVisualDesktopPath(pathname) || isRememberedVisualDesktopWindow();
}
