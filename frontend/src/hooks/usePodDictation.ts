// POD_VOICE_INPUT: голосовой ввод в Pods повторяет обычный чат (InputBar):
// 1) нативный Android SpeechRecognizer в приложении;
// 2) браузерный Web Speech API;
// 3) запись + серверный STT как запасной путь.
// Текст диктовки вставляется в поле ввода, а не отправляется отдельным аудио-сообщением.
import { useCallback, useEffect, useRef, useState } from 'react';
import { useTranslation } from 'react-i18next';
import { mergeTranscript } from '../utils/voiceTranscript';
import { isServerSttRecordingSupported, recognizeRecordedAudio, ServerSttError } from '../utils/dictation';
import { useVoiceRecording } from './useVoiceRecording';
import { isMobileApp, nativeSpeech } from '../utils/mobile';

interface Options {
  /** Текущий текст поля ввода. */
  value: string;
  /** Записать распознанный текст в поле ввода. */
  setValue: (value: string) => void;
  /** Вызывается после вставки текста (например, чтобы пересчитать высоту поля). */
  onApplied?: () => void;
}

export interface PodDictation {
  isRecording: boolean;
  isTranscribing: boolean;
  micError: string;
  toggle: () => Promise<void>;
  stopForSend: () => void;
  dismissError: () => void;
}

const VOICE_TRANSIENT_ATTEMPTS = 3;
const BROWSER_TRANSIENT_ATTEMPTS = 2;

