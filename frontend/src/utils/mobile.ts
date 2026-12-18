// MOBILE_APP: всё, что нужно веб-клиенту знать про Android-обёртку (Capacitor).
// Мост `window.Capacitor` внедряется нативно, поэтому веб-сборка работает без этих пакетов.

interface CapacitorPlugins {
  Browser?: {
    open: (options: { url: string }) => Promise<void>;
  };
  App?: {
    addListener: (event: 'appUrlOpen', callback: (data: { url: string }) => void) => Promise<unknown> | unknown;
    getInfo: () => Promise<{ version: string; build: string }>;
  };
  // APK_UPDATER: локальный нативный плагин приложения, на сайте его нет.
  ApkUpdater?: {
    downloadAndInstall: (options: { url: string }) => Promise<{ started: boolean }>;
    addListener: (
      event: 'updateFailed' | 'updateInstalling',
      callback: (data: { reason?: string; ok?: boolean }) => void,
    ) => Promise<unknown> | unknown;
  };
  // VOICE_INPUT: нативное распознавание речи для Android (в WebView нет Web Speech API).
  SpeechInput?: {
    start: (options?: { lang?: string }) => Promise<void>;
    stop: () => Promise<void>;
    cancel: () => Promise<void>;
    addListener: (
      event: 'result' | 'error' | 'end',
      callback: (data: { text?: string; isFinal?: boolean; code?: string }) => void,
    ) => Promise<{ remove: () => Promise<void> }> | { remove: () => Promise<void> };
  };
}

interface CapacitorBridge {
  isNativePlatform?: () => boolean;
  getPlatform?: () => string;
  isPluginAvailable?: (name: string) => boolean;
  registerPlugin?: <T>(name: string) => T;
  Plugins?: CapacitorPlugins;
}

const APP_SCHEME = 'conexy.app://auth';
const MOBILE_LOGIN_URL = '/api/auth/mobile?redirect=conexy.app://auth';
const APK_ASSET = 'conexy-android.apk';
const RELEASES_API = 'https://api.github.com/repos/rem1xzov/ConexyAI/releases?per_page=20';
// MOBILE_UPDATE_SOURCE: основной источник версии APK — манифест рядом с APK на зеркале
// (`/downloads/mobile.json`). Его пишет публикация APK; GitHub-релиз с ассетом conexy-android.apk
// остаётся запасным путём. Так кнопка обновления не зависит от того, создан ли GitHub-релиз.
const MOBILE_MANIFEST_URL = '/downloads/mobile.json';
/**
 * UPDATE_LEGACY_PATH: в сборках до 1.0.9 нативный установщик кладёт APK в /Android/data/<pkg>,
 * откуда системный установщик Android 11+ его не читает (FUSE: «Invalid other package file
 * access») — «Возникла проблема с файлом приложения». Для таких сборок обновление один раз
 * качаем через браузер; начиная с 1.0.9 плагин копирует APK во внутреннее хранилище и ставит сам.
 */
const MIN_NATIVE_UPDATE_VERSION = '1.0.9';

function bridge(): CapacitorBridge | undefined {
  return (window as unknown as { Capacitor?: CapacitorBridge }).Capacitor;
}

const registeredPlugins = new Map<string, unknown>();

/**
 * PHONE_AGENT: доступ к локальному нативному плагину по имени (registerPlugin, как велит Capacitor).
 * На сайте и в старых APK без плагина возвращает null — вызывающий код тогда ничего не делает.
 */
export function getNativePlugin<T>(name: string): T | null {
  const cap = bridge();
  if (!cap?.isNativePlatform?.()) return null;
  if (registeredPlugins.has(name)) return registeredPlugins.get(name) as T;
  let plugin: T | null = null;
  if (cap.isPluginAvailable?.(name) && cap.registerPlugin) plugin = cap.registerPlugin<T>(name);
  else {
    const legacy = (cap.Plugins as Record<string, unknown> | undefined)?.[name];
    plugin = (legacy as T | undefined) ?? null;
  }
  if (plugin) registeredPlugins.set(name, plugin);
  return plugin;
}

