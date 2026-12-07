// SERVER_STT_FALLBACK: добавлено 2026-12-07 — хук восстановлен из LIVE_VOICE_DISABLED и
// переиспользуется как запасной путь диктовки: когда браузерный/нативный распознаватель не дал
// текста, записываем микрофон в MediaRecorder и отдаём аудио на серверный STT.
import { useCallback, useEffect, useRef, useState } from 'react';
import { pickRecorderMimeType } from '../utils/dictation';

/** Пауза после речи, после которой запись считается законченной. */
const SILENCE_MS = 1600;
/** Жёсткий предел записи: сервер принимает ~45 с аудио (16000 Гц × 2 байта). */
const MAX_DURATION_MS = 45_000;
/** Если речь так и не началась, не держим микрофон 45 секунд — останавливаемся и честно говорим «не разобрали». */
const NO_SPEECH_STOP_MS = 8_000;
/** RMS-порог, выше которого кадр считается речью. */
const SPEECH_THRESHOLD = 0.06;
const VOLUME_UPDATE_INTERVAL_MS = 100;
const TIMESLICE_MS = 250;

interface UseVoiceRecordingOptions {
  /** Вызывается один раз после остановки записи (автоматической или ручной) с готовым blob. */
  onBlob: (blob: Blob) => void;
}

export interface UseVoiceRecordingResult {
  isRecording: boolean;
  /** Нормализованная громкость (RMS) 0..1, обновляется ~10 раз в секунду. */
  volume: number;
  /** Начинает запись; бросает исключение, если микрофон недоступен (getUserMedia). */
  start: () => Promise<void>;
  /** Останавливает запись и отдаёт blob в `onBlob`. */
  stop: () => void;
  /** Отменяет запись без вызова `onBlob` (ошибка, отправка, размонтирование). */
  cancel: () => void;
}

/**
 * Запись с микрофона с детекцией тишины (VAD). Поток идёт в MediaRecorder и AnalyserNode; когда речь
 * началась и стихла на <c>SILENCE_MS</c> (или прошёл <c>MAX_DURATION_MS</c>), рекордер останавливается
 * и готовый blob уходит в <c>onBlob</c>.
 */
