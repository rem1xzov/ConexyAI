// SERVER_STT_FALLBACK: добавлено 2026-12-07 — запасной путь диктовки: браузерный/нативный
// распознаватель не сработал, поэтому записываем микрофон сами, конвертируем в 16 кГц mono PCM16 LE
// и отдаём на сервер (`POST /api/speech/recognize`, локальный Whisper — без внешних ключей).

import { recognizeSpeech } from '../api/conexyApi';

/** Сколько PCM отправляем максимум: сервер принимает ~45 с (16 000 Гц × 2 байта × 45 ≈ 1,44 МБ). */
export const SERVER_STT_MAX_PCM_BYTES = 16_000 * 2 * 45;

/** Сервер принимает не короче 0,5 с (16 000 байт при 16 кГц mono PCM16) — не тратим запрос зря. */
const SERVER_STT_MIN_PCM_BYTES = 16_000 * 2 * 0.5;

/** 16 кГц — формат, который ждёт серверный STT. */
const TARGET_SAMPLE_RATE = 16_000;

/**
 * Почему запасное распознавание не дало текста. `service-unavailable` — сервер сам сказал, что
 * распознавание выключено; `network` — не достучались/не дождались ответа; `no-speech` — речь не
 * разобрали (или аудио слишком короткое); `failed` — локальная ошибка записи/декодирования.
 */
export type ServerSttFailure = 'service-unavailable' | 'network' | 'no-speech' | 'failed';

/** Ошибка запасного распознавания с машинным кодом причины — из него InputBar выбирает текст. */
export class ServerSttError extends Error {
  readonly failure: ServerSttFailure;

  constructor(failure: ServerSttFailure, message?: string) {
    super(message ?? failure);
    this.name = 'ServerSttError';
    this.failure = failure;
  }
}

/**
 * Можно ли вообще записать и отправить аудио в этом окружении. Проверяется ДО старта записи:
 * на HTTP (не secure context) getUserMedia недоступен, а без MediaRecorder/AudioContext запись
 * не собрать. На Android-обёртке всё это есть (MainActivity выдаёт RECORD_AUDIO).
 */
export function isServerSttRecordingSupported(): boolean {
  if (typeof window === 'undefined') return false;
  if (!window.isSecureContext) return false;
  if (!navigator.mediaDevices?.getUserMedia) return false;
  if (typeof MediaRecorder === 'undefined') return false;
  const hasAudioContext =
    typeof AudioContext !== 'undefined' ||
    typeof (window as unknown as { webkitAudioContext?: unknown }).webkitAudioContext !== 'undefined';
  const hasOfflineContext =
    typeof OfflineAudioContext !== 'undefined' ||
    typeof (window as unknown as { webkitOfflineAudioContext?: unknown }).webkitOfflineAudioContext !== 'undefined';
  return hasAudioContext && hasOfflineContext;
}

/** MIME записи: сначала Opus в WebM (Chrome/Edge/Android WebView), потом что браузер сам умеет. */
export function pickRecorderMimeType(): string | undefined {
  if (typeof MediaRecorder.isTypeSupported !== 'function') return undefined;
  const candidates = [
    'audio/webm;codecs=opus',
    'audio/webm',
    'audio/ogg;codecs=opus',
    'audio/ogg',
    'audio/mp4',
  ];
  return candidates.find((candidate) => MediaRecorder.isTypeSupported(candidate));
}

function audioContextCtor(): typeof AudioContext | undefined {
  if (typeof AudioContext !== 'undefined') return AudioContext;
  return (window as unknown as { webkitAudioContext?: typeof AudioContext }).webkitAudioContext;
}

function offlineAudioContextCtor(): typeof OfflineAudioContext | undefined {
  if (typeof OfflineAudioContext !== 'undefined') return OfflineAudioContext;
  return (window as unknown as { webkitOfflineAudioContext?: typeof OfflineAudioContext }).webkitOfflineAudioContext;
}

/**
 * Ручной ресемплинг в 16 кГц mono (линейная интерполяция). Запасной путь, если
 * `OfflineAudioContext` не смог отрендерить 16 кГц (редкие WebView): без него диктовка ломалась бы
 * целиком на одном-единственном несовместимом движке.
 */
function resampleTo16kMono(buffer: AudioBuffer): Float32Array {
  const frames = Math.max(1, Math.ceil((buffer.length / buffer.sampleRate) * TARGET_SAMPLE_RATE));
  const channels = buffer.numberOfChannels;
  const step = buffer.sampleRate / TARGET_SAMPLE_RATE;
  const channelData: Float32Array[] = [];
  for (let channel = 0; channel < channels; channel++) channelData.push(buffer.getChannelData(channel));

  const output = new Float32Array(frames);
  for (let i = 0; i < frames; i++) {
    const position = i * step;
    const current = Math.min(buffer.length - 1, Math.floor(position));
    const next = Math.min(buffer.length - 1, current + 1);
    const weight = position - current;
    let sum = 0;
    for (let channel = 0; channel < channels; channel++) {
      const data = channelData[channel];
      sum += data[current] + (data[next] - data[current]) * weight;
    }
    output[i] = sum / channels;
  }
  return output;
}

