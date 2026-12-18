import { useCallback, useEffect, useRef, useState } from 'react';
import { useTranslation } from 'react-i18next';
import {
  getDevToken,
  changePassword as apiChangePassword,
  forgotPassword as apiForgotPassword,
  getMe,
  getSession,
  exchangeMobileHandoff,
  login as apiLogin,
  logout as apiLogout,
  resendVerificationCode as apiResendCode,
  resetPassword as apiResetPassword,
  startRegistration as apiStartRegistration,
  verifyEmail as apiVerifyEmail,
  type VerificationChallenge,
} from '../api/conexyApi';
import { onTokenRefreshed, onUnauthorized } from '../api/client';
import type { UserProfile } from '../types/api';
import { userIdFromToken } from '../utils/authToken';
import { isMobileApp, takePkceVerifier } from '../utils/mobile';

const STORAGE_KEY = 'conexy_auth';

/** Refresh the token this far ahead of its expiry so it never lapses mid-session. */
const REFRESH_MARGIN_MS = 60_000;

// DEV_TOKEN_SAME_USER: добавлено 2026-09-24 (L1) — setTimeout хранит задержку в int32: всё, что
// больше 2^31−1 мс (~24.8 суток), срабатывает НЕМЕДЛЕННО. 30-дневный токен email-входа давал
// задержку ~2.59e9 мс → мгновенное «обновление» → в Development новый случайный пользователь.
const MAX_TIMEOUT_MS = 2_147_483_647;

// PROFILE_RETRY: добавлено 2026-09-24 (L13) — /auth/me после 502/обрыва сети повторяется с
// нарастающей паузой, а не оставляет приложение без меню аккаунта до перезагрузки.
const PROFILE_RETRY_DELAYS_MS = [1_000, 2_000, 4_000, 8_000, 15_000, 30_000];

// DEV_TOKEN_SAME_USER: id dev-пользователя живёт отдельно от токена: токен может быть очищен
// (отозван, истёк), а следующий dev-токен всё равно должен выдаваться ТОМУ ЖЕ пользователю, иначе
// каждая перезагрузка в Development начиналась бы с нового пустого аккаунта.
const DEV_USER_KEY = 'conexy_dev_user';

/** 5xx, 408/429 and "no response at all" are worth retrying; 401/403/404 are answers, not glitches. */
function isRetryableProfileError(e: unknown): boolean {
  const status = statusOf(e);
  return status === undefined || status >= 500 || status === 408 || status === 429;
}

function statusOf(e: unknown): number | undefined {
  return (e as { response?: { status?: number } } | null)?.response?.status;
}

interface StoredAuth {
  token: string;
  expiresAtUtc: string;
}

/**
 * MOBILE_SESSION_KEEP: на сайте постоянная сессия — только HttpOnly-cookie, JWT в localStorage не
 * держим (SESSION_COOKIE_ONLY, чтобы будущий XSS не увёл bearer-токен). Внутри Android-оболочки
 * cookie WebView может потеряться (сброс данных приложения, переустановка, выгрузка процесса), и
 * тогда приложение оставалось без входа. Поэтому родному приложению разрешаем свой запасной токен:
 * его WebView грузит только наш origin, а скрипты в артефактах на Android выключены.
 */
function keepsOwnToken(): boolean {
  try {
    return isMobileApp();
  } catch {
    return false;
  }
}

function readStoredToken(): string | null {
  if (!keepsOwnToken()) {
    // SESSION_COOKIE_ONLY (web): a second bearer copy in Web Storage defeats the cookie protection.
    try {
      localStorage.removeItem(STORAGE_KEY);
    } catch {
      // Storage can be unavailable; cookie authentication still works.
    }
    return null;
  }
  try {
    const raw = localStorage.getItem(STORAGE_KEY);
    if (!raw) return null;
    const parsed = JSON.parse(raw) as StoredAuth;
    if (!parsed.token || !parsed.expiresAtUtc) return null;
    if (new Date(parsed.expiresAtUtc).getTime() <= Date.now()) return null;
    return parsed.token;
  } catch {
    return null;
  }
}