export function useVoiceRecording({ onBlob }: UseVoiceRecordingOptions): UseVoiceRecordingResult {
  const [isRecording, setIsRecording] = useState(false);
  const [volume, setVolume] = useState(0);

  const recorderRef = useRef<MediaRecorder | null>(null);
  const streamRef = useRef<MediaStream | null>(null);
  const audioContextRef = useRef<AudioContext | null>(null);
  const analyserRef = useRef<AnalyserNode | null>(null);
  const rafRef = useRef<number | null>(null);
  const silenceTimerRef = useRef<number | null>(null);
  const maxTimerRef = useRef<number | null>(null);
  const noSpeechTimerRef = useRef<number | null>(null);
  const speechDetectedRef = useRef(false);
  /** Запись отменена: blob не должен попасть в onBlob (ошибка/отправка/размонтирование). */
  const discardingRef = useRef(false);
  const disposedRef = useRef(false);
  /** Номер попытки: старый старт, завершившийся после stop()/cancel(), не должен включать микрофон. */
  const sessionIdRef = useRef(0);

  // Колбэк держим в ref: onstop не должен захватывать устаревший closure между рендерами
  // (иначе терялся onBlob — «зомби-рекордер» из LIVE_VOICE_DISABLED).
  const onBlobRef = useRef(onBlob);
  useEffect(() => {
    onBlobRef.current = onBlob;
  }, [onBlob]);

  const cancelTimers = useCallback(() => {
    if (rafRef.current !== null) {
      cancelAnimationFrame(rafRef.current);
      rafRef.current = null;
    }
    if (silenceTimerRef.current !== null) {
      window.clearTimeout(silenceTimerRef.current);
      silenceTimerRef.current = null;
    }
    if (maxTimerRef.current !== null) {
      window.clearTimeout(maxTimerRef.current);
      maxTimerRef.current = null;
    }
    if (noSpeechTimerRef.current !== null) {
      window.clearTimeout(noSpeechTimerRef.current);
      noSpeechTimerRef.current = null;
    }
  }, []);

  const teardown = useCallback(() => {
    cancelTimers();
    setVolume(0);
    analyserRef.current = null;
    const context = audioContextRef.current;
    audioContextRef.current = null;
    if (context) void context.close().catch(() => {});
    const stream = streamRef.current;
    streamRef.current = null;
    stream?.getTracks().forEach((track) => {
      track.stop();
      track.enabled = false;
    });
    setIsRecording(false);
  }, [cancelTimers]);

  const stop = useCallback(() => {
    const recorder = recorderRef.current;
    recorderRef.current = null;
    setIsRecording(false);
    // Сначала команда stop() рекордеру (он отдаст последний чанк в dataavailable), и только потом
    // снимаем микрофон: если остановить дорожки раньше, браузер может оборвать запись без финального
    // куска. Чанки живут в замыкании рекордера, поэтому teardown их не потеряет.
    if (recorder && recorder.state !== 'inactive') {
      try {
        recorder.stop();
      } catch {
        // рекордер уже остановлен браузером
      }
    }
    teardown();
  }, [teardown]);

  const cancel = useCallback(() => {
    sessionIdRef.current += 1;
    discardingRef.current = true;
    const recorder = recorderRef.current;
    recorderRef.current = null;
    teardown();
    if (recorder && recorder.state !== 'inactive') {
      try {
        recorder.stop();
      } catch {
        // рекордер уже остановлен браузером
      }
    }
  }, [teardown]);

  const start = useCallback(async () => {
    if (recorderRef.current && recorderRef.current.state !== 'inactive') return;
    if (!navigator.mediaDevices?.getUserMedia || typeof MediaRecorder === 'undefined') {
      throw new Error('mic-unsupported');
    }

    const sessionId = sessionIdRef.current + 1;
    sessionIdRef.current = sessionId;
    discardingRef.current = false;
    disposedRef.current = false;

    const stream = await navigator.mediaDevices.getUserMedia({ audio: true });
    // Пока ждали разрешение, запись могли отменить или размонтировать — микрофон не включаем.
    if (disposedRef.current || sessionIdRef.current !== sessionId) {
      stream.getTracks().forEach((track) => track.stop());
      return;
    }
    streamRef.current = stream;

    const mimeType = pickRecorderMimeType();
    const recorder = new MediaRecorder(stream, mimeType ? { mimeType } : undefined);
    // Чанки — в замыкании рекордера: новый старт не может затереть буфер прошлой сессии.
    const chunks: Blob[] = [];
    recorder.ondataavailable = (event) => {
      if (event.data && event.data.size > 0) chunks.push(event.data);
    };
    recorder.onstop = () => {
      const audioBlob = new Blob(chunks, { type: recorder.mimeType || 'audio/webm' });
      // Отменённая/устаревшая сессия не должна отдавать blob (cancel() двигает sessionId).
      if (discardingRef.current || disposedRef.current || sessionIdRef.current !== sessionId) return;
      if (audioBlob.size === 0) {
        console.warn('[Voice] empty recording, skipping server STT');
        return;
      }
      onBlobRef.current(audioBlob);
    };
    recorderRef.current = recorder;

    const audioContext = new AudioContext();
    try {
      await audioContext.resume();
    } catch {
      // Контекст может остаться suspended — VAD тогда не увидит речь, сработает общий таймаут.
    }
    if (disposedRef.current || sessionIdRef.current !== sessionId) {
      void audioContext.close().catch(() => {});
      stream.getTracks().forEach((track) => track.stop());
      return;
    }
    const source = audioContext.createMediaStreamSource(stream);
    const analyser = audioContext.createAnalyser();
    analyser.fftSize = 256;
    source.connect(analyser);
    audioContextRef.current = audioContext;
    analyserRef.current = analyser;

    speechDetectedRef.current = false;
    const data = new Uint8Array(analyser.fftSize);
    let lastVolumeAt = 0;

    const tick = () => {
      if (!analyserRef.current) return;
      analyser.getByteTimeDomainData(data);
      let sum = 0;
      for (let i = 0; i < data.length; i++) {
        const value = (data[i] - 128) / 128;
        sum += value * value;
      }
      const rms = Math.sqrt(sum / data.length);

      const now = performance.now();
      if (now - lastVolumeAt >= VOLUME_UPDATE_INTERVAL_MS) {
        lastVolumeAt = now;
        setVolume(rms);
      }

      if (rms > SPEECH_THRESHOLD) {
        if (!speechDetectedRef.current) {
          speechDetectedRef.current = true;
          if (noSpeechTimerRef.current !== null) {
            window.clearTimeout(noSpeechTimerRef.current);
            noSpeechTimerRef.current = null;
          }
        }
        if (silenceTimerRef.current !== null) {
          window.clearTimeout(silenceTimerRef.current);
          silenceTimerRef.current = null;
        }
      } else if (speechDetectedRef.current && silenceTimerRef.current === null) {
        silenceTimerRef.current = window.setTimeout(stop, SILENCE_MS);
      }

      rafRef.current = requestAnimationFrame(tick);
    };
    rafRef.current = requestAnimationFrame(tick);

    recorder.start(TIMESLICE_MS);
    setIsRecording(true);
    maxTimerRef.current = window.setTimeout(stop, MAX_DURATION_MS);
    noSpeechTimerRef.current = window.setTimeout(() => {
      noSpeechTimerRef.current = null;
      if (!speechDetectedRef.current) stop();
    }, NO_SPEECH_STOP_MS);
  }, [stop]);

  useEffect(() => {
    return () => {
      disposedRef.current = true;
      discardingRef.current = true;
      sessionIdRef.current += 1;
      const recorder = recorderRef.current;
      recorderRef.current = null;
      if (recorder) {
        recorder.onstop = null;
        if (recorder.state !== 'inactive') {
          try {
            recorder.stop();
          } catch {
            // рекордер уже остановлен браузером
          }
        }
      }
      teardown();
    };
  }, [teardown]);

  return { isRecording, volume, start, stop, cancel };
}