/** Готовит mono 16 кГц Float32; основной путь — OfflineAudioContext (правильный downsample + микс). */
async function renderMono16k(decoded: AudioBuffer): Promise<Float32Array> {
  const OfflineCtx = offlineAudioContextCtor();
  if (!OfflineCtx) return resampleTo16kMono(decoded);

  const frames = Math.max(1, Math.ceil(decoded.duration * TARGET_SAMPLE_RATE));
  // Офлайн-контекст не держит микрофон и аудиоустройства, поэтому его не нужно закрывать (у
  // OfflineAudioContext close() и нет); хватает того, что закрывается декодирующий AudioContext.
  const offline = new OfflineCtx(1, frames, TARGET_SAMPLE_RATE);
  const source = offline.createBufferSource();
  source.buffer = decoded;
  source.connect(offline.destination);
  source.start(0);
  const rendered = await offline.startRendering();
  return rendered.getChannelData(0);
}

/**
 * MediaRecorder-blob (WebM/Opus, OGG, MP4…) → сырой 16 кГц mono PCM16 little-endian.
 * Декодирование и ресемплинг делает Web Audio; все контексты закрываются даже при ошибке.
 */
export async function decodeToPcm16kMono(blob: Blob): Promise<ArrayBuffer> {
  if (!blob || blob.size === 0) throw new ServerSttError('no-speech', 'empty recording');

  const AudioCtx = audioContextCtor();
  if (!AudioCtx) throw new ServerSttError('failed', 'AudioContext is unavailable');

  const arrayBuffer = await blob.arrayBuffer();
  const decodeContext = new AudioCtx();
  let decoded: AudioBuffer;
  try {
    decoded = await decodeContext.decodeAudioData(arrayBuffer);
  } catch (error) {
    throw new ServerSttError('failed', `Cannot decode recorded audio: ${String(error)}`);
  } finally {
    void decodeContext.close().catch(() => {});
  }

  let samples: Float32Array;
  try {
    samples = await renderMono16k(decoded);
  } catch (error) {
    // OfflineAudioContext не осилил 16 кГц — ресемплим сами, а не теряем всю запись.
    console.warn('[Dictation] OfflineAudioContext failed, falling back to manual resample', error);
    samples = resampleTo16kMono(decoded);
  }

  // Float32 (-1..1) → Int16 LE, как ждёт сервер.
  const pcm = new ArrayBuffer(samples.length * 2);
  const view = new DataView(pcm);
  for (let i = 0; i < samples.length; i++) {
    const sample = Math.max(-1, Math.min(1, samples[i]));
    view.setInt16(i * 2, sample < 0 ? sample * 0x8000 : sample * 0x7fff, true);
  }
  return pcm;
}

/** HTTP-статус/код ответа сервера → причина, из которой InputBar выбирает честный текст ошибки. */
function failureFromResponse(error: unknown): ServerSttFailure {
  const response = (error as { response?: { status?: number; data?: { error?: unknown } } } | undefined)?.response;
  const status = response?.status;
  const code = typeof response?.data?.error === 'string' ? response.data.error : undefined;
  if (code === 'AUDIO_EMPTY' || code === 'AUDIO_TOO_SHORT' || code === 'NO_SPEECH') return 'no-speech';
  if (code === 'SPEECH_UNAVAILABLE') return 'service-unavailable';
  if (code === 'SPEECH_UPSTREAM_FAILED' || code === 'SPEECH_TIMEOUT') return 'network';
  if (status === 422 || status === 400) return 'no-speech';
  if (status === 503) return 'service-unavailable';
  if (status === 502 || status === 504) return 'network';
  // Нет ответа (timeout/CORS/офлайн) или неожиданная ошибка — для пользователя это «сервис не ответил».
  const axiosCode = (error as { code?: string } | undefined)?.code;
  if (axiosCode === 'ECONNABORTED' || axiosCode === 'ERR_NETWORK' || status === undefined) return 'network';
  return 'failed';
}

/**
 * Записанное аудио → распознанный текст. Включает конвертацию в PCM16 16 кГц, обрезку до лимита
 * сервера и приведение ошибок API к машинным причинам (`ServerSttError`).
 */
export async function recognizeRecordedAudio(blob: Blob): Promise<string> {
  let pcm: ArrayBuffer;
  try {
    pcm = await decodeToPcm16kMono(blob);
  } catch (error) {
    if (error instanceof ServerSttError) throw error;
    throw new ServerSttError('failed', `Cannot convert recorded audio: ${String(error)}`);
  }

  if (pcm.byteLength < SERVER_STT_MIN_PCM_BYTES) {
    throw new ServerSttError('no-speech', 'recording is too short');
  }
  if (pcm.byteLength > SERVER_STT_MAX_PCM_BYTES) {
    pcm = pcm.slice(0, SERVER_STT_MAX_PCM_BYTES);
  }

  try {
    return await recognizeSpeech(pcm);
  } catch (error) {
    const failure = failureFromResponse(error);
    console.error('[Dictation] server STT failed:', failure, error);
    throw new ServerSttError(failure, `Server STT failed: ${String(error)}`);
  }
}
