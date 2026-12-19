import { useCallback, useEffect, useLayoutEffect, useRef, useState } from 'react';
import { useTranslation } from 'react-i18next';
import { SparkleGlyphIcon } from './MobileIcons';
import type { ConexyModel, ReasoningEffort, SendOutcome, TaskAttachment } from '../types/api';
import {
  MAX_TOTAL_ATTACHMENT_BYTES,
  attachmentBytes,
  attachmentFileMime,
  estimateRequestBytes,
  fileToAttachment,
  formatMegabytes,
  isAllowedMime,
  MAX_REQUEST_BYTES,
  pastedImageFile,
  UnsupportedImageError,
} from '../utils/attachments';
import { useIsMobile, useMediaQuery } from '../hooks/useMediaQuery';
// VOICE_DUP_FIX: склейка распознанного текста по перекрытию (см. utils/voiceTranscript).
import { mergeTranscript } from '../utils/voiceTranscript';
// SERVER_STT_FALLBACK: добавлено 2026-12-07 — запасной путь диктовки: запись аудио и распознавание
// на сервере (локальный Whisper, без внешних ключей), когда браузерный/нативный движок не сработал.
import { isServerSttRecordingSupported, recognizeRecordedAudio, ServerSttError } from '../utils/dictation';
import { useVoiceRecording } from '../hooks/useVoiceRecording';
import { isMobileApp, nativeSpeech } from '../utils/mobile';
import { ModelPicker } from './ModelPicker';
import { BottomSheet } from './BottomSheet';
import { triggerHaptic } from '../utils/haptics';
import { rememberDraftAttachmentPreview } from '../utils/attachmentDraftPreview';
import { SkillsDialog } from './SkillsDialog';
import { VoiceWaveIcon, MicIcon, PlusIcon, SendIcon, StopIcon, UploadIcon, PhotoIcon, CameraIcon, CodeIcon, CloseIcon, LightbulbIcon, FileIcon } from './Icons';
import './InputBarAttachments.css';

const MAX_ATTACHMENTS = 10;

// SERVER_STT_FALLBACK: добавлено 2026-12-07 — причина перехода на запись + серверный STT.
// От неё зависит честный текст ошибки, если записать аудио в этом окружении вообще нельзя.
type ServerFallbackReason =
  | 'browser-retries'
  | 'browser-service'
  | 'unsupported'
  | 'native-network'
  | 'native-server'
  | 'native-empty';

/** SERVER_STT_FALLBACK: сколько подряд временных сбоев распознавателя терпим до перехода на запись. */
const VOICE_TRANSIENT_ATTEMPTS = 3;
// BROWSER_STT_FALLBACK_FAST: у браузера сбой `network` почти всегда означает «сервис недоступен», а не
// разовый обрыв: каждая попытка ест 1–2 секунды тишины, и пользователь уже говорит. Поэтому браузеру
// даём одну тихую попытку и на второй сбой сразу начинаем запись для серверного распознавания.
const BROWSER_TRANSIENT_ATTEMPTS = 2;

// ATTACHMENT_UPLOAD: добавлено 2026-09-27
/**
 * Вложение в композере. Пока готовится base64, `previewFile` уже можно показать в миниатюре.
 * Сам URL принадлежит отрисованной миниатюре, а в запрос уходят только поля TaskAttachment.
 */
type DraftAttachment = TaskAttachment & {
  id: string;
  loading: boolean;
  previewFile?: File;
  // Bytes read from disk, before image normalization. This is not a network upload.
  progress?: number;
};

const previewLeases = new WeakMap<File, { url: string; count: number }>();

function leaseDraftImage(file: File): { url: string; release: () => void } {
  const entry = previewLeases.get(file) ?? { url: URL.createObjectURL(file), count: 0 };
  previewLeases.set(file, entry);
  entry.count++;
  let released = false;
  return {
    url: entry.url,
    release: () => {
      if (released) return;
      released = true;
      if (--entry.count === 0) {
        previewLeases.delete(file);
        URL.revokeObjectURL(entry.url);
      }
    },
  };
}

function DraftAttachmentImage({ attachment }: { attachment: DraftAttachment }) {
  const img = useRef<HTMLImageElement>(null);
  const file = attachment.previewFile;
  useLayoutEffect(() => {
    if (!file || !img.current) return;
    const lease = leaseDraftImage(file);
    img.current.src = lease.url;
    return lease.release;
  }, [file]);
  return (
    <img
      ref={img}
      src={file ? undefined : `data:${attachment.contentType};base64,${attachment.contentBase64}`}
      alt={attachment.fileName}
      className="inputbar-draft-tile__image"
      decoding="async"
      loading="lazy"
    />
  );
}

interface InputBarProps {
  model: ConexyModel;
  onModelChange: (model: ConexyModel) => void;
  mode: 'chat' | 'code';
  thinking: boolean;
  onThinkingChange: (value: boolean) => void;
  reasoningEffort: ReasoningEffort;
  onReasoningEffortChange: (value: ReasoningEffort) => void;
  smartSearch: boolean;
  onSmartSearchChange: (value: boolean) => void;
  locked?: boolean;
  disabled?: boolean;
  // COWORK_BUDGET: добавлено 2026-09-26 — пробрасываем в переключатель моделей платную блокировку
  // Cowork (на десктопе он живёт именно здесь).
  coworkLocked?: boolean;
  onCoworkLockedClick?: () => void;
  // ORCHESTRA: добавлено 2026-09-28 — тумблер «Оркестр агентов» (только Max и только Coder).
  orchestra?: boolean;
  onOrchestraChange?: (value: boolean) => void;
  orchestraAvailable?: boolean;
  // ORCHESTRA: действие кнопки «Обновить» у заблокированных пунктов (Cowork и оркестр).
  onUpgradeClick?: () => void;
  isGenerating: boolean;
  onStop: () => void;
  // LIVE_VOICE_DISABLED: закомментировано временно, см. 2026-09-17
  // onOpenLive: () => void;
  onSend: (prompt: string, attachments: TaskAttachment[]) => Promise<SendOutcome> | SendOutcome | void;
  // WEB_DEVICE: добавлено 2026-10-18 — раздел «Песочница / Мой ПК» в меню моделей.
  executionTarget?: React.ReactNode;
  executionOnDevice?: boolean;
  // VISUAL_DESKTOP: компактный чип рабочей области (папка на ПК) рядом с кнопкой модели. Передаётся
  // только окном `/desktop`; в вебе и мобильном приложении его нет.
  workspaceChip?: React.ReactNode;
  // VISUAL_DESKTOP: композер окна как в референсе DeepSeek — пилюли над полем и режим доступа/модель
  // в нижней строке внутри поля.
  visualDesktop?: boolean;
  accessChip?: React.ReactNode;
  // FILE_DROP: добавлено 2026-09-24 (L11) — файлы, брошенные на колонку чата; nonce отличает
  // повторный бросок тех же файлов.
  externalFiles?: { files: File[]; nonce: number } | null;
  // FOCUS_MODE: the start screen collapses its greeting while the composer has focus (mobile only).
  onComposerFocus?: () => void;
  onComposerBlur?: () => void;
  /** Мобильный чат: компактный чип модели внутри нижней панели (только после первого сообщения). */
  showMobileModel?: boolean;
  /** DRAFT_RESET: ключ чата — при смене очищаем черновик, высоту textarea и снимаем фокус. */
  resetKey?: string;
  // COMPOSER_EDIT: добавлено 2026-10-01 — на телефоне «Изменить» открывает сообщение прямо в
  // композере (как в Gemini), а не в inline-редакторе внутри пузыря.
  /** Сообщение, открытое на редактирование в композере (null — обычный ввод). */
  editTarget?: { id: string; content: string } | null;
  /** Отправить правку этого сообщения (вместо отправки нового). */
  onSubmitEdit?: (messageId: string, text: string) => Promise<boolean>;
  /** Выйти из режима редактирования без изменений. */
  onCancelEdit?: () => void;
}