export function usePodDictation({ value, setValue, onApplied }: Options): PodDictation {
  const { t } = useTranslation();
  const [isRecording, setIsRecording] = useState(false);
  const [isTranscribing, setIsTranscribing] = useState(false);
  const [micError, setMicError] = useState('');

  const valueRef = useRef(value);
  valueRef.current = value;
  const onAppliedRef = useRef(onApplied);
  onAppliedRef.current = onApplied;

  const recognitionRef = useRef<any>(null);
  const nativeRef = useRef<ReturnType<typeof nativeSpeech>>(null);
  const nativeListenersRef = useRef<Array<{ remove: () => Promise<void> | void }>>([]);
  const listeningRef = useRef(false);
  const baseTextRef = useRef('');
  const committedRef = useRef('');
  const sessionFinalRef = useRef('');
  const interimRef = useRef('');
  const transcriptDiscardedRef = useRef(false);
  const restartTimerRef = useRef<number | null>(null);
  const emptySessionsRef = useRef(0);
  const sessionHasResultRef = useRef(false);
  const browserFailuresRef = useRef(0);
  const sessionHasResultForBrowserRef = useRef(false);
  const nativeFallbackRef = useRef(false);
  const serverFallbackRef = useRef(false);
  const serverRecordingRef = useRef(false);

  function micErrorText(kind: string): string {
    switch (kind) {
      case 'unsupported':
        return t('input.micUnsupported');
      case 'insecure':
        return t('input.micInsecure');
      case 'denied':
        return isMobileApp() ? t('input.micDeniedApp') : t('input.micDenied');
      case 'no-device':
        return t('input.micNoDevice');
      case 'busy':
        return t('input.micBusy');
      case 'network':
        return t('input.micNetwork');
      case 'no-speech':
        return t('input.micNothingHeard');
      case 'service-unavailable':
        return t('input.micServiceUnavailable');
      default:
        return t('input.micFailed');
    }
  }

  function hasDictationText(): boolean {
    return Boolean(committedRef.current.trim() || sessionFinalRef.current.trim() || interimRef.current.trim());
  }

  function sessionText(): string {
    return mergeTranscript(sessionFinalRef.current, interimRef.current);
  }

  function applyTranscript() {
    if (transcriptDiscardedRef.current) return;
    const spoken = mergeTranscript(committedRef.current, sessionText()).trim();
    const base = baseTextRef.current;
    setValue(base ? (spoken ? `${base} ${spoken}` : base) : spoken);
    onAppliedRef.current?.();
  }

  function commitSession() {
    committedRef.current = mergeTranscript(committedRef.current, sessionText());
    sessionFinalRef.current = '';
    interimRef.current = '';
  }

  function resetTranscript() {
    baseTextRef.current = '';
    committedRef.current = '';
    sessionFinalRef.current = '';
    interimRef.current = '';
    emptySessionsRef.current = 0;
    sessionHasResultRef.current = false;
    sessionHasResultForBrowserRef.current = false;
    browserFailuresRef.current = 0;
    nativeFallbackRef.current = false;
  }

  function clearNativeListeners() {
    const handles = nativeListenersRef.current;
    nativeListenersRef.current = [];
    for (const handle of handles) {
      try {
        void handle.remove();
      } catch {
        // подписка уже снята
      }
    }
  }

  function clearRestartTimer() {
    if (restartTimerRef.current !== null) {
      window.clearTimeout(restartTimerRef.current);
      restartTimerRef.current = null;
    }
  }

  function detachBrowserRecognition() {
    const recognition = recognitionRef.current;
    recognitionRef.current = null;
    if (!recognition) return;
    recognition.onstart = null;
    recognition.onaudiostart = null;
    recognition.onspeechstart = null;
    recognition.onspeechend = null;
    recognition.onresult = null;
    recognition.onerror = null;
    recognition.onend = null;
    try {
      recognition.stop();
    } catch {
      // сессия уже остановлена
    }
  }

  function reportMicError(cause: unknown, fallbackKind = 'failed') {
    const name = String((cause as { name?: string })?.name ?? cause ?? '');
    const code = (cause as { code?: string } | undefined)?.code;
    const kind =
      name === 'NotAllowedError' || name === 'PermissionDeniedError' || name === 'SecurityError'
        ? 'denied'
        : name === 'NotFoundError' || name === 'DevicesNotFoundError'
          ? 'no-device'
          : name === 'NotReadableError' || name === 'TrackStartError' || name === 'AbortError'
            ? 'busy'
            : name === 'network'
              ? 'network'
              : name === 'no-speech'
                ? 'no-speech'
                : code === 'server'
                  ? 'service-unavailable'
                  : code === 'network'
                    ? 'network'
                    : fallbackKind;
    console.error('[Pod voice] cannot start voice input:', name, cause);
    setMicError(micErrorText(kind));
  }

  const voiceRecording = useVoiceRecording({
    onBlob: (blob) => {
      serverRecordingRef.current = false;
      if (transcriptDiscardedRef.current) {
        serverFallbackRef.current = false;
        return;
      }
      void transcribeServerRecording(blob);
    },
  });

  async function transcribeServerRecording(blob: Blob) {
    setIsTranscribing(true);
    try {
      const text = (await recognizeRecordedAudio(blob)).trim();
      if (transcriptDiscardedRef.current) return;
      if (!text) {
        if (!hasDictationText()) setMicError(micErrorText('no-speech'));
        return;
      }
      sessionFinalRef.current = mergeTranscript(sessionFinalRef.current, text);
      commitSession();
      applyTranscript();
    } catch (error) {
      const failure = error instanceof ServerSttError ? error.failure : 'failed';
      console.error('[Pod voice] server STT failed:', failure, error);
      if (!transcriptDiscardedRef.current && !hasDictationText()) setMicError(micErrorText(failure));
    } finally {
      serverFallbackRef.current = false;
      setIsTranscribing(false);
    }
  }

  function fallbackUnavailableKind(reason: string): string {
    switch (reason) {
      case 'unsupported':
        return 'unsupported';
      case 'browser-service':
      case 'native-server':
        return 'service-unavailable';
      default:
        return 'network';
    }
  }

  async function startServerFallback(reason: string) {
    if (serverFallbackRef.current) return;
    serverFallbackRef.current = true;
    listeningRef.current = false;
    setIsRecording(false);
    clearRestartTimer();
    setMicError('');
    if (!isServerSttRecordingSupported()) {
      serverFallbackRef.current = false;
      if (!hasDictationText()) setMicError(micErrorText(fallbackUnavailableKind(reason)));
      return;
    }
    serverRecordingRef.current = true;
    try {
      await voiceRecording.start();
    } catch (error) {
      serverFallbackRef.current = false;
      serverRecordingRef.current = false;
      console.error('[Pod voice] cannot record audio for server STT:', error);
      if (!hasDictationText()) reportMicError(error, 'unsupported');
    }
  }

  function finishNativeSessionQuietly() {
    const native = nativeRef.current;
    nativeRef.current = null;
    clearNativeListeners();
    if (native) void native.cancel().catch(() => {});
    listeningRef.current = false;
    setIsRecording(false);
    commitSession();
    applyTranscript();
  }

  function handleNativeServiceFailure(code: string) {
    if (hasDictationText()) return;
    if (!nativeFallbackRef.current) {
      nativeFallbackRef.current = true;
      void startServerFallback(code === 'network' ? 'native-network' : 'native-server');
      return;
    }
    setMicError(micErrorText(code === 'network' ? 'network' : 'service-unavailable'));
  }

  async function startNativeSession(plugin: NonNullable<ReturnType<typeof nativeSpeech>>) {
    transcriptDiscardedRef.current = false;
    resetTranscript();
    baseTextRef.current = valueRef.current.trim();
    listeningRef.current = true;
    clearNativeListeners();
    nativeRef.current = plugin;

    const onResult = (data: { text?: string; isFinal?: boolean }) => {
      if (nativeRef.current !== plugin) return;
      const text = (data.text ?? '').trim();
      if (!text) return;
      if (listeningRef.current) {
        sessionHasResultRef.current = true;
        emptySessionsRef.current = 0;
      }
      if (data.isFinal) {
        sessionFinalRef.current = mergeTranscript(sessionFinalRef.current, text);
        interimRef.current = '';
      } else {
        interimRef.current = text;
      }
      applyTranscript();
    };

    const onError = (data: { code?: string }) => {
      if (nativeRef.current !== plugin) return;
      const code = data.code ?? 'failed';
      switch (code) {
        case 'no-speech':
        case 'aborted':
          return;
        case 'permission':
          finishNativeSessionQuietly();
          if (!hasDictationText()) reportMicError({ name: 'NotAllowedError' });
          return;
        case 'busy':
          finishNativeSessionQuietly();
          if (!hasDictationText()) reportMicError({ name: 'NotReadableError' });
          return;
        default:
          finishNativeSessionQuietly();
          handleNativeServiceFailure(code);
      }
    };

    const onEnd = () => {
      if (nativeRef.current !== plugin) return;
      commitSession();
      applyTranscript();
      if (!listeningRef.current) {
        nativeRef.current = null;
        clearNativeListeners();
        return;
      }
      if (!sessionHasResultRef.current) {
        emptySessionsRef.current += 1;
        if (emptySessionsRef.current >= VOICE_TRANSIENT_ATTEMPTS) {
          finishNativeSessionQuietly();
          if (hasDictationText()) return;
          if (!nativeFallbackRef.current) {
            nativeFallbackRef.current = true;
            void startServerFallback('native-empty');
          } else {
            setMicError(micErrorText('failed'));
          }
          return;
        }
      } else {
        emptySessionsRef.current = 0;
      }
      sessionHasResultRef.current = false;
      restartTimerRef.current = window.setTimeout(() => {
        restartTimerRef.current = null;
        if (!listeningRef.current || nativeRef.current !== plugin) return;
        void plugin.start({ lang: 'ru-RU' }).catch((error) => {
          finishNativeSessionQuietly();
          handleNativeServiceFailure((error as { code?: string } | undefined)?.code ?? 'server');
        });
      }, 250);
    };

    const handles = await Promise.all([
      plugin.addListener('result', onResult),
      plugin.addListener('error', onError),
      plugin.addListener('end', onEnd),
    ]);
    if (nativeRef.current !== plugin) {
      for (const handle of handles) void handle.remove();
      return;
    }
    nativeListenersRef.current = handles;
    try {
      await plugin.start({ lang: 'ru-RU' });
      setIsRecording(true);
    } catch (error) {
      finishNativeSessionQuietly();
      const code = (error as { code?: string } | undefined)?.code;
      if (code === 'server' || code === 'network') {
        handleNativeServiceFailure(code);
        return;
      }
      if (!hasDictationText()) reportMicError(error);
    }
  }

  function handleBrowserTransientFailure(code: string, start: () => void) {
    if (!listeningRef.current) return;
    browserFailuresRef.current += 1;
    const attempt = browserFailuresRef.current;
    console.warn('[Pod voice] transient recognizer failure', { code, attempt });
    detachBrowserRecognition();
    commitSession();
    applyTranscript();
    sessionHasResultForBrowserRef.current = false;
    if (attempt < BROWSER_TRANSIENT_ATTEMPTS) {
      setIsRecording(true);
      clearRestartTimer();
      restartTimerRef.current = window.setTimeout(() => {
        restartTimerRef.current = null;
        if (listeningRef.current) start();
      }, 400 + (attempt - 1) * 200);
      return;
    }
    browserFailuresRef.current = 0;
    listeningRef.current = false;
    setIsRecording(false);
    void startServerFallback('browser-retries');
  }

  function stopRecognition(graceful = true) {
    listeningRef.current = false;
    setIsRecording(false);
    browserFailuresRef.current = 0;
    if (serverRecordingRef.current) {
      serverRecordingRef.current = false;
      serverFallbackRef.current = false;
      voiceRecording.cancel();
    }
    clearRestartTimer();
    const native = nativeRef.current;
    if (native) {
      if (graceful) {
        void native.stop().catch(() => {});
        window.setTimeout(() => {
          if (nativeRef.current === native) {
            nativeRef.current = null;
            clearNativeListeners();
            void native.cancel().catch(() => {});
          }
        }, 1200);
      } else {
        nativeRef.current = null;
        clearNativeListeners();
        void native.cancel().catch(() => {});
      }
    }
    const recognition = recognitionRef.current;
    recognitionRef.current = null;
    if (recognition) {
      recognition.onend = null;
      recognition.onerror = null;
      try {
        recognition.stop();
      } catch {
        // already stopped
      }
    }
    commitSession();
    applyTranscript();
  }

  function stopForSend() {
    transcriptDiscardedRef.current = true;
    stopRecognition();
    resetTranscript();
  }

  async function toggle() {
    setMicError('');
    if (serverRecordingRef.current || voiceRecording.isRecording) {
      serverRecordingRef.current = false;
      serverFallbackRef.current = false;
      if (voiceRecording.isRecording) voiceRecording.stop();
      else voiceRecording.cancel();
      return;
    }
    if (isTranscribing || serverFallbackRef.current) return;
    if (listeningRef.current) {
      stopRecognition();
      return;
    }

    const native = nativeSpeech();
    if (native) {
      await startNativeSession(native);
      return;
    }

    const SpeechRecognition =
      (window as any).SpeechRecognition || (window as any).webkitSpeechRecognition;
    if (!window.isSecureContext) {
      reportMicError('insecure-context', 'insecure');
      return;
    }
    if (!SpeechRecognition) {
      transcriptDiscardedRef.current = false;
      resetTranscript();
      baseTextRef.current = valueRef.current.trim();
      void startServerFallback('unsupported');
      return;
    }
    if (navigator.mediaDevices?.getUserMedia) {
      try {
        const probe = await navigator.mediaDevices.getUserMedia({ audio: true });
        probe.getTracks().forEach((track) => track.stop());
      } catch (err) {
        reportMicError(err);
        return;
      }
    }

    transcriptDiscardedRef.current = false;
    resetTranscript();
    baseTextRef.current = valueRef.current.trim();
    listeningRef.current = true;

    function startSession() {
      sessionFinalRef.current = '';
      interimRef.current = '';
      const recognition = new SpeechRecognition();
      recognition.lang = 'ru-RU';
      recognition.continuous = true;
      recognition.interimResults = true;
      recognition.maxAlternatives = 1;
      recognition.onstart = () => setIsRecording(true);
      recognition.onresult = (event: any) => {
        sessionHasResultForBrowserRef.current = true;
        emptySessionsRef.current = 0;
        browserFailuresRef.current = 0;
        let sessionFinal = '';
        let interim = '';
        for (let i = 0; i < event.results.length; i++) {
          const result = event.results[i];
          if (result.isFinal) sessionFinal = mergeTranscript(sessionFinal, result[0].transcript);
          else interim = mergeTranscript(interim, result[0].transcript);
        }
        sessionFinalRef.current = sessionFinal;
        interimRef.current = interim;
        applyTranscript();
      };
      recognition.onerror = (event: any) => {
        switch (event.error) {
          case 'not-allowed':
            detachBrowserRecognition();
            listeningRef.current = false;
            setIsRecording(false);
            reportMicError({ name: 'NotAllowedError' });
            break;
          case 'service-not-allowed':
            detachBrowserRecognition();
            listeningRef.current = false;
            setIsRecording(false);
            browserFailuresRef.current = 0;
            commitSession();
            applyTranscript();
            void startServerFallback('browser-service');
            break;
          case 'audio-capture':
          case 'network':
          case 'aborted':
            handleBrowserTransientFailure(event.error, startSession);
            break;
          case 'no-speech':
            break;
          default:
            handleBrowserTransientFailure(String(event.error ?? 'unknown'), startSession);
        }
      };
      recognition.onend = () => {
        if (!listeningRef.current) return;
        commitSession();
        applyTranscript();
        if (!sessionHasResultForBrowserRef.current) {
          emptySessionsRef.current += 1;
          handleBrowserTransientFailure('empty-session', startSession);
          return;
        }
        sessionHasResultForBrowserRef.current = false;
        browserFailuresRef.current = 0;
        clearRestartTimer();
        restartTimerRef.current = window.setTimeout(() => {
          restartTimerRef.current = null;
          if (listeningRef.current) startSession();
        }, 250);
      };
      recognitionRef.current = recognition;
      try {
        recognition.start();
      } catch (err) {
        recognitionRef.current = null;
        const name = String((err as { name?: string } | undefined)?.name ?? '');
        if (name === 'NotAllowedError' || name === 'SecurityError') {
          listeningRef.current = false;
          setIsRecording(false);
          reportMicError({ name: 'NotAllowedError' });
          return;
        }
        handleBrowserTransientFailure('start-failed', startSession);
      }
    }
    startSession();
  }

  useEffect(
    () => () => {
      transcriptDiscardedRef.current = true;
      listeningRef.current = false;
      clearRestartTimer();
      clearNativeListeners();
      const native = nativeRef.current;
      nativeRef.current = null;
      if (native) void native.cancel().catch(() => {});
      const recognition = recognitionRef.current;
      recognitionRef.current = null;
      if (recognition) {
        recognition.onend = null;
        recognition.onerror = null;
        try {
          recognition.stop();
        } catch {
          // already stopped
        }
      }
      if (serverRecordingRef.current) {
        serverRecordingRef.current = false;
        voiceRecording.cancel();
      }
    },
    // eslint-disable-next-line react-hooks/exhaustive-deps
    [],
  );

  const dismissError = useCallback(() => setMicError(''), []);
  const toggleStable = useCallback(() => toggle(), [toggle]);

  return {
    isRecording: isRecording || voiceRecording.isRecording,
    isTranscribing,
    micError,
    toggle: toggleStable,
    stopForSend,
    dismissError,
  };
}