function readStoredExpiry(): number | null {
  if (!keepsOwnToken()) return null;
  try {
    const raw = localStorage.getItem(STORAGE_KEY);
    if (!raw) return null;
    const parsed = JSON.parse(raw) as StoredAuth;
    if (!parsed.expiresAtUtc) return null;
    const ms = new Date(parsed.expiresAtUtc).getTime();
    return Number.isFinite(ms) ? ms : null;
  } catch {
    return null;
  }
}

function storeAuth(token: string, expiresAtUtc: string): void {
  try {
    if (!keepsOwnToken()) {
      // SESSION_COOKIE_ONLY (web): token lives only in React/interceptor memory.
      localStorage.removeItem(STORAGE_KEY);
      return;
    }
    localStorage.setItem(STORAGE_KEY, JSON.stringify({ token, expiresAtUtc }));
  } catch {
    // Storage can be unavailable; the in-memory token still covers this run.
  }
}

function clearStoredAuth(): void {
  try {
    localStorage.removeItem(STORAGE_KEY);
  } catch {
    // ignore
  }
}

function readDevUserId(): string | null {
  try {
    return localStorage.getItem(DEV_USER_KEY);
  } catch {
    return null;
  }
}

function storeDevUserId(userId: string | null): void {
  try {
    if (userId) localStorage.setItem(DEV_USER_KEY, userId);
    else localStorage.removeItem(DEV_USER_KEY);
  } catch {
    // ignore
  }
}

/** True when the dev-token request failed with 404 (endpoint disabled outside Development). */
function isNotFoundError(e: unknown): boolean {
  return statusOf(e) === 404;
}

// EMAIL_AUTH: добавлено 2026-09-19
/** Extracts the backend's structured error code ({ code, message }) so the UI can translate it. */
function extractAuthErrorCode(e: unknown): string | null {
  const err = e as { response?: { data?: { code?: string } } } | null;
  return err?.response?.data?.code ?? null;
}

// AUTH_RATE_LIMIT: добавлено 2026-09-24 (M20) — 429 TOO_MANY_ATTEMPTS несёт паузу в теле
// (`retryAfterSeconds`) и в заголовке Retry-After.
function retryAfterSeconds(e: unknown): number | null {
  const response = (e as {
    response?: { data?: { retryAfterSeconds?: unknown }; headers?: Record<string, unknown> };
  } | null)?.response;
  const fromBody = Number(response?.data?.retryAfterSeconds);
  if (Number.isFinite(fromBody) && fromBody > 0) return Math.ceil(fromBody);
  const fromHeader = Number(response?.headers?.['retry-after']);
  return Number.isFinite(fromHeader) && fromHeader > 0 ? Math.ceil(fromHeader) : null;
}

type Translate = (key: string, options?: Record<string, unknown>) => string;

// EMAIL_VERIFICATION: добавлено 2026-09-24 — сколько попыток ввести код осталось (сервер считает их
// сам, форма только показывает).
function attemptsLeft(e: unknown): number | null {
  const value = Number((e as { response?: { data?: { attemptsLeft?: unknown } } } | null)?.response?.data?.attemptsLeft);
  return Number.isFinite(value) && value > 0 ? Math.floor(value) : null;
}