/** Подписка на события приложения Capacitor (appStateChange и т. п.); null — оболочки нет. */
export async function listenForAppState(onChange: (active: boolean) => void): Promise<{ remove: () => Promise<void> } | null> {
  const app = bridge()?.Plugins?.App as unknown as
    | { addListener: (event: string, callback: (state: { isActive: boolean }) => void) => Promise<{ remove: () => Promise<void> }> }
    | undefined;
  if (!app) return null;
  return app.addListener('appStateChange', (state) => onChange(state.isActive));
}

/** True only inside the Android shell (the website itself reports false). */
export function isMobileApp(): boolean {
  return Boolean(bridge()?.isNativePlatform?.());
}

/**
 * ARTIFACT_SANDBOX: true только в нативной Android-оболочке (в браузере и в вебе — false).
 *
 * Отдельно от isMobileApp(), потому что проверка нужна именно для Android-моста Capacitor:
 * на legacy-WebView он откатывается на addJavascriptInterface, который доступен и из iframe.
 * См. utils/artifactSandbox.ts.
 */
export function isNativeAndroid(): boolean {
  const cap = bridge();
  return Boolean(cap?.isNativePlatform?.() && cap.getPlatform?.() === 'android');
}

// MCP_OAUTH: внешняя ссылка (authorize URL сервера авторизации) открывается системным браузером:
// вход по OAuth внутри WebView не работает, а в вебе хватает новой вкладки.
export function openExternalUrl(url: string): void {
  const browser = bridge()?.Plugins?.Browser;
  if (browser) void browser.open({ url });
  else window.open(url, '_blank', 'noopener,noreferrer');
}

/**
 * VOICE_INPUT: в Android WebView нет `SpeechRecognition`, поэтому в приложении распознаёт
 * нативный Android. На сайте возвращает null — там работает браузерное API.
 */
export type NativeSpeech = NonNullable<CapacitorPlugins['SpeechInput']>;

export function nativeSpeech(): NativeSpeech | null {
  return bridge()?.Plugins?.SpeechInput ?? null;
}

/**
 * MOBILE_BACK: системная кнопка «назад». Без подписки Capacitor закрывает приложение целиком,
 * даже когда открыто меню, настройки или окно тарифов.
 */
export async function listenForAppBack(onBack: () => void): Promise<{ remove: () => Promise<void> } | null> {
  const app = bridge()?.Plugins?.App as unknown as
    | { addListener: (event: string, callback: () => void) => Promise<{ remove: () => Promise<void> }> }
    | undefined;
  if (!app) return null;
  return app.addListener('backButton', onBack);
}

/** MOBILE_BACK: свернуть приложение (Android) вместо жёсткого выхода с главного экрана. */
export async function minimizeApp(): Promise<void> {
  const app = bridge()?.Plugins?.App as unknown as { minimizeApp?: () => Promise<void> } | undefined;
  await app?.minimizeApp?.();
}

/**
 * MOBILE_HANDOFF: OAuth открывается в системном браузере. Google запрещает вход внутри WebView
 * («This browser or app may not be secure»), поэтому GitHub→Google в приложении не работал.
 * Браузер сам вернёт сессию приложению через `conexy.app://auth`.
 */
export async function openMobileLogin(): Promise<boolean> {
  const browser = bridge()?.Plugins?.Browser;
  if (!browser) return false;
  // SEC_MOBILE_PKCE: verifier знает только приложение; сервер получает лишь SHA-256 от него. Код из
  // deep link без verifier на сессию не обменять. localStorage, а не sessionStorage: пока идёт вход
  // в системном браузере, Android может выгрузить WebView.
  const verifier = createPkceVerifier();
  const challenge = await pkceChallenge(verifier);
  localStorage.setItem(PKCE_VERIFIER_KEY, verifier);
  const url = new URL(MOBILE_LOGIN_URL, window.location.origin);
  url.searchParams.set('code_challenge', challenge);
  url.searchParams.set('code_challenge_method', 'S256');
  await browser.open({ url: url.toString() });
  return true;
}

