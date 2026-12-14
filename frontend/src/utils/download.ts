import { getNativePlugin } from './mobile';

/**
 * How long the object URL outlives the click. Revoking it synchronously right after `a.click()`
 * can cancel the download in Safari / iOS, which start reading the blob asynchronously
 * (review L5); 40 s is the delay FileSaver.js settled on.
 */
const REVOKE_DELAY_MS = 40_000;

/** Saves a blob through a temporary link (the browser's regular download flow). */
export function triggerDownload(blob: Blob, fileName: string): void {
  const url = URL.createObjectURL(blob);
  const a = document.createElement('a');
  a.href = url;
  a.download = fileName;
  a.rel = 'noopener';
  document.body.appendChild(a);
  a.click();
  a.remove();
  // DOWNLOAD_REVOKE: добавлено 2026-09-24 — отзываем URL с задержкой, а не сразу после клика.
  window.setTimeout(() => URL.revokeObjectURL(url), REVOKE_DELAY_MS);
}

// DOWNLOAD_NATIVE: в Android-оболочке blob-ссылки не скачиваются (WebView без DownloadListener),
// поэтому файл уходит в нативный плагин FileOpener: save() кладёт его в «Загрузки», а старые APK
// умеют только open() — тогда открываем системное приложение. В вебе остаётся обычное скачивание.

interface FileOpenerPayload {
  fileName: string;
  contentType: string;
  base64: string;
}

export interface FileOpener {
  open: (options: FileOpenerPayload) => Promise<{ opened: boolean }>;
  /** Необязателен: в APK до появления save() его нет. */
  save?: (options: FileOpenerPayload) => Promise<{ saved?: boolean; fileName?: string; uri?: string; path?: string }>;
}

/** Предел нативного плагина на файл (FileOpenerPlugin.MAX_BYTES) — больше не передаём. */
const MAX_NATIVE_BYTES = 40_000_000;

export type SaveVia = 'native-save' | 'native-open' | 'share' | 'browser' | 'none';

export interface SaveResult {
  /** Файл сохранён/передан: веб-скачивание, нативный save/open или системная шторка. */
  ok: boolean;
  via: SaveVia;
  /** Имя, под которым файл реально сохранён (нативный save может его уточнить). */
  fileName: string;
}

/** Blob → base64 без data:-префикса: нативный мост принимает только строки. */
export function blobToBase64(blob: Blob): Promise<string> {
  return new Promise((resolve, reject) => {
    const reader = new FileReader();
    reader.onload = () => {
      const result = String(reader.result ?? '');
      const comma = result.indexOf(',');
      resolve(comma >= 0 ? result.slice(comma + 1) : result);
    };
    reader.onerror = () => reject(reader.error ?? new Error('Failed to read file'));
    reader.readAsDataURL(blob);
  });
}

/** Коды, при которых open() отклонит тот же файл по той же причине — повторять вызов незачем. */
const FATAL_NATIVE_CODES = new Set(['TOO_LARGE', 'UNTRUSTED_ORIGIN', 'NO_DATA']);

function errorCode(error: unknown): string {
  const code = (error as { code?: unknown } | null | undefined)?.code;
  return typeof code === 'string' ? code : '';
}

// DOWNLOAD_WEBVIEW: во встроенных WebView мобильных приложений (Telegram, VK, Instagram, ...)
// клик по blob-ссылке часто молча ничего не делает. Для них — и только если браузер умеет
// Web Share с файлами — пробуем системную шторку «Поделиться». Обычные браузеры и десктоп
// сюда не попадают и скачивают файл как раньше.
const IN_APP_WEBVIEW =
  /(?:;\s*wv\)|\bFBAN\/|\bFBAV\/|\bInstagram\b|\bLine\/|\bMicroMessenger\b|\bTelegram\b|\bVKAndroidApp\/|\bTwitter\b)/i;

async function shareInWebView(blob: Blob, fileName: string): Promise<boolean> {
  if (!IN_APP_WEBVIEW.test(navigator.userAgent)) return false;
  if (typeof navigator.share !== 'function' || typeof navigator.canShare !== 'function') return false;
  try {
    const file = new File([blob], fileName, { type: blob.type || 'application/octet-stream' });
    if (!navigator.canShare({ files: [file] })) return false;
    await navigator.share({ files: [file], title: fileName });
    return true;
  } catch (error) {
    // Закрытая пользователем шторка — не ошибка: второй раз ничего не показываем.
    return (error as { name?: string } | null)?.name === 'AbortError';
  }
}

/**
 * DOWNLOAD_NATIVE: единая точка «Скачать» для веба и Android-приложения.
 * Нативный FileOpener.save() → (если его нет или он не смог) FileOpener.open() → в вебе share
 * для встроенных WebView → обычное скачивание браузером. Не бросает: результат в SaveResult.
 */
export async function saveBlobFile(blob: Blob, fileName: string, contentType?: string): Promise<SaveResult> {
  const type = contentType || blob.type || 'application/octet-stream';
  const opener = getNativePlugin<FileOpener>('FileOpener');

  if (opener) {
    // Больше лимита плагина не отдаём: base64 такого размера только зря нагрузит мост.
    if (blob.size > MAX_NATIVE_BYTES) return { ok: false, via: 'none', fileName };

    let base64: string;
    try {
      base64 = await blobToBase64(blob);
    } catch {
      return { ok: false, via: 'none', fileName };
    }
    const payload: FileOpenerPayload = { fileName, contentType: type, base64 };

    let fatal = false;
    if (typeof opener.save === 'function') {
      try {
        const saved = await opener.save(payload);
        if (saved?.saved !== false) {
          return { ok: true, via: 'native-save', fileName: saved?.fileName || fileName };
        }
      } catch (error) {
        // Старый APK без save() (UNIMPLEMENTED) или отказ в разрешении — пробуем open().
        fatal = FATAL_NATIVE_CODES.has(errorCode(error));
      }
    }
    if (!fatal) {
      try {
        await opener.open(payload);
        return { ok: true, via: 'native-open', fileName };
      } catch {
        // Ни save(), ни open() не сработали — вызывающий код покажет ошибку.
      }
    }
    return { ok: false, via: 'none', fileName };
  }

  if (await shareInWebView(blob, fileName)) return { ok: true, via: 'share', fileName };
  try {
    triggerDownload(blob, fileName);
  } catch {
    return { ok: false, via: 'none', fileName };
  }
  return { ok: true, via: 'browser', fileName };
}