/** Maps a backend error code to a localized message via the i18n <c>errors.*</c> namespace. */
function authErrorMessage(e: unknown, t: Translate): string {
  const code = extractAuthErrorCode(e) ?? (statusOf(e) === 429 ? 'too_many_attempts' : null);
  if (code === 'too_many_attempts') {
    const seconds = retryAfterSeconds(e);
    return seconds
      ? `${t('errors.too_many_attempts')} ${t('sync.retryAfter', { seconds })}`
      : t('errors.too_many_attempts');
  }
  if (code === 'invalid_code') {
    const left = attemptsLeft(e);
    return left ? t('errors.invalid_code_left', { count: left }) : t('errors.invalid_code');
  }
  if (code === 'resend_cooldown') {
    const seconds = retryAfterSeconds(e);
    return seconds ? t('errors.resend_cooldown', { seconds }) : t('errors.resend_cooldown_short');
  }
  if (code) {
    const key = `errors.${code}`;
    // i18next returns the key unchanged when a translation is missing.
    if (t(key) !== key) return t(key);
  }
  return t('errors.default');
}

// GITHUB_OAUTH: изменено 2026-09-24 — коды, с которыми колбэк GitHub возвращает на `/?auth=error`:
// `github_auth_failed` и `too_many_attempts`.
function githubErrorMessage(code: string | null, t: Translate): string {
  if (code === 'too_many_attempts') return t('errors.too_many_attempts');
  return t('errors.github_auth');
}

// DOMAIN_SSO: cookies remain host-only. Prepare a browser-bound exchange on this origin before
// asking the partner domain for a session, and use it only in the browser (not the Android shell).
const PRODUCT_PARTNER_HOSTS: Record<string, string> = {
  'conexy.ru': 'conexyai.ru',
  'www.conexy.ru': 'conexyai.ru',
  'conexyai.ru': 'conexy.ru',
  'www.conexyai.ru': 'conexy.ru',
};
const SSO_ATTEMPT_KEY = 'conexy_sso_attempted';

/** A failed/unsupported preparation falls through to regular sign-in instead of a dead-end page. */
async function redirectForDomainSso(isCancelled: () => boolean): Promise<boolean> {
  if (isMobileApp() || window.location.protocol !== 'https:' || isCancelled()) return false;
  const partner = PRODUCT_PARTNER_HOSTS[window.location.hostname.toLowerCase()];
  if (!partner) return false;
  try {
    if (window.sessionStorage.getItem(SSO_ATTEMPT_KEY)) return false;
    window.sessionStorage.setItem(SSO_ATTEMPT_KEY, '1');
  } catch {
    // When storage is unavailable, the server's sso=none result still prevents a loop.
  }

  const controller = new AbortController();
  const timeout = window.setTimeout(() => controller.abort(), 5_000);
  try {
    const { pathname, search, hash } = window.location;
    const response = await fetch('/api/auth/domain/prepare', {
      method: 'POST',
      headers: { 'Content-Type': 'application/json' },
      credentials: 'same-origin',
      cache: 'no-store',
      signal: controller.signal,
      body: JSON.stringify({ sourceHost: partner, next: pathname + search + hash }),
    });
    if (!response.ok || isCancelled()) return false;
    const preparation = await response.json() as { url?: unknown };
    if (typeof preparation.url !== 'string' || isCancelled()) return false;
    const url = new URL(preparation.url);
    if (url.origin !== `https://${partner}` || url.pathname !== '/api/auth/domain/start') return false;
    window.location.replace(url.href);
    return true;
  } catch {
    return false;
  } finally {
    window.clearTimeout(timeout);
  }
}

/**
 * Authentication hook. On mount it first tries the httpOnly session cookie (GitHub OAuth or
 * email login) via <c>GET /api/auth/session</c>. The website keeps no bearer copy (cookie only);
 * the Android shell keeps its own token as a fallback, because the WebView cookie store can be
 * lost independently of the app. Exposes <c>login</c>, <c>register</c> and <c>logout</c> for the
 * auth UI, plus the current <c>user</c> profile.
 */