const PKCE_VERIFIER_KEY = 'conexy_pkce_verifier';

function base64Url(bytes: Uint8Array): string {
  let binary = '';
  for (const byte of bytes) binary += String.fromCharCode(byte);
  return btoa(binary).replace(/\+/g, '-').replace(/\//g, '_').replace(/=+$/, '');
}

function createPkceVerifier(): string {
  return base64Url(crypto.getRandomValues(new Uint8Array(32)));
}

async function pkceChallenge(verifier: string): Promise<string> {
  const digest = await crypto.subtle.digest('SHA-256', new TextEncoder().encode(verifier));
  return base64Url(new Uint8Array(digest));
}

/** SEC_MOBILE_PKCE: забирает (и стирает) verifier текущего входа — он одноразовый, как и код. */
export function takePkceVerifier(): string | null {
  const verifier = localStorage.getItem(PKCE_VERIFIER_KEY);
  localStorage.removeItem(PKCE_VERIFIER_KEY);
  return verifier;
}

/** Registers the deep-link listener; returns false when the app shell is absent. */
export function listenForMobileAuth(onCode: (code: string) => void): boolean {
  const app = bridge()?.Plugins?.App;
  if (!app) return false;
  void app.addListener('appUrlOpen', (event) => {
    if (!event.url.startsWith(APP_SCHEME)) return;
    try {
      const code = new URL(event.url).searchParams.get('code');
      if (code) onCode(code);
    } catch {
      // Мусорный deep link игнорируем: приложение просто останется в текущем состоянии.
    }
  });
  return true;
}

export interface AppUpdate {
  version: string;
  /** Ссылка для нативного апдейтера (GitHub-ассет). */
  url: string;
  /** Ссылка для скачивания браузером (зеркало); если нет — берётся url. */
  browserUrl?: string;
}

function isNewer(candidate: string, current: string): boolean {
  const a = candidate.split('.').map((part) => Number.parseInt(part, 10) || 0);
  const b = current.split('.').map((part) => Number.parseInt(part, 10) || 0);
  for (let i = 0; i < Math.max(a.length, b.length); i++) {
    const left = a[i] ?? 0;
    const right = b[i] ?? 0;
    if (left !== right) return left > right;
  }
  return false;
}

/** true, если сборка ещё не умеет ставить APK сама (нативный установщик читает /Android/data). */
export function usesBrowserUpdateFallback(installed: string | null): boolean {
  return !installed || isNewer(MIN_NATIVE_UPDATE_VERSION, installed);
}

interface MobileManifest {
  version?: string;
  /** Прямая ссылка на APK (зеркало) — для скачивания браузером. */
  url?: string;
  /**
   * updateUrl: ссылка для нативного апдейтера. Нативный ApkUpdater разрешает только хосты
   * GitHub (плюс зеркало conexyai.ru), поэтому это ассет релиза GitHub. Если поля нет — берём url.
   */
  updateUrl?: string;
}

async function fetchMobileManifest(): Promise<AppUpdate | null> {
  const response = await fetch(MOBILE_MANIFEST_URL, {
    cache: 'no-store',
    headers: { Accept: 'application/json' },
  });
  if (!response.ok) return null;
  const data = (await response.json()) as MobileManifest;
  const version = (data.version ?? '').trim().replace(/^v/i, '');
  // Нативное обновление качаем с разрешённого хоста (GitHub); для браузера остаётся url.
  const url = (data.updateUrl ?? data.url ?? '').trim();
  const browserUrl = (data.url ?? '').trim() || undefined;
  return version && url ? { version, url, browserUrl } : null;
}

async function fetchGithubUpdate(current: string): Promise<AppUpdate | null> {
  const response = await fetch(RELEASES_API, { headers: { Accept: 'application/vnd.github+json' } });
  if (!response.ok) return null;
  const releases = (await response.json()) as {
    tag_name?: string;
    draft?: boolean;
    assets?: { name?: string; browser_download_url?: string }[];
  }[];
  if (!Array.isArray(releases)) return null;
  for (const release of releases) {
    if (release.draft) continue;
    const version = (release.tag_name ?? '').replace(/^v/, '');
    const asset = release.assets?.find((item) => item.name === APK_ASSET);
    if (!version || !asset?.browser_download_url) continue;
    return isNewer(version, current) ? { version, url: asset.browser_download_url } : null;
  }
  return null;
}

/**
 * AUTO_UPDATE: как в десктопном клиенте — при запуске ищем свежий APK. Сначала манифест на зеркале
 * (`/downloads/mobile.json`), затем GitHub-релиз с ассетом `conexy-android.apk`. Версия сравнивается
 * с `versionName` установленной сборки; если новее — показываем полосу «Доступно обновление».
 */
export async function checkMobileUpdate(): Promise<AppUpdate | null> {
  const app = bridge()?.Plugins?.App;
  if (!app) return null;
  let current: string;
  try {
    current = ((await app.getInfo()).version ?? '').trim();
  } catch {
    return null;
  }
  if (!current) return null;

  try {
    const manifest = await fetchMobileManifest();
    if (manifest && isNewer(manifest.version, current)) return manifest;
  } catch {
    // Манифест недоступен — пробуем запасной источник.
  }
  try {
    const github = await fetchGithubUpdate(current);
    if (github && isNewer(github.version, current)) return github;
  } catch {
    // Нет сети / GitHub недоступен — обновление не предлагаем.
  }
  return null;
}

/** Версия установленного приложения (нативный App plugin); null — мы не в приложении. */
export async function currentAppVersion(): Promise<string | null> {
  const app = bridge()?.Plugins?.App;
  if (!app) return null;
  try {
    return ((await app.getInfo()).version ?? '').trim() || null;
  } catch {
    return null;
  }
}

export type UpdateInstallResult = 'started' | 'permission' | 'failed' | 'browser';

/** Открывает ссылку на APK в системном браузере (Chrome скачает файл в «Загрузки»). */
async function openUpdateInBrowser(url: string): Promise<boolean> {
  const browser = bridge()?.Plugins?.Browser;
  if (browser) {
    try {
      await browser.open({ url });
      return true;
    } catch {
      // Попробуем обычное окно ниже.
    }
  }
  try {
    window.open(url, '_blank', 'noopener,noreferrer');
    return true;
  } catch {
    return false;
  }
}

/**
 * APK_UPDATER: запускает установку обновления (кнопка «Обновить приложение»).
 * На сборках до 1.0.9 — через браузер (см. UPDATE_LEGACY_PATH), на новых — нативный плагин.
 */
export async function installAppUpdate(update: AppUpdate): Promise<UpdateInstallResult> {
  const installed = await currentAppVersion();
  if (usesBrowserUpdateFallback(installed)) {
    return (await openUpdateInBrowser(update.browserUrl ?? update.url)) ? 'browser' : 'failed';
  }
  const updater = bridge()?.Plugins?.ApkUpdater;
  if (!updater) return 'failed';
  try {
    await updater.downloadAndInstall({ url: update.url });
    return 'started';
  } catch (error) {
    const code = (error as { code?: string } | undefined)?.code;
    return code === 'INSTALL_PERMISSION_DENIED' ? 'permission' : 'failed';
  }
}

/** Полоса обновления: ненавязчивая, закрывается, ставит APK через нативный плагин. */
/**
 * APK_UPDATER: отдаём ссылку нативному плагину — он скачивает APK через DownloadManager
 * (прогресс в шторке) и сам открывает системный установщик. Раньше здесь открывался Custom Tab,
 * и Chrome бесконечно грузил страницу вместо установки файла.
 */
function installWithPlugin(
  updater: NonNullable<CapacitorPlugins['ApkUpdater']>,
  update: AppUpdate,
  button: HTMLButtonElement,
): void {
  const idleLabel = button.textContent ?? 'Обновить';
  button.disabled = true;
  button.style.opacity = '0.7';
  button.textContent = 'Загрузка…';

  const reset = (label: string) => {
    button.disabled = false;
    button.style.opacity = '1';
    button.textContent = label;
  };

  void updater.addListener('updateFailed', () => reset(idleLabel));

  updater.downloadAndInstall({ url: update.url }).catch((error: unknown) => {
    const code = (error as { code?: string } | undefined)?.code;
    reset(code === 'INSTALL_PERMISSION_DENIED' ? 'Разрешить установку' : 'Повторить');
  });
}

export function showUpdateBanner(update: AppUpdate): void {
  if (document.getElementById('conexy-update')) return;

  const bar = document.createElement('div');
  bar.id = 'conexy-update';
  bar.setAttribute('role', 'status');
  bar.style.cssText = [
    'position:fixed', 'left:12px', 'right:12px', 'bottom:calc(12px + env(safe-area-inset-bottom))',
    'z-index:2147483000', 'display:flex', 'align-items:center', 'gap:10px',
    'padding:10px 12px', 'border-radius:12px', 'background:#1b1d24', 'color:#f2f4f8',
    'font:14px/1.35 -apple-system,BlinkMacSystemFont,"Segoe UI",Roboto,sans-serif',
    'box-shadow:0 8px 24px rgba(0,0,0,.35)',
  ].join(';');

  const text = document.createElement('span');
  text.textContent = `Доступно обновление ${update.version}`;
  text.style.cssText = 'flex:1 1 auto';
  // Старые сборки не ставят APK сами — предупреждаем, что откроется браузер.
  void currentAppVersion().then((installed) => {
    if (usesBrowserUpdateFallback(installed)) {
      text.textContent = `Доступно обновление ${update.version} — скачайте APK в браузере`;
    }
  });

  const button = document.createElement('button');
  button.type = 'button';
  button.textContent = 'Обновить';
  button.style.cssText = [
    'flex:0 0 auto', 'border:0', 'border-radius:9px', 'padding:8px 14px', 'min-height:36px',
    'background:#0e7490', 'color:#fff', 'font:inherit', 'font-weight:600', 'cursor:pointer',
  ].join(';');
  button.addEventListener('click', () => {
    void (async () => {
      const installed = await currentAppVersion();
      if (usesBrowserUpdateFallback(installed)) {
        await openUpdateInBrowser(update.browserUrl ?? update.url);
        return;
      }
      const updater = bridge()?.Plugins?.ApkUpdater;
      if (updater) {
        installWithPlugin(updater, update, button);
        return;
      }
      // Сайт: нативного установщика нет, остаётся скачивание браузером.
      const browser = bridge()?.Plugins?.Browser;
      if (browser) void browser.open({ url: update.browserUrl ?? update.url });
      else window.location.href = update.browserUrl ?? update.url;
    })();
  });

  const close = document.createElement('button');
  close.type = 'button';
  close.setAttribute('aria-label', 'Закрыть');
  close.textContent = '✕';
  close.style.cssText = [
    'flex:0 0 auto', 'border:0', 'background:transparent', 'color:#9aa4b2',
    'font:inherit', 'cursor:pointer', 'padding:4px 6px', 'min-height:36px',
  ].join(';');
  close.addEventListener('click', () => bar.remove());

  bar.append(text, button, close);
  document.body.appendChild(bar);
}

/** Native distribution channel, baked into the Play WebView by Capacitor; not an entitlement. */
export function isPlayConsumptionOnly(): boolean {
  return isNativeAndroid() && /(?:^|\s)ConexyPlayStore\/1(?:\s|$)/.test(window.navigator.userAgent);
}