export function InputBar({
  model,
  onModelChange,
  mode,
  thinking,
  onThinkingChange,
  reasoningEffort,
  onReasoningEffortChange,
  smartSearch,
  onSmartSearchChange,
  locked,
  disabled,
  coworkLocked,
  onCoworkLockedClick,
  orchestra,
  onOrchestraChange,
  orchestraAvailable,
  onUpgradeClick,
  isGenerating,
  onStop,
  onSend,
  executionTarget,
  executionOnDevice,
  workspaceChip,
  visualDesktop = false,
  accessChip,
  externalFiles,
  onComposerFocus,
  onComposerBlur,
  showMobileModel = false,
  resetKey,
  editTarget,
  onSubmitEdit,
  onCancelEdit,
}: InputBarProps) {
  const { t } = useTranslation();
  // The model picker lives in the chat header on mobile and inline here on desktop.
  const isMobile = useIsMobile();
  // COMPOSER_KEYS: добавлено 2026-09-24 (L10) — на сенсорных/узких экранах Enter переносит строку
  // (многострочный ввод иначе невозможен), отправка — кнопкой.
  const coarsePointer = useMediaQuery('(pointer: coarse)');
  const enterInsertsNewline = isMobile || coarsePointer;
  const [value, setValue] = useState('');
  const [attachments, setAttachments] = useState<DraftAttachment[]>([]);
  // Picker, paste and drop can all reserve files before React commits the next render.
  const attachmentsRef = useRef<DraftAttachment[]>([]);
  const uploadsRef = useRef(new Map<string, { bytes: number; controller: AbortController; started: boolean }>());
  const nextAttachmentId = useRef(0);
  const draftVersion = useRef(0);
  const composerMounted = useRef(false);
  const changeAttachments = useCallback((update: (current: DraftAttachment[]) => DraftAttachment[]) => {
    const current = attachmentsRef.current;
    const next = update(current);
    if (current === next) return;
    attachmentsRef.current = next;
    setAttachments(next);
  }, []);
  const resetAttachments = useCallback(() => {
    draftVersion.current++;
    for (const [id, upload] of uploadsRef.current) {
      upload.controller.abort();
      if (!upload.started) uploadsRef.current.delete(id);
    }
    changeAttachments(() => []);
  }, [changeAttachments]);
  useLayoutEffect(() => {
    composerMounted.current = true;
    return () => {
      composerMounted.current = false;
      // React's development effect replay immediately mounts the same composer again.
      queueMicrotask(() => {
        if (composerMounted.current) return;
        for (const upload of uploadsRef.current.values()) upload.controller.abort();
      });
    };
  }, []);
  function currentDraft(version: number) {
    return composerMounted.current && draftVersion.current === version;
  }

  // DRAFT_RESET: черновик не должен переезжать в другой чат.
  const lastResetKeyRef = useRef(resetKey);
  useLayoutEffect(() => {
    if (lastResetKeyRef.current === resetKey) return;
    lastResetKeyRef.current = resetKey;
    setValue('');
    resetAttachments();
    if (textareaRef.current) {
      textareaRef.current.style.height = 'auto';
      textareaRef.current.blur();
    }
  }, [resetKey, resetAttachments]);
  // PROMPTS/FOLLOWUP: кнопки «Промпты» (Ctrl+P) и подсказки кладут текст в композер событием,
  // чтобы не протаскивать колбэки через всё дерево.
  useEffect(() => {
    function onInsertPrompt(event: Event) {
      const text = (event as CustomEvent<{ text?: string }>).detail?.text;
      if (typeof text !== 'string' || !text.trim()) return;
      setValue(text);
      requestAnimationFrame(() => {
        textareaRef.current?.focus();
        textareaRef.current?.setSelectionRange(text.length, text.length);
      });
    }
    window.addEventListener('conexy:insert-prompt', onInsertPrompt);
    return () => window.removeEventListener('conexy:insert-prompt', onInsertPrompt);
  }, []);
  const [isRecording, setIsRecording] = useState(false);
  const [menuOpen, setMenuOpen] = useState(false);
  // AGENT_SKILLS: добавлено 2026-10-18 — «+» → «Скиллы».
  const [skillsOpen, setSkillsOpen] = useState(false);
  const [limitHint, setLimitHint] = useState(false);
  // Visible reason why voice input could not start (permission, no device, unsupported…).
  const [micError, setMicError] = useState<string | null>(null);
  // SERVER_STT_FALLBACK: запись уже остановлена, сервер распознаёт — показываем «Распознаю…» и не
  // даём повторно нажать микрофон, чтобы не отправить вторую запись параллельно.
  const [isTranscribing, setIsTranscribing] = useState(false);
  // ATTACHMENTS: files the picker refused, so the user is told instead of seeing nothing happen.
  const [attachError, setAttachError] = useState<string | null>(null);

  const fileRef = useRef<HTMLInputElement>(null);
  const photoRef = useRef<HTMLInputElement>(null);
  const cameraRef = useRef<HTMLInputElement>(null);
  const codeRef = useRef<HTMLInputElement>(null);
  const textareaRef = useRef<HTMLTextAreaElement>(null);
  const menuRef = useRef<HTMLDivElement>(null);

  const recognitionRef = useRef<any>(null);
  // True while the user wants the mic on. Drives the auto-restart in `onend` so a
  // browser-side timeout never silently ends the session before the user taps stop.
  const listeningRef = useRef(false);
  // Text that was already in the textarea when recording started.
  const baseTextRef = useRef('');
  // VOICE_DUP_FIX: окончательно записанный транскрипт за ВСЕ сессии записи (склеивается по перекрытию).
  const committedRef = useRef('');
  // VOICE_DUP_FIX: окончательный текст ТЕКУЩЕЙ сессии; переносится в committedRef ровно один раз.
  const sessionFinalRef = useRef('');
  // Latest not-yet-finalized tail from the current recognizer session.
  const interimRef = useRef('');
  // VOICE_SEND_RESET: после отправки диктовка не должна продолжаться и дописывать текст в очищенное
  // поле (нативный распознаватель присылает финал и после stop()). true — поздние результаты
  // игнорируются, пока не начнётся новая диктовка.
  const transcriptDiscardedRef = useRef(false);
  const restartTimerRef = useRef<number | null>(null);
  // Consecutive recognizer sessions that ended without a single result. Guards against
  // an endless start/stop loop that would keep the button "active" while nothing records.
  const emptySessionsRef = useRef(0);
  const sessionHasResultRef = useRef(false);
  // VOICE_INPUT: активная нативная сессия Android (в WebView нет Web Speech API) и её подписки.
  const nativeRef = useRef<ReturnType<typeof nativeSpeech>>(null);
  const nativeListenersRef = useRef<Array<{ remove: () => Promise<void> | void }>>([]);
  // SERVER_STT_FALLBACK: добавлено 2026-12-07 — счётчик ПОДРЯД идущих временных сбоев браузерного
  // распознавателя (network/audio-capture/aborted/пустые сессии). Сбрасывается на первом результате:
  // три подряд — тихий переход на запись и серверный STT вместо баннера «проверьте интернет».
  const browserFailuresRef = useRef(0);
  // Серверный фолбэк уже запущен для этой диктовки (запись или распознавание) — второй раз не начинаем.
  const serverFallbackRef = useRef(false);
  // Идёт запись для серверного STT: синхронный флаг для клика по микрофону (состояние хука
  // обновляется на следующем рендере и для повторного клика в том же кадре его недостаточно).
  const serverRecordingRef = useRef(false);
  // В нативной Android-сессии фолбэк на серверный STT уже был — «fall back once», без цикла.
  const nativeFallbackRef = useRef(false);
  // SERVER_STT_FALLBACK: запись микрофона + VAD для серверного распознавания (бывший LiveVoice-хук).
  const voiceRecording = useVoiceRecording({
    onBlob: (blob) => handleServerRecordingBlob(blob),
  });

  useEffect(() => {
    // ATTACH_BOTTOM_SHEET: клик вне меню больше не нужен — закрытием занимается сам лист.
  }, []);

  // Stop any in-progress recognition if the component unmounts.
  useEffect(
    () => () => {
      listeningRef.current = false;
      if (restartTimerRef.current !== null) {
        window.clearTimeout(restartTimerRef.current);
        restartTimerRef.current = null;
      }
      const recognition = recognitionRef.current;
      recognitionRef.current = null;
      if (recognition) {
        recognition.onend = null;
        recognition.onresult = null;
        recognition.onerror = null;
        try {
          recognition.stop();
        } catch {
          // already stopped
        }
      }
      // VOICE_INPUT: нативный распознаватель тоже не должен пережить композер.
      const native = nativeRef.current;
      nativeRef.current = null;
      if (native) {
        clearNativeListeners();
        void native.cancel().catch(() => {});
      }
      // SERVER_STT_FALLBACK: запись для серверного распознавания и её таймеры тоже гасим — микрофон
      // не должен остаться включённым после ухода из чата.
      serverFallbackRef.current = false;
      serverRecordingRef.current = false;
      voiceRecording.cancel();
    },
    [],
  );

  // COMPOSER_SMOOTH: браузеры с `field-sizing: content` (Chrome/Android WebView 123+) растягивают поле сами: без
  // JS-измерений на каждую букву, а значит без прыжков и фризов на длинном тексте. JS остаётся
  // запасным путём (Safari).
  const nativeAutosize =
    typeof CSS !== 'undefined' && typeof CSS.supports === 'function' && CSS.supports('field-sizing', 'content');

  // COMPOSER_EXPANDED: как в Gemini — когда текст стал многострочным, поле занимает всю ширину, а
  // кнопки уходят в нижний ряд. Расширенный вид снимается только когда поле пусто: в широком
  // режиме текст переносится реже, и без гистерезаса раскладка мигала бы туда-сюда.
  const [expanded, setExpanded] = useState(false);

  function resizeTextarea() {
    const el = textareaRef.current;
    if (!el) return;
    if (nativeAutosize) {
      // Высоту держит браузер; старый inline-размер бы перебил field-sizing.
      if (el.style.height) el.style.height = '';
      return;
    }
    // Одно измерение за изменение текста (раньше было четыре) и без потери позиции прокрутки.
    const scroll = el.scrollTop;
    el.style.height = 'auto';
    el.style.height = `${el.scrollHeight}px`;
    el.scrollTop = scroll;
  }

  // COMPOSER_EDIT / GROWING_COMPOSER: подгоняем высоту по ЛЮБОМУ изменению текста, включая
  // программную подстановку (правка сообщения). Лейаут-эффект, а не обычный: высота меняется ДО
  // отрисовки кадра, поэтому нет мигания старой высоты. Единственное место, где мы меряем.
  useLayoutEffect(() => {
    resizeTextarea();
    const el = textareaRef.current;
    if (!el) return;
    if (value.length === 0) {
      setExpanded(false);
      return;
    }
    // Одна строка ≈ 36 px (padding + line-height); две и более — уже «многострочный» текст.
    if (el.scrollHeight > 48) setExpanded(true);
    // eslint-disable-next-line react-hooks/exhaustive-deps
  }, [value]);

  // COMPOSER_EDIT: открыть выбранное сообщение прямо в поле ввода и поставить курсор в конец.
  // При ОТМЕНЕ возвращаем черновик, который был в поле до входа в правку.
  const valueRef = useRef(value);
  // COMPOSER_HEIGHT: публикуем реальную высоту композера в CSS-токен. Тост и карточка
  // подтверждения позиционируются относительно него, поэтому многострочный ввод/вложения/
  // ошибки больше не наезжают на нижние панели из-за захардкоженных 74/110px.
  const wrapRef = useRef<HTMLDivElement>(null);
  useEffect(() => {
    const el = wrapRef.current;
    if (!el || typeof ResizeObserver === 'undefined') return;
    const root = document.documentElement;
    const observer = new ResizeObserver((entries) => {
      const height = entries[0]?.contentRect.height;
      if (height) root.style.setProperty('--composer-h', Math.round(height) + 'px');
    });
    observer.observe(el);
    return () => {
      observer.disconnect();
      root.style.removeProperty('--composer-h');
    };
  }, []);
  valueRef.current = value;
  const editPrevRef = useRef<{ content: string; previous: string } | null>(null);

  useLayoutEffect(() => {
    if (editTarget) {
      editPrevRef.current = { content: editTarget.content, previous: valueRef.current };
      setValue(editTarget.content);
      // Правка — это только текст: черновик вложений сюда не переносится.
      resetAttachments();
      const frame = window.requestAnimationFrame(() => {
        const el = textareaRef.current;
        if (el) {
          el.focus();
          el.setSelectionRange(el.value.length, el.value.length);
        }
      });
      return () => window.cancelAnimationFrame(frame);
    }

    const prev = editPrevRef.current;
    if (prev) {
      editPrevRef.current = null;
      // Если поле всё ещё содержит текст правки — это отмена, а не отправка (та очистила поле).
      setValue((current) => (current === prev.content ? prev.previous : current));
    }
    // eslint-disable-next-line react-hooks/exhaustive-deps
  }, [editTarget?.id, resetAttachments]);

  // ATTACHMENT_SIZE_LIMIT: единый способ показать/убрать баннер над полем ввода.
  function showAttachError(message: string) {
    setAttachError(message);
    window.setTimeout(() => setAttachError(null), 8000);
  }

  // ATTACHMENT_SIZE_LIMIT: изменено 2026-09-24 (M24) — лимит считается от СЫРОГО размера файлов
  // (40 МБ) и от оценки всего тела запроса: base64 раздувает файлы на треть, и прежние 45 МБ сырых
  // байт превращались в ~60 МБ запроса — больше серверных 55 МБ, то есть 413 уже ПОСЛЕ загрузки.
  function sizeError(pending: TaskAttachment[], prompt: string): string | null {
    const raw = attachmentBytes(pending);
    if (raw > MAX_TOTAL_ATTACHMENT_BYTES || estimateRequestBytes(pending, prompt) > MAX_REQUEST_BYTES) {
      return t('sync.attachmentsOverLimit', {
        size: formatMegabytes(raw),
        limit: formatMegabytes(MAX_TOTAL_ATTACHMENT_BYTES),
      });
    }
    return null;
  }

  async function submit() {
    const prompt = value.trim();

    // COMPOSER_EDIT: в режиме правки кнопка отправки сохраняет ИЗМЕНЕНИЕ сообщения, а не новый запрос.
    if (editTarget) {
      if (!prompt || disabled) return;
      if (isGenerating) {
        showAttachError(t('sync.waitForReply'));
        return;
      }
      // VOICE_SEND_RESET: отправка не должна оставлять диктовку работать поверх чистого поля.
      stopDictationForSend();
      const sentFrom = draftVersion.current;
      const editing = editPrevRef.current;
      if (!(await onSubmitEdit?.(editTarget.id, prompt)) || !currentDraft(sentFrom) || editPrevRef.current !== editing) return;
      // Do not discard text typed while waiting for the original attachments.
      editPrevRef.current = null;
      setValue((current) => current.trim() === prompt ? '' : current);
      onCancelEdit?.();
      return;
    }

    // ATTACHMENT_ONLY_SEND: отправить можно и одно фото без текста — но не пустое сообщение.
    const currentAttachments = attachmentsRef.current;
    if ((!prompt && !currentAttachments.length) || disabled) return;

    // ATTACHMENT_UPLOAD: пока файлы читаются, отправлять нечего — в теле ушёл бы пустой base64.
    if (currentAttachments.some((a) => a.loading)) {
      showAttachError(t('input.waitForUpload'));
      return;
    }

    // TURN_GUARD (H6): пока идёт ответ, Enter ничего не отправляет — текст остаётся в поле.
    if (isGenerating) {
      showAttachError(t('sync.waitForReply'));
      return;
    }

    const tooLarge = sizeError(currentAttachments, prompt);
    if (tooLarge) {
      // Ничего не отправляем и ничего не очищаем — пользователь просто убирает часть файлов.
      showAttachError(tooLarge);
      return;
    }

    // Clear optimistically so the composer feels instant, then hand everything back if the
    // request never made it to the model — the user should not have to retype anything.
    // VOICE_SEND_RESET: отправка останавливает диктовку — иначе она продолжала слушать и заново
    // заполняла уже очищенное поле, а поздний финал нативного распознавателя затирал новый ввод.
    stopDictationForSend();
    const sentFrom = draftVersion.current;
    // Keep only prepared bytes for a possible restore; the optimistic bubble only borrows a
    // short-lived preview, keyed to the exact payload object and never serialized.
    const pending = currentAttachments.map(({ id, fileName, contentType, contentBase64 }) => ({
      id, fileName, contentType, contentBase64, loading: false,
    }));
    const payload = pending.map(({ fileName, contentType, contentBase64 }) => ({
      fileName, contentType, contentBase64,
    }));
    const sentPreviews = payload.flatMap((item, index) => {
      const file = currentAttachments[index].previewFile;
      if (!file || !item.contentType.startsWith('image/')) return [];
      const lease = leaseDraftImage(file);
      rememberDraftAttachmentPreview(item, lease.url);
      return [lease];
    });
    triggerHaptic('light');
    setValue('');
    changeAttachments(() => []);
    if (textareaRef.current) {
      textareaRef.current.style.height = 'auto';
      // BLOCK1_KEYBOARD: после отправки сразу убираем фокус — клавиатура плавно уходит,
      // шапка и лента не дёргаются на смене visualViewport.
      textareaRef.current.blur();
    }

    let outcome: SendOutcome | void;
    try {
      outcome = await onSend(prompt, payload);
    } catch {
      outcome = { ok: false };
    } finally {
      for (const lease of sentPreviews) lease.release();
    }
    if (outcome && outcome.ok === false && currentDraft(sentFrom)) {
      // Keep whatever the user typed meanwhile; only an empty composer gets the text back.
      setValue((current) => (current.trim() ? current : prompt));
      changeAttachments((current) => (current.length ? current : pending));
      resizeTextarea();
      // WEB_DEVICE: пользователь сам отменил отправку («ПК не в сети» → «Отмена») — это не ошибка.
      if (outcome.reason === 'cancelled') return;
      showAttachError(
        outcome.tooLarge
          ? t('input.attachmentsTooLarge')
          : outcome.reason === 'busy'
            ? t('sync.turnInFlight')
            : outcome.reason === 'forbidden'
              ? t('sync.chatForbidden')
              : outcome.reason === 'loading'
                ? t('sync.loadingChat')
                : t('input.sendFailed'),
      );
    }
  }

  function handleKeyDown(e: React.KeyboardEvent<HTMLTextAreaElement>) {
    if (e.key !== 'Enter' || e.shiftKey) return;
    // COMPOSER_KEYS (L10): Enter, подтверждающий выбор в IME (китайский/японский/корейский ввод),
    // не должен отправлять полунабранный текст. keyCode 229 — то же для Safari/старых Chrome.
    if (e.nativeEvent.isComposing || e.keyCode === 229) return;
    // На телефоне и планшете Enter — новая строка; отправка кнопкой.
    if (enterInsertsNewline) return;
    e.preventDefault();
    void submit();
  }

  // Ctrl+V pastes an image from the clipboard as an attachment instead of inserting
  // a data URI / text into the textarea. Text paste falls through to the default.
  function handlePaste(e: React.ClipboardEvent<HTMLTextAreaElement>) {
    const items = e.clipboardData?.items;
    if (!items) return;

    for (const item of items) {
      if (item.kind === 'file' && item.type.startsWith('image/')) {
        e.preventDefault();
        const file = item.getAsFile();
        if (file) {
          void addFiles([pastedImageFile(file)], true);
        }
      }
    }
  }

  async function addFiles(files: FileList | File[], skipMimeCheck = false) {
    const rejected: string[] = [];
    // IMAGE_NORMALIZATION: картинка, которую браузер сам не смог перекодировать в формат модели
    // (например, HEIC в Chromium), называется отдельно и не пропадает молча.
    const unsupportedImages: string[] = [];
    // ATTACHMENT_SIZE_LIMIT (M24): файл, который не влезает в лимит сообщения, отклоняется ДО
    // чтения — а не после загрузки всего запроса на сервер.
    const oversized: string[] = [];
    const addedTo = draftVersion.current;
    if (!currentDraft(addedTo)) return;
    const existing = attachmentsRef.current;
    const batch: Array<{ file: File; draft: DraftAttachment; controller: AbortController }> = [];
    // Reservations include queued and cancelled-but-not-yet-settled reads. A second picker/drop
    // in the same frame still sees the first batch and cannot go past the shared cap.
    let reservedBytes = Array.from(uploadsRef.current.values()).reduce((sum, entry) => sum + entry.bytes, 0);
    reservedBytes += existing.reduce((sum, a) => a.loading ? sum : sum + Math.max(
      attachmentBytes([a]), a.previewFile?.size ?? 0,
    ), 0);

    for (const file of Array.from(files)) {
      if (!currentDraft(addedTo)) return;
      // BUGFIX_ATTACHMENTS: a refused file used to be dropped without a word, which reads as
      // "the picker ignores .docx in the agent tab". Report it instead of swallowing it.
      if (!skipMimeCheck && !isAllowedMime(file.type, file.name)) {
        rejected.push(file.name);
        continue;
      }
      if (existing.length + batch.length >= MAX_ATTACHMENTS) {
        setLimitHint(true);
        window.setTimeout(() => setLimitHint(false), 2500);
        break;
      }
      if (reservedBytes + file.size > MAX_TOTAL_ATTACHMENT_BYTES) {
        oversized.push(file.name);
        continue;
      }

      // Сразу показываем вложение: у картинок — мгновенное превью из object URL, у остальных —
      // заглушка с именем. Так видно, что файл принят, ещё до чтения его содержимого.
      const contentType = attachmentFileMime(file);
      const draft: DraftAttachment = {
        id: String(++nextAttachmentId.current),
        fileName: file.name,
        contentType,
        contentBase64: '',
        loading: true,
        previewFile: contentType.startsWith('image/') ? file : undefined,
      };
      const controller = new AbortController();
      batch.push({ file, draft, controller });
      uploadsRef.current.set(draft.id, { bytes: file.size, controller, started: false });
      reservedBytes += file.size;
    }

    setMenuOpen(false);
    if (batch.length > 0) {
      // Mount all accepted tiles at once. Preparation stays serial within a batch, so a pick
      // of ten large photos doesn't decode and normalize all of them at the same time.
      changeAttachments((prev) => [...prev, ...batch.map(({ draft }) => draft)]);
    }
    for (const { file, draft, controller } of batch) {
      try {
        const reservation = uploadsRef.current.get(draft.id);
        if (!currentDraft(addedTo) || controller.signal.aborted || !reservation) continue;
        reservation.started = true;
        const ready = await fileToAttachment(file, (fraction) => {
          if (!currentDraft(addedTo) || controller.signal.aborted) return;
          // Round to small steps to avoid a whole composer render for every read event.
          const progress = Math.max(0.06, Math.min(0.94, Math.floor(fraction * 20) / 20));
          changeAttachments((prev) => {
            const item = prev.find((a) => a.id === draft.id);
            if (!item || item.progress === progress) return prev;
            return prev.map((a) => (a.id === draft.id ? { ...a, progress } : a));
          });
        }, controller.signal);

        if (!currentDraft(addedTo) || controller.signal.aborted) continue;
        const retainedBytes = Math.max(attachmentBytes([ready]), draft.previewFile?.size ?? 0);
        if (retainedBytes > reservation.bytes) {
          // Normalization can grow a photo. Keep later queued reservations within the same cap.
          const preparingBytes = Array.from(uploadsRef.current.values()).reduce((sum, entry) => sum + entry.bytes, 0);
          const preparedBytes = attachmentsRef.current.reduce((sum, a) => a.loading ? sum : sum + Math.max(
            attachmentBytes([a]), a.previewFile?.size ?? 0,
          ), 0);
          if (preparedBytes + preparingBytes - reservation.bytes + retainedBytes > MAX_TOTAL_ATTACHMENT_BYTES) {
            oversized.push(file.name);
            changeAttachments((prev) => prev.filter((a) => a.id !== draft.id));
            continue;
          }
        }
        changeAttachments((prev) =>
          prev.map((a) =>
            a.id === draft.id
              ? { ...ready, id: draft.id, loading: false, previewFile: draft.previewFile }
              : a,
          ),
        );
      } catch (err) {
        if (!currentDraft(addedTo) || controller.signal.aborted) continue;
        console.error('[Attachments] failed to read file', file.name, err);
        if (err instanceof UnsupportedImageError) unsupportedImages.push(err.fileName);
        else rejected.push(file.name);
        changeAttachments((prev) => prev.filter((a) => a.id !== draft.id));
      } finally {
        uploadsRef.current.delete(draft.id);
      }
    }

    if (!currentDraft(addedTo)) return;
    const problems: string[] = [];
    if (rejected.length > 0) problems.push(t('input.unsupportedFiles', { names: rejected.join(', ') }));
    if (unsupportedImages.length > 0) {
      problems.push(t('input.imageFormatUnsupported', { names: unsupportedImages.join(', ') }));
    }
    if (oversized.length > 0) {
      problems.push(t('sync.filesOverLimit', {
        names: oversized.join(', '),
        limit: formatMegabytes(MAX_TOTAL_ATTACHMENT_BYTES),
      }));
    }
    if (problems.length > 0) {
      setAttachError(problems.join(' '));
      window.setTimeout(() => setAttachError(null), 8000);
    }
  }

  // ATTACHMENT_UPLOAD: пока хотя бы один файл читается, отправка ждёт — иначе в сообщение ушёл бы
  // пустой (или недописанный) base64, а пользователь видел бы непонятную ошибку сервера.
  const uploading = attachments.some((a) => a.loading);

  function removeAttachment(id: string) {
    const upload = uploadsRef.current.get(id);
    if (upload) {
      upload.controller.abort();
      if (!upload.started) uploadsRef.current.delete(id);
    }
    changeAttachments((prev) => prev.filter((a) => a.id !== id));
  }

  // FILE_DROP (L11): файлы, брошенные на колонку чата, прикрепляются как выбранные через «+».
  const lastDropNonceRef = useRef<number | null>(null);
  useEffect(() => {
    if (!externalFiles || externalFiles.nonce === lastDropNonceRef.current) return;
    lastDropNonceRef.current = externalFiles.nonce;
    if (disabled) return;
    void addFiles(externalFiles.files);
    // Only a new drop should trigger another read.
    // eslint-disable-next-line react-hooks/exhaustive-deps
  }, [externalFiles]);

  // VOICE_DUP_FIX: текст собирается ЗАНОВО и склеивается с уже записанным ПО ПЕРЕКРЫТИЮ слов.
  // Распознаватель после перезапуска сессии часто расшифровывает ту же фразу заново целиком — её
  // начало совпадает с хвостом записанного, и без склейки получалась «лесенка»
  // «Привет», «Привет как», «Привет как дела»: одна фраза, дописанная несколько раз.
  function applyTranscript() {
    // VOICE_SEND_RESET: после отправки хвост диктовки не должен ни вернуть отправленный текст, ни
    // затереть то, что пользователь уже начал печатать в очищенном поле.
    if (transcriptDiscardedRef.current) return;
    const spoken = mergeTranscript(committedRef.current, sessionText()).trim();
    const base = baseTextRef.current;
    setValue(base ? (spoken ? `${base} ${spoken}` : base) : spoken);
    resizeTextarea();
  }

  /** Текст текущей сессии: окончательная часть + ещё не подтверждённый хвост. */
  function sessionText(): string {
    // VOICE_DUP_FIX: движок иногда присылает хвост, который ПОВТОРЯЕТ уже подтверждённые слова
    // (финал «Привет» + хвост «Привет Как дела»). Простая склейка пробелом давала удвоение, поэтому
    // склеиваем их той же склейкой по перекрытию.
    return mergeTranscript(sessionFinalRef.current, interimRef.current);
  }

  // VOICE_DUP_FIX: склейка по перекрытию (см. mergeTranscript выше), а не сложение строк.

  // VOICE_DUP_FIX: закрывает текущую сессию распознавания и переносит её текст в общий транскрипт
  // РОВНО один раз, склеивая по перекрытию. Раньше на каждом перезапуске хвост вклеивался как есть,
  // а следующая сессия слышала ту же фразу снова — именно так и появлялись повторы.
  function commitSession() {
    committedRef.current = mergeTranscript(committedRef.current, sessionText());
    sessionFinalRef.current = '';
    interimRef.current = '';
  }

  // VOICE_SEND_RESET: обнуляет накопленный транскрипт — перед отправкой или в начале новой диктовки.
  function resetTranscript() {
    baseTextRef.current = '';
    committedRef.current = '';
    sessionFinalRef.current = '';
    interimRef.current = '';
    emptySessionsRef.current = 0;
    sessionHasResultRef.current = false;
    // SERVER_STT_FALLBACK: новая диктовка снова имеет право на один серверный фолбэк.
    browserFailuresRef.current = 0;
    nativeFallbackRef.current = false;
  }

  // VOICE_SEND_RESET: отправка останавливает диктовку. Флаг ставим ДО stopRecognition, чтобы
  // его собственный applyTranscript (с уже отправленным текстом) не вернул текст в поле.
  function stopDictationForSend() {
    transcriptDiscardedRef.current = true;
    stopRecognition();
    resetTranscript();
  }

  // ===== SERVER_STT_FALLBACK: добавлено 2026-12-07 =====
  // Запасной путь диктовки: если браузерный (или нативный Android) распознаватель не справился,
  // записываем микрофон, конвертируем в PCM16 16 кГц и распознаём на сервере. Временные сбои
  // стримингового движка больше не показываются как фатальная ошибка: сначала — тихие перезапуски,
  // потом — запись. Уже распознанный в этой диктовке текст не теряется ни в одной ветке.

  /** SERVER_STT_FALLBACK: есть ли в текущей диктовке уже распознанный текст (его нельзя терять). */
  function hasDictationText(): boolean {
    return Boolean(committedRef.current.trim() || sessionFinalRef.current.trim() || interimRef.current.trim());
  }

  /** SERVER_STT_FALLBACK: тихий перезапуск сессии распознавания с паузой — без баннера об ошибке. */
  function scheduleVoiceRestart(delayMs: number, start: () => void) {
    if (restartTimerRef.current !== null) {
      window.clearTimeout(restartTimerRef.current);
      restartTimerRef.current = null;
    }
    restartTimerRef.current = window.setTimeout(() => {
      restartTimerRef.current = null;
      if (!listeningRef.current) return;
      start();
    }, delayMs);
  }

  /** SERVER_STT_FALLBACK: снимает браузерную сессию, чтобы её end/error не перезапустили её снова. */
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

  /**
   * SERVER_STT_FALLBACK: временный сбой браузерного распознавателя (network/audio-capture/aborted,
   * пустая сессия, неудачный start). Одна тихая попытка перезапускает сессию, второй сбой подряд —
   * тихий переход на запись и серверный STT (каждая попытка стриминга занимает секунды, а пользователь
   * уже говорит). Раньше `network` сразу показывал «проверьте интернет», хотя распознавание могло продолжиться.
   */
  function handleBrowserTransientFailure(code: string, start: () => void) {
    // Ошибка может прийти от нашего же stop() (aborted): это не сбой движка — перезапускать нечего
    // и микрфон нельзя оставлять «активным» после ручной остановки.
    if (!listeningRef.current) return;
    browserFailuresRef.current += 1;
    const attempt = browserFailuresRef.current;
    console.warn('[Voice] transient recognizer failure', { code, attempt });
    detachBrowserRecognition();
    commitSession();
    applyTranscript();
    // Сессия закрыта — её результат больше не «текущий»: иначе следующая ПУСТАЯ сессия была бы
    // посчитана как успешная и счётчик сбоев не рос бы.
    sessionHasResultRef.current = false;
    if (attempt < BROWSER_TRANSIENT_ATTEMPTS) {
      // Кнопка должна остаться активной: пользователь всё ещё диктует.
      setIsRecording(true);
      scheduleVoiceRestart(400 + (attempt - 1) * 200, start);
      return;
    }
    // Движок здесь стабильно не работает — записываем аудио и распознаём на сервере.
    browserFailuresRef.current = 0;
    listeningRef.current = false;
    setIsRecording(false);
    void startServerFallback('browser-retries');
  }

  /** SERVER_STT_FALLBACK: какой честный текст показать, если запись недоступна в этом окружении. */
  function fallbackUnavailableKind(reason: ServerFallbackReason): string {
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

  /**
   * SERVER_STT_FALLBACK: тихий переход на запись + серверный STT. Никаких баннеров на старте:
   * запись сама показывает активное состояние, а «Распознаю…» — что дальше происходит. Если запись
   * невозможна (нет MediaRecorder/getUserMedia), показываем ошибку только когда текста ещё нет.
   */
  async function startServerFallback(reason: ServerFallbackReason): Promise<void> {
    if (serverFallbackRef.current) return;
    serverFallbackRef.current = true;
    listeningRef.current = false;
    setIsRecording(false);
    if (restartTimerRef.current !== null) {
      window.clearTimeout(restartTimerRef.current);
      restartTimerRef.current = null;
    }
    setMicError(null);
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
      console.error('[Voice] cannot record audio for server STT:', error);
      if (!hasDictationText()) reportMicError(error, 'unsupported');
    }
  }

  /** SERVER_STT_FALLBACK: запись закончилась (тишина/лимит/клик) — распознаём её на сервере. */
  function handleServerRecordingBlob(blob: Blob) {
    serverRecordingRef.current = false;
    if (transcriptDiscardedRef.current) {
      serverFallbackRef.current = false;
      return;
    }
    void transcribeServerRecording(blob);
  }

  /** SERVER_STT_FALLBACK: запись → PCM16 16 кГц → /api/speech/recognize → склейка в композер. */
  async function transcribeServerRecording(blob: Blob) {
    setIsTranscribing(true);
    try {
      const text = (await recognizeRecordedAudio(blob)).trim();
      if (transcriptDiscardedRef.current) return;
      if (!text) {
        // NO_SPEECH: честно говорим, что речь не разобрали, но не поверх уже полученного текста.
        if (!hasDictationText()) setMicError(micErrorText('no-speech'));
        return;
      }
      // VOICE_DUP_FIX: серверный текст вливаем в тот же транскрипт той же склейкой по перекрытию.
      sessionFinalRef.current = mergeTranscript(sessionFinalRef.current, text);
      commitSession();
      applyTranscript();
    } catch (error) {
      const failure = error instanceof ServerSttError ? error.failure : 'failed';
      console.error('[Voice] server STT failed:', failure, error);
      // Текст уже есть — баннер не показываем: пользователь ничего не потерял (fake error fix).
      if (!transcriptDiscardedRef.current && !hasDictationText()) {
        setMicError(micErrorText(failure));
      }
    } finally {
      serverFallbackRef.current = false;
      setIsTranscribing(false);
    }
  }

  /** SERVER_STT_FALLBACK: закрывает нативную сессию тихо — текст сохраняем, ошибку не показываем. */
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

  /**
   * SERVER_STT_FALLBACK: нативный распознаватель отдал `server`/`network`. Если текст уже есть —
   * просто остаёмся с ним (fake error fix); если нет — один раз пробуем записать аудио и распознать
   * на сервере, и только если и это не вышло, показываем честную ошибку сервиса.
   */
  function handleNativeServiceFailure(code: string) {
    if (hasDictationText()) return;
    if (!nativeFallbackRef.current) {
      nativeFallbackRef.current = true;
      void startServerFallback(code === 'network' ? 'native-network' : 'native-server');
      return;
    }
    setMicError(micErrorText(code === 'network' ? 'network' : 'service-unavailable'));
  }

  function micErrorText(kind: string): string {
    switch (kind) {
      case 'unsupported':
        return t('input.micUnsupported');
      case 'insecure':
        return t('input.micInsecure');
      case 'denied':
        // MOBILE_APP: в приложении разрешения живут в настройках Android, а не браузера.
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

  // Maps a DOMException from getUserMedia (or a SpeechRecognition error name) to a message
  // the user can act on, and always logs the raw cause for diagnostics.
  function reportMicError(cause: unknown, fallbackKind = 'failed') {
    const name = String((cause as { name?: string })?.name ?? cause ?? '');
    // Нативный плагин SpeechInput бросает ошибки с машинным `code` (`server`, `network`, …):
    // иначе «сервер распознавания недоступен» превращалось в generic «не удалось запустить».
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
    console.error('[Voice] cannot start voice input:', name, cause);
    setMicError(micErrorText(kind));
  }

  function stopRecognition(graceful = true) {
    listeningRef.current = false;
    setIsRecording(false);
    // SERVER_STT_FALLBACK: ручная остановка сбрасывает счётчик тихих перезапусков.
    browserFailuresRef.current = 0;
    // Запись для серверного распознавания тоже гасим — это явный стоп, без отправки аудио.
    if (serverRecordingRef.current) {
      serverRecordingRef.current = false;
      serverFallbackRef.current = false;
      voiceRecording.cancel();
    }
    if (restartTimerRef.current !== null) {
      window.clearTimeout(restartTimerRef.current);
      restartTimerRef.current = null;
    }

    // VOICE_INPUT: нативная сессия. При обычном выключении даём распознавателю договорить
    // (stop → onResults), при ошибке — рвём сразу.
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
      // Detach first: onend would otherwise try to restart the session we're closing.
      recognition.onend = null;
      // SERVER_STT_FALLBACK: late `aborted`/`network` от собственного stop() не должен запускать
      // перезапуск или серверный фолбэк после того, как пользователь сам выключил микрофон.
      recognition.onerror = null;
      try {
        recognition.stop();
      } catch {
        // already stopped
      }
    }
    // VOICE_DUP_FIX: запись завершена — переносим текст сессии (включая последний хвост) в транскрипт.
    commitSession();
    applyTranscript();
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

  /**
   * VOICE_INPUT: голосовой ввод в приложении. Android распознаёт речь сам (`SpeechRecognizer`),
   * а мы держим ту же логику сессий, что и для браузерного API: склейка по перекрытию, перенос
   * текста сессии в общий транскрипт и автоперезапуск после паузы в речи.
   */
  async function startNativeSession(plugin: NonNullable<ReturnType<typeof nativeSpeech>>) {
    // VOICE_SEND_RESET: новая диктовка снова имеет право писать в поле.
    transcriptDiscardedRef.current = false;
    resetTranscript();
    baseTextRef.current = value.trim();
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
          // Перезапуск сделает обработчик end.
          return;
        case 'permission':
          finishNativeSessionQuietly();
          // SERVER_STT_FALLBACK: сессия уже дала текст — не показываем ошибку, текст сохранён.
          if (!hasDictationText()) reportMicError({ name: 'NotAllowedError' });
          return;
        case 'busy':
          finishNativeSessionQuietly();
          if (!hasDictationText()) reportMicError({ name: 'NotReadableError' });
          return;
        case 'network':
        case 'server':
        default:
          // SERVER_STT_FALLBACK: `server`/`network` (и неизвестные коды) больше не превращаются в
          // generic «не удалось запустить»: без текста — запись и серверный STT.
          finishNativeSessionQuietly();
          handleNativeServiceFailure(code);
          return;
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

      // Сессия, не давшая ни слова, значит распознаватель здесь не работает — не крутим цикл.
      if (!sessionHasResultRef.current) {
        emptySessionsRef.current += 1;
        // SERVER_STT_FALLBACK: три пустые сессии подряд — тихо переходим на запись и серверный STT
        // вместо прежнего «не удалось запустить голосовой ввод».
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
          // SERVER_STT_FALLBACK: перезапуск нативной сессии тоже может упасть — не показываем
          // «не удалось запустить», а пробуем записать аудио и распознать на сервере.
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
        // SERVER_STT_FALLBACK: плагин не смог стартовать из-за сервиса — пробуем запись.
        handleNativeServiceFailure(code);
        return;
      }
      if (!hasDictationText()) reportMicError(error);
    }
  }

  async function handleMicClick() {
    setMicError(null);

    const SpeechRecognition = (window as any).SpeechRecognition || (window as any).webkitSpeechRecognition;

    // One-shot diagnostic block: reproduce the click and send this line to debug.
    console.info('[Voice] mic click', {
      secureContext: window.isSecureContext,
      hasSpeechRecognition: Boolean(SpeechRecognition),
      hasWebkitSpeechRecognition: Boolean((window as any).webkitSpeechRecognition),
      hasGetUserMedia: Boolean(navigator.mediaDevices?.getUserMedia),
      currentlyListening: listeningRef.current,
      userAgent: navigator.userAgent,
    });

    // SERVER_STT_FALLBACK: идёт запись для серверного распознавания — клик завершает её и отправляет
    // аудио (дальше кнопка показывает «Распознаю…» и повторные клики заблокированы).
    if (serverRecordingRef.current || voiceRecording.isRecording) {
      console.info('[Voice] stopping server STT recording on user request');
      serverRecordingRef.current = false;
      serverFallbackRef.current = false;
      // Если микрофон ещё только поднимается (getUserMedia), запись отменяем целиком.
      if (voiceRecording.isRecording) voiceRecording.stop();
      else voiceRecording.cancel();
      return;
    }
    if (isTranscribing) return;
    // Серверный фолбэк уже идёт (запись/отправка аудио) — повторный клик не должен запускать новую
    // сессию, пока не закончится распознавание.
    if (serverFallbackRef.current) return;

    if (listeningRef.current) {
      console.info('[Voice] stopping on user request');
      stopRecognition();
      return;
    }

    // VOICE_INPUT: в Android WebView нет Web Speech API — там распознаёт нативный Android,
    // поэтому проверки ниже (secure context, SpeechRecognition) относятся только к браузеру.
    const native = nativeSpeech();
    if (native) {
      await startNativeSession(native);
      return;
    }

    // The Web Speech API only works in a secure context.
    if (!window.isSecureContext) {
      reportMicError('insecure-context', 'insecure');
      return;
    }

    if (!SpeechRecognition) {
      // SERVER_STT_FALLBACK: браузер без Web Speech API больше не упирается в «не поддерживается» —
      // записываем аудио и распознаём на сервере (локальный Whisper).
      transcriptDiscardedRef.current = false;
      resetTranscript();
      baseTextRef.current = value.trim();
      void startServerFallback('unsupported');
      return;
    }

    // Ask for the microphone up front. SpeechRecognition swallows a missing permission —
    // it just never fires onresult — so probing getUserMedia turns a silent no-op into a
    // concrete, user-visible error (NotAllowedError / NotFoundError / NotReadableError).
    if (navigator.mediaDevices?.getUserMedia) {
      try {
        const probe = await navigator.mediaDevices.getUserMedia({ audio: true });
        probe.getTracks().forEach((track) => track.stop());
        console.info('[Voice] microphone permission granted');
      } catch (err) {
        reportMicError(err);
        return;
      }
    } else {
      console.warn('[Voice] navigator.mediaDevices.getUserMedia unavailable; skipping permission probe');
    }

    transcriptDiscardedRef.current = false;
    resetTranscript();
    baseTextRef.current = value.trim();
    listeningRef.current = true;

    // VOICE_DUP_FIX: каждая сессия распознавания — НОВЫЙ объект SpeechRecognition. Раньше один объект
    // переиспользовался через start() после onend, и на длинном сообщении браузер снова присылал уже
    // распознанные результаты — из-за этого одна и та же фраза повторялась 4+ раз.
    function startSession() {
      // Текст предыдущей сессии уже перенесён в committedRef (commitSession), поэтому и окончательный
      // текст, и хвост сессии начинаются с нуля.
      sessionFinalRef.current = '';
      interimRef.current = '';

      const recognition = new SpeechRecognition();
      recognition.lang = 'ru-RU';
      // Must stay `true`: with `false` the browser ends the session after the first
      // pause in speech (or a short internal timeout), which is what used to stop the
      // recording after roughly a second.
      recognition.continuous = true;
      recognition.interimResults = true;
      recognition.maxAlternatives = 1;

      recognition.onstart = () => {
        console.info('[Voice] recognition started');
        setIsRecording(true);
      };

      recognition.onaudiostart = () => console.info('[Voice] audio capture started');
      recognition.onspeechstart = () => console.info('[Voice] speech detected');
      recognition.onspeechend = () => console.info('[Voice] speech ended');

      recognition.onresult = (event: any) => {
        sessionHasResultRef.current = true;
        emptySessionsRef.current = 0;
        // SERVER_STT_FALLBACK: результат — серия временных сбоев прервана, счётчик обнуляем.
        browserFailuresRef.current = 0;
        // VOICE_DUP_FIX: куски ВНУТРИ одной сессии тоже склеиваем по перекрытию. Chrome на Android
        // отдаёт «накопительные» результаты, где каждый следующий — надмножество предыдущего
        // («Привет», «Привет Как», «Привет Как дела»); простое сложение строк давало удвоение,
        // которое на ПК не воспроизводилось, потому что там куски не пересекаются.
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
        console.info('[Voice] result', { sessionFinal, interim });
      };

      recognition.onerror = (event: any) => {
        console.error('[Voice] recognition error:', event.error, event);
        switch (event.error) {
          case 'not-allowed':
            // Разрешение — честная терминальная ошибка: серверный фолбэк её не обойдёт.
            detachBrowserRecognition();
            listeningRef.current = false;
            setIsRecording(false);
            reportMicError({ name: 'NotAllowedError' });
            break;
          case 'service-not-allowed':
            // SERVER_STT_FALLBACK: сервис распознавания браузера недоступен (частый случай в Edge и
            // корпоративных сетях) — это не «нет интернета» у пользователя. Молча записываем аудио и
            // распознаём на сервере, баннер показываем только если и это не выйдет.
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
            // SERVER_STT_FALLBACK: временные сбои не фатальны — тихий перезапуск, затем запись.
            handleBrowserTransientFailure(event.error, startSession);
            break;
          case 'no-speech':
            // Transient; the restart in onend keeps listening.
            break;
          default:
            // Неизвестный код движка тоже считаем временным: несколько попыток, потом серверный STT.
            handleBrowserTransientFailure(String(event.error ?? 'unknown'), startSession);
            break;
        }
      };

      // The browser may still end a continuous session on its own (long silence, network
      // hiccup). Restart it so listening lasts until the user taps the mic again.
      recognition.onend = () => {
        console.info('[Voice] recognition ended', {
          listening: listeningRef.current,
          hadResult: sessionHasResultRef.current,
        });
        if (!listeningRef.current) return;

        // VOICE_DUP_FIX: сессию закрывает сам браузер — переносим её текст в общий транскрипт
        // один раз (склейка по перекрытию не даст одной фразе повториться).
        commitSession();
        applyTranscript();

        // A session that produced nothing at all means the recognizer cannot actually work
        // here (blocked service, dropped packets). Первые две пустые сессии перезапускаем молча,
        // третья подряд — тихо уходим в запись и серверный STT (SERVER_STT_FALLBACK).
        if (!sessionHasResultRef.current) {
          emptySessionsRef.current += 1;
          handleBrowserTransientFailure('empty-session', startSession);
          return;
        }
        sessionHasResultRef.current = false;
        browserFailuresRef.current = 0;

        // Новая сессия — новый объект распознавателя (см. VOICE_DUP_FIX выше).
        scheduleVoiceRestart(250, startSession);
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
        // SERVER_STT_FALLBACK: движок не смог стартовать — несколько тихих попыток, затем запись.
        console.warn('[Voice] recognition.start failed:', err);
        handleBrowserTransientFailure('start-failed', startSession);
      }
    }

    startSession();
  }

  function handleMicErrorDismiss() {
    setMicError(null);
  }

  // LIVE_VOICE_DISABLED: закомментировано временно, см. 2026-09-17
  // Live-кнопка скрыта: кнопка отправки больше не переключается в live-режим.
  const hasInputText = value.trim().length > 0;
  // SERVER_STT_FALLBACK: кнопка микрофона активна и в стриминговой сессии, и во время записи для
  // серверного распознавания; пока сервер думает («Распознаю…»), повторные клики запрещены.
  const micActive = isRecording || voiceRecording.isRecording;
  // const isFlashModel = model === 'ConexyV1-flash';
  // const showVoiceButton = isFlashModel && !hasInputText;

  // VISUAL_DESKTOP: модель-пикер рендерится либо в строке ввода, либо пилюлей над полем (как режим в референсе).
  const renderModelPicker = () => (
    <ModelPicker
      model={model}
      onModelChange={onModelChange}
      mode={mode}
      thinking={thinking}
      onThinkingChange={onThinkingChange}
      reasoningEffort={reasoningEffort}
      onReasoningEffortChange={onReasoningEffortChange}
      smartSearch={smartSearch}
      onSmartSearchChange={onSmartSearchChange}
      coworkLocked={coworkLocked}
      onCoworkLockedClick={onCoworkLockedClick}
      locked={locked}
      orchestra={orchestra}
      onOrchestraChange={onOrchestraChange}
      orchestraAvailable={orchestraAvailable}
      onUpgradeClick={onUpgradeClick}
      executionTarget={executionTarget}
      onDevice={executionOnDevice}
    />
  );
  return (
    <div className="inputbar-wrap" ref={wrapRef}>
      {skillsOpen && <SkillsDialog onClose={() => setSkillsOpen(false)} />}
      {limitHint && (
        <div className="inputbar-limit">{t('input.maxFiles')}</div>
      )}
      {attachError && (
        <div className="inputbar-error" role="alert">
          <span className="inputbar-error__text">{attachError}</span>
          <button
            className="inputbar-error__close"
            onClick={() => setAttachError(null)}
            aria-label={t('common.close')}
            type="button"
          >
            <CloseIcon size={12} />
          </button>
        </div>
      )}
      {micError && (
        <div className="inputbar-error" role="alert">
          <span className="inputbar-error__text">{micError}</span>
          <button
            className="inputbar-error__close"
            onClick={handleMicErrorDismiss}
            aria-label={t('common.close')}
            type="button"
          >
            <CloseIcon size={12} />
          </button>
        </div>
      )}

      {/* SERVER_STT_FALLBACK: запись уже остановлена, сервер распознаёт — видимый статус вместо
          «ничего не происходит»; кнопка микрофона на это время заблокирована. */}
      {isTranscribing && (
        <div className="inputbar-edit" role="status" aria-live="polite">
          <span className="inputbar-edit__label">{t('input.micTranscribing')}</span>
        </div>
      )}

      {editTarget && (
        <div className="inputbar-edit" role="status">
          <span className="inputbar-edit__label">{t('input.editingMessage')}</span>
          <button
            className="inputbar-edit__cancel"
            onClick={() => onCancelEdit?.()}
            aria-label={t('common.cancel')}
            title={t('common.cancel')}
            type="button"
          >
            <CloseIcon size={13} />
          </button>
        </div>
      )}

      {/* VISUAL_DESKTOP: как в референсе — рабочая область и режим пилюлями над полем ввода. */}
      {!isMobile && visualDesktop && (
        <div className="inputbar__visual-chips">
          {workspaceChip}
          <span className="inputbar__visual-mode">{renderModelPicker()}</span>
        </div>
      )}


      <div
        className={`inputbar ${attachments.length > 0 ? 'inputbar--attachments' : ''} ${editTarget ? 'inputbar--editing' : ''} ${expanded ? 'inputbar--expanded' : ''} ${visualDesktop ? 'inputbar--visual' : ''}`}
      >
        {/* ATTACHMENT_UPLOAD: превью живёт ВНУТРИ композера (как в Gemini), а не отдельной полосой
            над ним: так видно, что фото прикреплено к сообщению, а не висит само по себе. */}
        {attachments.length > 0 && (
          <div className="inputbar__attachments inputbar__draft-attachments" data-no-drawer-swipe>
            {attachments.map((a) => {
              const isImage = a.contentType.startsWith('image/');
              return (
                <div
                  key={a.id}
                  className={`inputbar-draft-tile ${isImage ? 'inputbar-draft-tile--image' : 'inputbar-draft-tile--file'}`}
                  title={a.fileName}
                >
                  <div className="inputbar-draft-tile__media">
                    {isImage ? <DraftAttachmentImage attachment={a} /> : <FileIcon size={18} aria-hidden="true" />}
                  </div>
                  <div className="inputbar-draft-tile__name">{a.fileName}</div>
                  {a.loading && (
                    <span className="inputbar-draft-tile__progress" role="status" aria-label={t('input.uploading')}>
                      <span style={{ transform: `scaleX(${a.progress ?? 0.06})` }} aria-hidden="true" />
                    </span>
                  )}
                  <button
                    className="inputbar-draft-tile__remove"
                    onClick={() => removeAttachment(a.id)}
                    aria-label={t('input.removeFile', { name: a.fileName })}
                    type="button"
                  >
                    <span><CloseIcon size={11} /></span>
                  </button>
                </div>
              );
            })}
          </div>
        )}

        <div className="inputbar__row">
          <div className="attach-wrap" ref={menuRef}>
          <button
            className="icon-btn attach-btn"
            onClick={() => {
              setMenuOpen((o) => !o);
              triggerHaptic('light');
            }}
            title={t('input.addFiles')}
            aria-label={t('input.addFiles')}
          >
            <PlusIcon size={20} />
          </button>
        </div>

        <input
          ref={fileRef}
          type="file"
          multiple
          hidden
          accept="image/*,text/*,.pdf,.doc,.docx,.rtf,.odt,.xls,.xlsx,.ppt,.pptx,.csv,.json,.xml,.yaml,.yml,.md,.zip"
          onChange={(e) => {
            if (e.target.files?.length) void addFiles(e.target.files);
            e.target.value = '';
          }}
        />
        <input
          ref={photoRef}
          type="file"
          accept="image/*"
          multiple
          hidden
          onChange={(e) => {
            if (e.target.files?.length) void addFiles(e.target.files);
            e.target.value = '';
          }}
        />
        {isMobile && (
          <input
            ref={cameraRef}
            type="file"
            accept="image/*"
            capture="environment"
            hidden
            onChange={(e) => {
              if (e.target.files?.length) void addFiles(e.target.files);
              e.target.value = '';
            }}
          />
        )}
        <input
          ref={codeRef}
          type="file"
          accept=".cs,.ts,.tsx,.js,.jsx,.json,.py,.html,.css,.sql"
          multiple
          hidden
          onChange={(e) => {
            if (e.target.files?.length) void addFiles(e.target.files, true);
            e.target.value = '';
          }}
        />

        <textarea
          ref={textareaRef}
          className="inputbar__textarea"
          // KEYBOARD_CLOSE: marks the field the keyboard handler is allowed to blur when the on-screen
          // keyboard is dismissed (a transcript message being edited is a textarea too).
          data-composer-input="true"
          // T9_POPUP: на телефоне плашка орфографии WebView («легально / Удалить») ставится по
          // координатам слова при открытой клавиатуре и не двигается, когда клавиатура прячется и
          // композер уезжает вниз — она зависала посреди пустого экрана. Исправления остаются
          // в строке подсказок самой клавиатуры (автозамена Gboard/Samsung работает как раньше).
          spellCheck={!isMobile}
          rows={1}
          disabled={disabled}
          placeholder={visualDesktop ? t('input.placeholderVisual') : t('input.placeholder')}
          value={value}
          onChange={(e) => {
            // Высоту подгоняет лейаут-эффект по value — второй вызов здесь был лишним reflow.
            setValue(e.target.value);
          }}
          onKeyDown={handleKeyDown}
          onPaste={handlePaste}
          onFocus={onComposerFocus}
          onBlur={onComposerBlur}
          enterKeyHint={enterInsertsNewline ? 'enter' : 'send'}
        />

        {/* VISUAL_DESKTOP: чип рабочей области — только в окне `/desktop` (проп передаёт App).
            Стоит рядом с кнопкой модели: папку видно и можно сменить, не открывая меню моделей. */}
        {!isMobile && !visualDesktop && workspaceChip}

        {!isMobile && !visualDesktop && renderModelPicker()}

        {/* Mobile: компактный чип модели рядом с кнопками — не тянуться в верхний угол. */}
        {isMobile && showMobileModel && (
          <div className="inputbar__modelchip">
            <ModelPicker
              model={model}
              onModelChange={onModelChange}
              mode={mode}
              thinking={thinking}
              onThinkingChange={onThinkingChange}
              reasoningEffort={reasoningEffort}
              onReasoningEffortChange={onReasoningEffortChange}
              smartSearch={smartSearch}
              onSmartSearchChange={onSmartSearchChange}
              locked={locked}
              coworkLocked={coworkLocked}
              onCoworkLockedClick={onCoworkLockedClick}
              orchestra={orchestra}
              onOrchestraChange={onOrchestraChange}
              orchestraAvailable={orchestraAvailable}
              onUpgradeClick={onUpgradeClick}
              executionTarget={executionTarget}
              onDevice={executionOnDevice}
              plain
            />
          </div>
        )}

        <button
          className="mic-btn prompt-btn"
          onClick={() => window.dispatchEvent(new Event('conexy:open-prompts'))}
          type="button"
          title={t('input.prompts')}
          aria-label={t('input.prompts')}
        >
          <span aria-hidden="true"><SparkleGlyphIcon size={19} /></span>
        </button>

        <button
          className={`mic-btn ${micActive ? 'mic-btn--active' : ''}`}
          onClick={handleMicClick}
          type="button"
          title={isTranscribing ? t('input.micTranscribing') : micActive ? t('input.stopRecording') : t('input.voiceInput')}
          aria-label={isTranscribing ? t('input.micTranscribing') : micActive ? t('input.stopRecording') : t('input.voiceInput')}
          disabled={disabled || isTranscribing}
        >
          <MicIcon size={19} />
        </button>

        {!isMobile && visualDesktop && accessChip}

        {isGenerating ? (
          <button
            className="send-btn send-btn--stop"
            onClick={onStop}
            title={t('input.stopGeneration')}
            aria-label={t('input.stopGeneration')}
          >
            <StopIcon size={18} />
          </button>
        ) : (
          <button
            type="submit"
            onClick={() => void submit()}
            // SEND_KEEPS_FOCUS: гасим фокус кнопки на pointerdown, но НЕ отправляем здесь.
            // Если отправить на pointerdown, кнопка успевает превратиться в «стоп», и палец
            // при отпускании нажимает уже её — генерация останавливается сразу после старта.
            onPointerDown={(e) => {
              if (e.pointerType !== 'mouse') e.preventDefault();
            }}
            title={uploading ? t('input.uploading') : t('common.send')}
            aria-label={uploading ? t('input.uploading') : t('common.send')}
            className="send-btn"
            disabled={disabled || uploading || (!hasInputText && attachments.length === 0)}
          >
            <span className="send-btn__icon">
              <VoiceWaveIcon size={16} />
            </span>
            <span className="send-btn__icon send-btn__icon--on">
              <SendIcon size={16} />
            </span>
          </button>
        )}
        </div>
      </div>
      <BottomSheet
        open={menuOpen}
        onClose={() => setMenuOpen(false)}
        title={t('input.addFiles')}
        ariaLabel={t('input.addFiles')}
      >
        <div className="sheet-attach">
          <div className="sheet-attach__grid">
            {isMobile && (
              <button
                type="button"
                className="sheet-attach__card"
                onClick={() => {
                  setMenuOpen(false);
                  cameraRef.current?.click();
                }}
              >
                <CameraIcon size={24} />
                <span>{t('input.takePhoto')}</span>
              </button>
            )}
            <button
              type="button"
              className="sheet-attach__card"
              onClick={() => {
                setMenuOpen(false);
                photoRef.current?.click();
              }}
            >
              <PhotoIcon size={24} />
              <span>{t('input.photos')}</span>
            </button>
            <button
              type="button"
              className="sheet-attach__card"
              onClick={() => {
                setMenuOpen(false);
                fileRef.current?.click();
              }}
            >
              <UploadIcon size={24} />
              <span>{t('input.uploadFiles')}</span>
            </button>
          </div>
          <div className="sheet-attach__list">
            <button
              type="button"
              className="sheet-row"
              onClick={() => {
                setMenuOpen(false);
                codeRef.current?.click();
              }}
            >
              <CodeIcon size={19} />
              <span>{t('input.importCode')}</span>
            </button>
            <button
              type="button"
              className="sheet-row"
              onClick={() => {
                setMenuOpen(false);
                setSkillsOpen(true);
              }}
            >
              <LightbulbIcon size={19} />
              <span>{t('skills.menu')}</span>
            </button>
          </div>
        </div>
      </BottomSheet>
    </div>
  );
}