export function useAuth() {
  const { t } = useTranslation();
  const [token, setToken] = useState<string | null>(readStoredToken);
  const [user, setUser] = useState<UserProfile | null>(null);
  const [error, setError] = useState<string | null>(null);
  const [authUnavailable, setAuthUnavailable] = useState(false);
  // EMAIL_AUTH: добавлено 2026-09-19 — true until the initial /api/auth/session probe
  // concludes, so the UI does not flash an "not authenticated" state prematurely.
  const [initializing, setInitializing] = useState(true);
  // PROFILE_RETRY: /auth/me окончательно не удался (после всех повторов) — UI показывает ошибку
  // с кнопкой «Повторить» вместо вечной «Загрузки…».
  const [profileFailed, setProfileFailed] = useState(false);
  const [profileAttempt, setProfileAttempt] = useState(0);
  const refreshTimerRef = useRef<number | null>(null);
  // DEV_TOKEN_SAME_USER: актуальный токен для таймера обновления (эффект ниже живёт весь срок хука).
  const tokenRef = useRef(token);
  tokenRef.current = token;
  const expiredTimerRef = useRef<number | null>(null);
  const tRef = useRef(t);
  tRef.current = t;

  // SESSION_REVOKED: сообщение «сессия закончилась» гаснет само — от пользователя нужен только вход.
  const showSessionExpired = useCallback(() => {
    const message = tRef.current('sync.sessionExpired');
    setError(message);
    if (expiredTimerRef.current) window.clearTimeout(expiredTimerRef.current);
    expiredTimerRef.current = window.setTimeout(() => {
      setError((current) => (current === message ? null : current));
    }, 10_000);
  }, []);

  useEffect(() => {
    let cancelled = false;

    /** Fetches a development token for the same user; false when there is none to be had. */
    const refresh = async (): Promise<boolean> => {
      try {
        // DEV_TOKEN_SAME_USER: обновляем токен ТОГО ЖЕ пользователя. Без userId dev-эндпоинт
        // создаёт нового случайного пользователя — вместе с пустым списком чатов.
        const currentUserId = userIdFromToken(tokenRef.current ?? readStoredToken()) ?? readDevUserId();
        const res = await getDevToken(currentUserId ?? undefined);
        if (cancelled) return false;
        storeAuth(res.token, res.expiresAtUtc);
        storeDevUserId(userIdFromToken(res.token));
        setToken(res.token);
        setAuthUnavailable(false);
        setError(null);
        scheduleRefresh(new Date(res.expiresAtUtc).getTime());
        return true;
      } catch (e) {
        if (cancelled) return false;
        if (isNotFoundError(e)) {
          setAuthUnavailable(true);
        } else {
          console.warn('[useAuth] dev token unavailable', { error: String(e) });
        }
        return false;
      }
    };

    const scheduleRefresh = (expiresAtMs: number) => {
      if (refreshTimerRef.current) window.clearTimeout(refreshTimerRef.current);
      const delay = expiresAtMs - Date.now() - REFRESH_MARGIN_MS;
      // DEV_TOKEN_SAME_USER: длинную задержку проходим «ступеньками» не длиннее int32 и на
      // каждой ступеньке пересчитываем остаток, а не обновляем токен раньше срока.
      if (delay > MAX_TIMEOUT_MS) {
        refreshTimerRef.current = window.setTimeout(() => scheduleRefresh(expiresAtMs), MAX_TIMEOUT_MS);
        return;
      }
      refreshTimerRef.current = window.setTimeout(() => void refresh(), Math.max(delay, 0));
    };

    // DEV_TOKEN_SAME_USER: токен, обновлённый HTTP-клиентом по 401, сохраняется и здесь — иначе
    // следующий рендер вернул бы в клиент старый, уже отвергнутый токен.
    const unsubscribeRefresh = onTokenRefreshed((res) => {
      if (cancelled) return;
      storeAuth(res.token, res.expiresAtUtc);
      setToken(res.token);
      const expires = new Date(res.expiresAtUtc).getTime();
      if (Number.isFinite(expires)) scheduleRefresh(expires);
    });

    // SESSION_REVOKED: добавлено 2026-09-24 (M19) — сервер отверг текущий токен (отозван выходом
    // на другом устройстве или админом, устарел без версии, пользователь удалён). Одна точка
    // очистки для REST и хаба: приложение переходит в состояние «не вошёл», без циклов повторов.
    const unsubscribeUnauthorized = onUnauthorized(() => {
      if (cancelled) return;
      if (refreshTimerRef.current) window.clearTimeout(refreshTimerRef.current);
      clearStoredAuth();
      tokenRef.current = null;
      setToken(null);
      setUser(null);
      showSessionExpired();
    });

    // GITHUB_OAUTH: добавлено 2026-09-19 — surface a failed GitHub login (callback redirects
    // here with ?auth=error&message=...) and strip the query string from the address bar.
    const query = new URLSearchParams(window.location.search);
    if (query.get('auth') === 'error') {
      setError(githubErrorMessage(query.get('message'), tRef.current));
      window.history.replaceState(null, '', window.location.pathname + window.location.hash);
    }

    // DOMAIN_SSO: соседний домен ответил «входа нет» — убираем пометку из адреса, чтобы она не
    // осела в закладке или в ссылке, которой человек поделится.
    const suppressDomainSso = query.getAll('sso').includes('none');
    if (suppressDomainSso) {
      query.delete('sso');
      const rest = query.toString();
      window.history.replaceState(
        null,
        '',
        window.location.pathname + (rest ? `?${rest}` : '') + window.location.hash,
      );
    }

    const init = async () => {
      // MOBILE_HANDOFF: приложение вернулось из системного браузера с одноразовым кодом.
      // Меняем его на сессию и убираем код из адреса, чтобы он не осел в истории.
      const handoff = new URLSearchParams(window.location.search).get('handoff');
      if (handoff) {
        try {
          const exchanged = await exchangeMobileHandoff(handoff, takePkceVerifier());
          if (cancelled) return;
          storeAuth(exchanged.token, exchanged.expiresAtUtc);
          tokenRef.current = exchanged.token;
          setToken(exchanged.token);
          setAuthUnavailable(false);
          setError(null);
          setInitializing(false);
          query.delete('handoff');
          window.history.replaceState(null, '', window.location.pathname + (query.size ? '?' + query.toString() : '') + window.location.hash);
          return;
        } catch (e) {
          if (cancelled) return;
          console.warn('[useAuth] handoff failed', statusOf(e));
          window.history.replaceState(null, '', window.location.pathname + window.location.hash);
        }
      }

      const storedToken = readStoredToken();

      // GITHUB_OAUTH: добавлено 2026-09-19 — prefer the httpOnly session cookie.
      try {
        const session = await getSession();
        if (cancelled) return;
        storeAuth(session.token, session.expiresAtUtc);
        setToken(session.token);
        setAuthUnavailable(false);
        setError(null);
        setInitializing(false);
        return;
      } catch (e) {
        if (cancelled) return;
        if (statusOf(e) === 401) {
          // DOMAIN_SSO: на этом домене входа нет — возможно, он есть на соседнем. Уходим на
          // переход за одноразовым кодом и возвращаемся сюда уже с сессией. Только для сайта:
          // в приложении это выбросило бы пользователя в Chrome (см. redirectForDomainSso).
          if (!suppressDomainSso && !storedToken && await redirectForDomainSso(() => cancelled)) return;
          if (cancelled) return;
          // MOBILE_SESSION_KEEP: в приложении есть свой запасной bearer-токен — продолжаем с ним.
          // Если он действительно отозван, первый же запрос с ним даст 401 и onUnauthorized
          // штатно завершит сессию с понятным сообщением.
          if (storedToken) {
            tokenRef.current = storedToken;
            setToken(storedToken);
            setInitializing(false);
            return;
          }
          // SESSION_COOKIE_LOST: 401 от /auth/session означает только «нет валидной cookie» — а не
          // «нет аккаунта». Cookie живёт отдельно от токена: её могут не проставить (http вместо https
          // для Secure-cookie), потерять (блокировка cookie, ITP в Safari, чистка браузера) или она
          // могла истечь раньше. Раньше при этом сохранённый токен ВЫБРАСЫВАЛСЯ, хотя жил своим сроком,
          // — вход не переживал даже перезагрузку страницы, что и выглядело как «сессия кончается
          // мгновенно». Пока токен не истёк (readStoredToken отсеивает истекшие), продолжаем с ним:
          // если он действительно отозван, первый же запрос с ним даст 401 и штатная единая точка
          // очистки (onUnauthorized) завершит сессию с понятным сообщением.
          const refreshed = await refresh();
          if (cancelled) return;
          if (!refreshed && storedToken) {
            tokenRef.current = storedToken;
            setToken(storedToken);
          }
          setInitializing(false);
          return;
        }
        console.log('[useAuth] session probe failed (falling back):', e);
      }

      // Offline / 5xx: keep a stored token until the API itself says otherwise (onUnauthorized).
      const expiry = readStoredExpiry();
      if (expiry !== null && expiry > Date.now()) {
        scheduleRefresh(expiry);
      } else {
        void refresh();
      }
      setInitializing(false);
    };

    // StrictMode повторно монтирует эффект. Первый запуск не должен расходовать одноразовый код.
    queueMicrotask(() => { if (!cancelled) void init(); });

    return () => {
      cancelled = true;
      unsubscribeRefresh();
      unsubscribeUnauthorized();
      if (refreshTimerRef.current) window.clearTimeout(refreshTimerRef.current);
      if (expiredTimerRef.current) window.clearTimeout(expiredTimerRef.current);
    };
  }, [showSessionExpired]);

  // SESSION_ISOLATION: добавлено 2026-09-24 (H10) — профиль прошлого аккаунта не должен
  // показываться, пока грузится профиль нового (обновление токена того же пользователя его не трогает).
  const profileUserId = userIdFromToken(token);
  useEffect(() => {
    setUser(null);
  }, [profileUserId]);

  // EMAIL_AUTH: добавлено 2026-09-19 — load the user profile whenever we have a token.
  // PROFILE_RETRY: изменено 2026-09-24 (L13) — с повторами после 5xx/сетевых ошибок.
  useEffect(() => {
    if (!token) {
      setUser(null);
      setProfileFailed(false);
      return;
    }

    let cancelled = false;
    let timer: number | null = null;
    setProfileFailed(false);

    const attempt = (n: number) => {
      getMe()
        .then((profile) => {
          if (cancelled) return;
          setUser(profile);
          setProfileFailed(false);
        })
        .catch((e: unknown) => {
          if (cancelled) return;
          if (isRetryableProfileError(e) && n < PROFILE_RETRY_DELAYS_MS.length) {
            console.warn('[useAuth] /auth/me failed; retrying', { attempt: n + 1, error: String(e) });
            timer = window.setTimeout(() => attempt(n + 1), PROFILE_RETRY_DELAYS_MS[n]);
            return;
          }
          console.warn('[useAuth] /auth/me failed for good', { error: String(e) });
          setProfileFailed(true);
        });
    };
    attempt(0);

    return () => {
      cancelled = true;
      if (timer !== null) window.clearTimeout(timer);
    };
  }, [token, profileAttempt]);

  /** Loads the profile again after it failed for good (the "Retry" button). */
  const reloadProfile = useCallback(() => setProfileAttempt((n) => n + 1), []);

  const applyToken = useCallback((res: { token: string; expiresAtUtc: string }) => {
    storeAuth(res.token, res.expiresAtUtc);
    setToken(res.token);
    setAuthUnavailable(false);
    setError(null);
  }, []);

  const login = useCallback(
    async (email: string, password: string) => {
      try {
        applyToken(await apiLogin(email, password));
      } catch (e) {
        throw new Error(authErrorMessage(e, t));
      }
    },
    [applyToken, t],
  );

  // EMAIL_VERIFICATION: изменено 2026-09-24 — регистрация возвращает задачу подтверждения, а не
  // сессию: пароль уходит на сервер, там он ждёт кода, и только confirmEmail выдаёт токен.
  const register = useCallback(
    async (email: string, password: string, acceptedPolicy: boolean, ageAttested: boolean): Promise<VerificationChallenge> => {
      try {
        return await apiStartRegistration(email, password, acceptedPolicy, ageAttested);
      } catch (e) {
        throw new Error(authErrorMessage(e, t));
      }
    },
    [t],
  );

  // EMAIL_VERIFICATION: ввод кода из письма — здесь появляется сессия.
  const confirmEmail = useCallback(
    async (email: string, code: string) => {
      try {
        applyToken(await apiVerifyEmail(email, code));
      } catch (e) {
        throw Object.assign(new Error(authErrorMessage(e, t)), { authCode: extractAuthErrorCode(e) });
      }
    },
    [applyToken, t],
  );

  // EMAIL_VERIFICATION: повторная отправка; сервер отвечает своим кулдауном, чтобы форма показала
  // отсчёт, даже если она его потеряла.
  const resendCode = useCallback(
    async (email: string): Promise<number> => {
      try {
        const res = await apiResendCode(email);
        return res.resendCooldownSeconds;
      } catch (e) {
        throw Object.assign(new Error(authErrorMessage(e, t)), { authCode: extractAuthErrorCode(e) });
      }
    },
    [t],
  );

  // PASSWORD_RESET: добавлено 2026-09-26
  /** Начинает сброс пароля: сервер проверяет адрес и шлёт код, сессии ещё нет. */
  const requestPasswordReset = useCallback(
    async (email: string): Promise<number> => {
      try {
        const challenge = await apiForgotPassword(email);
        return challenge.resendCooldownSeconds;
      } catch (e) {
        throw new Error(authErrorMessage(e, t));
      }
    },
    [t],
  );

  // PASSWORD_RESET: добавлено 2026-09-26 — подтверждение кода вместе с новым паролем: сервер меняет
  // пароль, отзывает все старые сессии и выдаёт новую, поэтому здесь появляется токен.
  const resetPassword = useCallback(
    async (email: string, code: string, newPassword: string) => {
      try {
        applyToken(await apiResetPassword(email, code, newPassword));
      } catch (e) {
        throw new Error(authErrorMessage(e, t));
      }
    },
    [applyToken, t],
  );

  // CHANGE_PASSWORD: смена пароля из настроек (текущий пароль + новый). Как и сброс, сервер
  // отзывает остальные сессии и выдаёт новую текущему устройству.
  const changePassword = useCallback(
    async (currentPassword: string, newPassword: string) => {
      try {
        applyToken(await apiChangePassword(currentPassword, newPassword));
      } catch (e) {
        throw new Error(authErrorMessage(e, t));
      }
    },
    [applyToken, t],
  );

  // SESSION_REVOKED: изменено 2026-09-24 (M19) — выход отзывает токен на сервере (Bearer + cookie),
  // а локальное состояние аккаунта (чаты, хаб, ходы) App чистит по смене пользователя (H10).
  const logout = useCallback(async () => {
    try {
      await apiLogout(tokenRef.current);
    } catch {
      // The cookie might already be gone; still clear local state.
    }
    if (refreshTimerRef.current) window.clearTimeout(refreshTimerRef.current);
    clearStoredAuth();
    storeDevUserId(null);
    tokenRef.current = null;
    setToken(null);
    setUser(null);
    setAuthUnavailable(false);
    setError(null);
  }, []);

  return {
    token,
    user,
    error,
    authUnavailable,
    initializing,
    profileFailed,
    reloadProfile,
    login,
    register,
    confirmEmail,
    resendCode,
    // PASSWORD_RESET: добавлено 2026-09-26
    requestPasswordReset,
    resetPassword,
    // CHANGE_PASSWORD: добавлено 2026-11-21
    changePassword,
    logout,
  };
}
