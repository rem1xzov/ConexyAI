import { ComputerView, isComputerStep } from './ComputerView';
import { memo, useEffect, useMemo, useRef, useState, type KeyboardEvent } from 'react';
import { useTranslation } from 'react-i18next';
import type { ChatMessage } from '../types/chat';
import type { CommandDecisionHandler } from '../types/signalr';
import { assistantPhase } from '../utils/assistantPhase';
import { artifactsToMarkdown, splitArtifacts } from '../utils/artifacts';
import { producedFiles } from '../utils/producedFiles';
import { copyText } from '../utils/clipboard';
import { triggerHaptic } from '../utils/haptics';
import { ConexyLogo } from './ConexyLogo';
import { ThinkingStep } from './ThinkingStep';
import { VisionGallery } from './VisionGallery';
import { SentAttachmentRail } from './AttachmentGrid';
import { AgentTimeline, feedSummary } from './AgentTimeline';
import { blocksFromLegacy, isTerminalToolStatus } from '../utils/turnBlocks';
import { TodoPanel } from './TodoPanel';
import { AssistantContent } from './artifacts/AssistantContent';
import { ProducedFiles } from './ProducedFiles';
import { MessageActions } from './MessageActions';
import { safeErrorText } from '../utils/humanError';// WEB_DEVICE: добавлено 2026-10-18
import { MessageExtras } from './ChatExtras';
import { DeviceTurnExtras, DeviceQuestionCards } from './DeviceTurnExtras';
import { StatusLane } from './motion/StatusLane';
import { VariantPager } from './VariantPager';
import { CopyIcon, EditIcon, RefreshIcon, ShareIcon, TextSelectIcon } from './Icons';
import './MessageStop.css';

interface MessageBubbleProps {
  message: ChatMessage;
  /** Supplied by the feed once so historical bubbles need no media-query listeners. */
  isMobile?: boolean;
  onRegenerate?: (assistantMessageId: string) => void;
  onEditMessage?: (messageId: string, newContent: string) => void;
  // COMPOSER_EDIT: добавлено 2026-10-01 — на телефоне редактирование уезжает в поле ввода
  // сообщения (как в Gemini), а не живёт inline в пузыре.
  /** Mobile: open this user message for editing inside the composer. */
  onBeginEdit?: (messageId: string, content: string) => void;
  /** Switch the visible user-message branch (no request). */
  onBranchChange?: (userMessageId: string, index: number) => void;
  /** Switch the visible assistant version (no request). */
  onVersionChange?: (assistantMessageId: string, index: number) => void;
  /** True while another message is being edited in the composer: this one fades. */
  dimmed?: boolean;
  // COMMAND_CONFIRM: добавлено 2026-09-20
  onCommandDecision?: CommandDecisionHandler;
  // NEW_CHAT_LOGO: добавлено 2026-09-20
  /** True for the newest message in the feed — only it carries the "new chat" mark. */
  isLast?: boolean;
  // BUGFIX_LAST_USER_ACTIONS: добавлено 2026-09-22
  /** True only for the newest user message — the edit/resend row is hidden on older prompts. */
  isLastUserMessage?: boolean;
  /** Starts a fresh conversation when the underlying reply mark is clicked. */
  onNewChat?: () => void;
  // CONTINUE_GENERATION: добавлено 2026-09-21
  /** Resumes a stopped answer from the text already on screen. */
  onStopComputer?: () => void;
  onContinue?: (messageId: string) => void;
  // AGENT_FEED_ZED: добавлено 2026-09-23
  /** Opens a path mentioned by an agent action row in the workspace editor. */
  onOpenFile?: (path: string) => void;
  // FILE_CARDS: добавлено 2026-09-24
  /** Chat (= workspace) id, needed to download files the agent produced. */
  chatId?: string;
  // INTERLEAVED_STREAM: добавлено 2026-09-24
  /**
   * True for the agent tabs (Coder/Cowork). Only they own their text in the chronological feed; the
   * plain chat and students paths keep the answer in its own bubble, as before.
   */
  agentTurn?: boolean;
}

// TURN_TIMER: добавлено 2026-09-24 (ревью L3)
// «Продолжить» оживляет то же сообщение, и его createdAt остаётся временем исходного ответа, так
// что секундомер сразу показывал «10м 3с». Момент, когда сообщение (снова) перешло в streaming,
// запоминаем здесь; карта живёт на уровне модуля, поэтому переживает переключение чатов, когда
// пузырь размонтируется и монтируется заново.
// LIVE_ACTIVITY: добавлено 2026-11-27 (жалоба #3) — после того как финальный ответ уже выведен,
// ход продолжается проверками (сборка, тесты, аудитор), и без индикатора чат выглядит зависшим.
// Строка живёт под ответом всё время, пока сообщение в статусе `streaming` и сервер прислал
// `currentAction.label` («Проверяю изменения (аудитор)…», «Запускаю тесты: …» и т.п.), и исчезает
// вместе с завершением хода.
// DEVICE_FEED_UI: добавлено 2026-12-07 — розовую пульсирующую точку и три прыгающие точки
// заменил нейтральный спиннер (`.activity-spinner`): «AI-slop» кружки не должны мигать в чате.
// OPENCODE_MOTION: вместо пилюли с кружком — полоса статуса opencode (StatusLane): держит высоту,
// пока ход идёт, подпись мерцает световым окном; исчезновение подписи не двигает ленту.
function AgentActivityLine({ label }: { label: string | null }) {
  return <StatusLane label={label} collapsed={!label} />;
}

const turnStartedAt = new Map<string, number>();

function useTurnStart(messageId: string, status: ChatMessage['status'], createdAt: number): number {
  const [prevStatus, setPrevStatus] = useState(status);
  if (prevStatus !== status) {
    setPrevStatus(status);
    if (status === 'streaming') turnStartedAt.set(messageId, Date.now());
  }
  const recorded = turnStartedAt.get(messageId);
  return recorded !== undefined && recorded > createdAt ? recorded : createdAt;
}

function MessageBubbleBase({
  message,
  isMobile = false,
  onRegenerate,
  onEditMessage,
  onBeginEdit,
  onBranchChange,
  onVersionChange,
  dimmed = false,
  onCommandDecision,
  isLast = false,
  isLastUserMessage = false,
  onNewChat,
  onStopComputer,
  onContinue,
  onOpenFile,
  chatId,
  agentTurn = false,
}: MessageBubbleProps) {
  const { t } = useTranslation();
  const [editing, setEditing] = useState(false);
  const [draft, setDraft] = useState('');
  // MESSAGE_MENU: контекстное меню по долгому нажатию/правому клику на пузыре пользователя.
  const [menuOpen, setMenuOpen] = useState(false);
  const [menuCopied, setMenuCopied] = useState(false);
  const menuRef = useRef<HTMLDivElement | null>(null);
  const contentRef = useRef<HTMLDivElement | null>(null);
  const pressTimer = useRef<number | null>(null);
  const pressOrigin = useRef<{ x: number; y: number } | null>(null);

  const isUser = message.role === 'user';
  const turnStart = useTurnStart(message.id, message.status, message.createdAt);
  // MOTION: only a freshly created message animates in. Restored history must not replay the
  // entrance every time the chat is opened.
  const enterMotion = Date.now() - message.createdAt < 2500;

  const content = message.content ?? '';
  const thinking = message.thinking ?? '';
  const screenshots = message.screenshots ?? [];
  const streaming = message.status === 'streaming';
  // FLASH_NO_VISUALS: Flash не рассуждает и не выполняет шаги — у него не должно быть ни плашки
  // текущего действия («Думаю…», «Анализирую архитектуру…»), ни строк инструментов в ленте.
  const isFlash = message.model === 'ConexyV1-flash';

  const hasThinking = thinking.length > 0;
  const hasScreenshots = screenshots.length > 0;
  // STREAM_ABORT: незакрытый артефакт после конца потока — такая же причина предложить «Продолжить»,
  // как и явная остановка: ответ оборван, и пользователь может дописать его одним кликом.
  const hasIncompleteArtifact = useMemo(
    () =>
      !streaming &&
      splitArtifacts(content, false).some(
        (segment) => segment.kind === 'artifact' && !segment.artifact.complete && !segment.artifact.pendingTag,
      ),
    [content, streaming],
  );

  const currentAction = message.currentAction ?? null;
  const toolActions = message.toolActions ?? [];
  const todos = message.todos ?? [];
  // ATTACHMENTS_IN_BUBBLE: добавлено 2026-09-21
  const attachments = message.attachments ?? [];

  // ASSISTANT_PHASES: добавлено 2026-09-20 — the message lifecycle drives what is shown:
  // a reasoning accordion and tool pills while working, then the streamed answer.
  const phase = assistantPhase(message);
  // OPENCODE_MOTION: «running light»-логотип убран — работу показывает полоса статуса (StatusLane)
  // и радары в строках ленты, как в opencode. Лишний пульсирующий знак был визуальным шумом.
  // AGENT_FEED_ZED: в агентской ленте каждый шаг размышления теперь сам раскрывает свой кусок
  // reasoning-а (ThinkingStep), поэтому отдельная аккордеон-«Процесс размышлений» наверху была бы
  // тем же текстом дважды. Оставляем её только там, где шагов нет: обычный чат, а также
  // восстановленное после перезагрузки сообщение (steps живут только в памяти вкладки).
  const hasSteps = agentTurn && (message.steps?.length ?? 0) > 0;
  // INTERLEAVED_STREAM: the chronological feed, built once per event batch. A message restored from
  // a cache written before the feed existed has none, so its flat fields are replayed — which keeps
  // its tools and reasoning exactly where the old timeline drew them. Only an agent turn replays its
  // answer into the feed; everywhere else the answer stays a separate bubble (see `feed.text`).
  const rawFeed = useMemo(
    () =>
      message.blocks ??
      blocksFromLegacy({
        toolActions: message.toolActions,
        // THINKING_ONCE: reasoning steps belong to the agent feed only. A chat turn (Flash/Pro) gets
        // ONE thinking block at the top of the answer, not a row per backend phase.
        steps: agentTurn ? message.steps : undefined,
        thinking,
        content,
        withContent: agentTurn,
      }),
    [message.blocks, message.toolActions, message.steps, thinking, content, agentTurn],
  );
  // FLASH_NO_VISUALS: даже если сервер прислал шаги для хода Flash, в ленте остаётся только его
  // ответ. Иначе под ответом висели бы строки действий, которых у быстрой модели быть не должно.
  const steps = rawFeed.filter(isComputerStep);
  const feed = isFlash ? rawFeed.filter((block) => block.type === 'text') : rawFeed;
  // What the feed already renders. Each of these used to be drawn separately as well — the reasoning
  // accordion, the plan and the answer bubble — which is exactly how the answer ended up glued to the
  // bottom, away from the tools it talked about.
  const parts = feedSummary(feed);
  // FLASH_NO_THINKING: Flash не рассуждает. Пауза до первого токена давала phase === 'thinking',
  // и у быстрой модели висел аккордеон «Процесс размышлений» с заглушкой «Думаю…». Теперь для
  // ходов Flash он показывается только при реально пришедших reasoning-токенах (их быть не
  // должно — модель принудительно отключена на бэкенде). Для Pro аккордеон работает как раньше.
  const modelReasons = message.model !== 'ConexyV1-flash';
  const showThinkingAccordion =
    modelReasons && (hasThinking || phase === 'thinking') && !hasSteps && !parts.thoughts;
  // Live agent status, rendered as a pill only when no tool event already covers it.
  // INTERLEAVED_STREAM: offered for every phase now, not just `tool_calling`. Some phases stream no
  // text of their own — the auditor review is one — so this label is the only trace of them, and the
  // feed hides the pill whenever a thought or tool block is running anyway.
  // FINISHED_STATUS: «Готово» (статус idle с бэкенда) — это не действие, а факт завершения, и
  // отдельной плашкой под ответом оно не нужно.
  // OPENCODE_MOTION: единый motion-язык для ВСЕХ моделей (Flash/Pro/Coder/Cowork): вместо пилюли
  // с кружком — полоса статуса с шиммером, и Flash больше не исключён из неё.
  const actionPill =
    streaming && currentAction && currentAction.stage !== 'idle' && currentAction.label
      ? { label: currentAction.label }
      : null;
  // LIVE_ACTIVITY: пока ход идёт, сервер присылает текущую фазу в `currentAction`. Показываем её
  // отдельной строкой под ответом, но только там, где собственная плашка AgentTimeline не видна:
  // таймлайн прячет её, если в ленте есть блок размышлений или ещё что-то выполняется. Именно это
  // и происходило у агентских ходов — блок размышлений есть всегда, поэтому проверка после готового
  // ответа («Проверяю изменения (аудитор)…», «Запускаю тесты: …») вообще не была видна.
  const hasThoughtBlock = feed.some((block) => block.type === 'thought');
  const feedStepRunning = feed.some((block) => {
    if (block.type === 'tool') return !isTerminalToolStatus(block.status);
    return block.type === 'thought' && streaming && block.durationMs === undefined;
  });
  // OPENCODE_MOTION: живое размышление (аккордеон Pro или строка ленты) занимает место полосы
  // статуса — как в opencode lane уступает место live thought, двух индикаторов сразу нет.
  const thoughtLive = showThinkingAccordion && streaming && phase === 'thinking';
  // OPENCODE_MOTION: до первого токена у любой модели висит мерцающая строка «Работаю…» —
  // пауза не выглядит зависанием, и отдельный «running light»-логотип больше не нужен.
  // LIVE_ACTIVITY_DEDUP: во время живого размышления аккордеон «Размышление» уже единственный
  // статус — плашку currentAction («Анализирую…») под ним больше не дублируем.
  const statusPill =
    (thoughtLive ? null : actionPill) ??
    (streaming && !feedStepRunning && !hasThoughtBlock && !thoughtLive && !content.trim()
      ? { label: t('message.working') }
      : null);
  const timelineShowsStatus =
    Boolean(statusPill) && !feedStepRunning && !hasThoughtBlock && !thoughtLive;
  // DEVICE_FEED_UI: пока в ленте есть живой шаг (инструмент или размышление), его подпись уже
  // видна в самой ленте — отдельная плашка «Выполняю: …» дублировала бы её. Оставляем плашку
  // только для фаз, которых в ленте нет (аудитор, проверка после готового ответа).
  const activityLabel =
    streaming && statusPill && !timelineShowsStatus && !feedStepRunning && !thoughtLive
      ? statusPill.label
      : null;
  const showActions = message.status !== 'streaming';
  const stopped = message.status === 'stopped';
  const directRetry = isLast && !dimmed && stopped ? onRegenerate : undefined;
  // FILE_CARDS: files the agent wrote during this turn, derived from its logs and editor events.
  const logs = message.logs;
  const files = useMemo(
    () => (isUser ? [] : producedFiles({ logs, toolActions: message.toolActions })),
    [isUser, logs, message.toolActions],
  );
  // ARTIFACTS: copy / export get ordinary fenced blocks instead of raw <conexy_artifact> markup.
  const exportContent = useMemo(() => (isUser ? content : artifactsToMarkdown(content)), [isUser, content]);

  function startEdit() {
    // COMPOSER_EDIT: правка открывается в поле ввода (как в Gemini/DeepSeek), а не inline в пузыре.
    if (onBeginEdit) {
      onBeginEdit(message.id, content);
      return;
    }
    setDraft(content);
    setEditing(true);
  }

  function commitEdit() {
    const next = draft.trim();
    if (!next) return;
    setEditing(false);
    onEditMessage?.(message.id, next);
  }

  function cancelEdit() {
    setEditing(false);
    setDraft('');
  }

  function handleEditKeyDown(e: KeyboardEvent<HTMLTextAreaElement>) {
    if (e.key === 'Enter' && !e.shiftKey) {
      e.preventDefault();
      commitEdit();
    } else if (e.key === 'Escape') {
      cancelEdit();
    }
  }

  // MESSAGE_MENU: вне меню или Escape — закрыть; долгое нажатие на пузыре — открыть.
  useEffect(() => {
    if (!menuOpen) return;
    function closeOnOutside(event: PointerEvent) {
      if (menuRef.current && event.target instanceof Node && !menuRef.current.contains(event.target)) {
        setMenuOpen(false);
      }
    }
    function closeOnEscape(event: globalThis.KeyboardEvent) {
      if (event.key === 'Escape') setMenuOpen(false);
    }
    document.addEventListener('pointerdown', closeOnOutside);
    document.addEventListener('keydown', closeOnEscape);
    return () => {
      document.removeEventListener('pointerdown', closeOnOutside);
      document.removeEventListener('keydown', closeOnEscape);
    };
  }, [menuOpen]);

  function cancelPress() {
    if (pressTimer.current !== null) {
      window.clearTimeout(pressTimer.current);
      pressTimer.current = null;
    }
    pressOrigin.current = null;
  }

  function beginPress(x: number, y: number) {
    cancelPress();
    pressOrigin.current = { x, y };
    pressTimer.current = window.setTimeout(() => {
      pressTimer.current = null;
      setMenuOpen(true);
      triggerHaptic('medium');
    }, 450);
  }

  function movePress(x: number, y: number) {
    if (pressTimer.current === null) return;
    const origin = pressOrigin.current;
    if (origin && Math.hypot(x - origin.x, y - origin.y) > 10) cancelPress();
  }

  async function menuCopy() {
    if (await copyText(content)) {
      setMenuCopied(true);
      window.setTimeout(() => setMenuCopied(false), 1200);
    }
    setMenuOpen(false);
  }

  function menuSelectText() {
    const element = contentRef.current;
    if (element) {
      const range = document.createRange();
      range.selectNodeContents(element);
      const selection = window.getSelection();
      selection?.removeAllRanges();
      selection?.addRange(range);
    }
    setMenuOpen(false);
  }

  async function menuShare() {
    setMenuOpen(false);
    try {
      if (navigator.share) await navigator.share({ text: content });
      else await copyText(content);
    } catch {
      // Пользователь отменил системный share — ничего не делаем.
    }
  }

  function menuEdit() {
    if (!isLastUserMessage) return;
    setMenuOpen(false);
    onBeginEdit?.(message.id, content);
  }

  // User message: pushed to the right edge of the centered column.
  if (isUser) {
    const showUserBubble = editing || content.trim().length > 0 || attachments.length === 0;
    return (
      <div className={`w-full max-w-3xl mx-auto my-4 flex flex-col items-end px-2${enterMotion ? ' msg-enter' : ''}${dimmed ? ' msg--dimmed' : ''}`}>
        {attachments.length > 0 && !editing && (
          <SentAttachmentRail attachments={attachments} isMobile={isMobile} />
        )}

        {showUserBubble && (
          <div
            className={`user-bubble relative chat-surface rounded-2xl px-4 py-2.5 shadow-sm ${editing ? 'w-full max-w-[85%]' : 'w-fit max-w-[85%]'}`}
            onContextMenu={(event) => {
              event.preventDefault();
              setMenuOpen(true);
            }}
            onTouchStart={(event) => {
              const touch = event.touches[0];
              if (touch) beginPress(touch.clientX, touch.clientY);
            }}
            onTouchMove={(event) => {
              const touch = event.touches[0];
              if (touch) movePress(touch.clientX, touch.clientY);
            }}
            onTouchEnd={cancelPress}
            onTouchCancel={cancelPress}
          >
            {editing ? (
              <div className="w-full min-w-0">
                <textarea
                  className="w-full min-w-0 chat-input rounded-lg px-3 py-2 text-base leading-relaxed outline-none resize-y"
                  rows={3}
                  value={draft}
                  onChange={(e) => setDraft(e.target.value)}
                  onKeyDown={handleEditKeyDown}
                  autoFocus
                />
                <div className="flex justify-end gap-2 mt-2">
                  <button
                    className="px-2.5 py-1 rounded-md text-xs chat-btn"
                    onClick={cancelEdit}
                  >
                    {t('common.cancel')}
                  </button>
                  <button
                    className="px-2.5 py-1 rounded-md text-xs chat-btn-accent disabled:opacity-40"
                    onClick={commitEdit}
                    disabled={!draft.trim()}
                  >
                    {t('common.send')}
                  </button>
                </div>
              </div>
            ) : (
              <div ref={contentRef} className="whitespace-pre-wrap text-base leading-relaxed break-words">{content}</div>
            )}

            {menuOpen && (
              <div className="message-menu" ref={menuRef} role="menu">
                <button type="button" role="menuitem" className="message-menu__item" onClick={() => void menuCopy()}>
                  <CopyIcon size={18} />
                  <span>{menuCopied ? t('message.copied') : t('message.copy')}</span>
                </button>
                <button type="button" role="menuitem" className="message-menu__item" onClick={menuSelectText}>
                  <TextSelectIcon size={18} />
                  <span>{t('message.selectText')}</span>
                </button>
                <button
                  type="button"
                  role="menuitem"
                  className="message-menu__item"
                  onClick={menuEdit}
                  disabled={!isLastUserMessage}
                  title={isLastUserMessage ? undefined : t('message.editLastOnly')}
                >
                  <EditIcon size={18} />
                  <span>{t('message.edit')}</span>
                </button>
                <button type="button" role="menuitem" className="message-menu__item" onClick={() => void menuShare()}>
                  <ShareIcon size={18} />
                  <span>{t('message.share')}</span>
                </button>
              </div>
            )}
          </div>
        )}

        {message.branches && message.branches.length > 1 && (
          <VariantPager
            current={(message.activeBranch ?? 0) + 1}
            total={message.branches.length}
            onChange={(index) => onBranchChange?.(message.id, index)}
            className="variant-pager--user"
          />
        )}
      </div>
    );
  }

  // Assistant message: centered full-width column.
  return (
    <div className={`w-full max-w-3xl mx-auto my-6 px-2${enterMotion ? ' msg-enter' : ''}${dimmed ? ' msg--dimmed' : ''}`}>
      {/* Agent task plan, kept above the working blocks so the required order
          pills -> running light -> answer text stays intact. Once the plan has a block of its own in
          the feed, this would only repeat it. */}
      {!parts.plan && <TodoPanel todos={todos} />}

      {/* QUESTION_DOCK: живой вопрос агента теперь стоит внизу над композером (DeviceQuestionDock),
          как у Claude. В ленте остаётся только свёрнутая строка «Ваш ответ: …» — история ответа. */}
      <DeviceQuestionCards message={message} />

      {/* 1. Thought process: exactly one collapsible plate per answer, before the answer text. */}
      {showThinkingAccordion && (
        <ThinkingStep
          text={thinking}
          running={streaming && phase === 'thinking'}
          startedAt={message.createdAt}
        />
      )}

      {/* 2. Chronological feed: reasoning rows, tool rows and the model's own text in the order
          they happened — a full card only for the commands that need the user's decision. */}
      <AgentTimeline
        blocks={feed}
        messageId={message.id}
        createdAt={message.createdAt}
        streaming={streaming}
        onCommandDecision={onCommandDecision}
        statusPill={statusPill}
        answerStarted={streaming && content.trim().length > 0}
        onOpenPath={onOpenFile}
        agents={message.agents}
      />

      {steps.length > 0 && (
        <ComputerView task={message.taskId} key={message.id} steps={steps} frames={screenshots} live={streaming}
          stopped={stopped} onStop={isLast ? onStopComputer : undefined} />
      )}

      {/* 4. Answer text, for messages the feed does not carry: the plain chat and students paths. */}
      {!parts.text && (
        <div className="w-full chat-text leading-relaxed">
          <div className="break-words">
            <AssistantContent
              messageId={message.id}
              createdAt={message.createdAt}
              content={content}
              streaming={streaming}
            />
          </div>
        </div>
      )}

      {/* FILE_CARDS: добавлено 2026-09-24 — files produced in this turn, with a download button. */}
      <ProducedFiles files={files} chatId={chatId} onOpenFile={onOpenFile} />

      {/* WEB_DEVICE: добавлено 2026-10-18 — ожидание ПК и «Изменения на ПК» под ответом.
          Вопросы агента живут выше (DeviceQuestionCards), у начала ответа. */}
      <DeviceTurnExtras message={message} />

      {/* CHAT_EXTRAS: источники, follow-up подсказки и артефакт с кодом под готовым ответом. */}
      {message.status === 'complete' && !agentTurn && <MessageExtras message={message} />}

      {/* LIVE_ACTIVITY: строка текущей фазы — под уже выведенным ответом (в том числе под длинным
          и полностью отрисованным), поэтому проверка после ответа видна в самом чате, а не только
          в тонком статус-баре внизу. До завершения хода остаётся на месте. */}
      {streaming && <AgentActivityLine label={activityLabel} />}



      {message.error && <div className="msg__error">{safeErrorText(message.error) ?? t('errors.default')}</div>}
      {!steps.length && hasScreenshots && <VisionGallery screenshots={screenshots} />}
      {/* M22: screenshots are not kept in local storage; say so instead of letting them vanish. */}
      {!hasScreenshots && (message.screenshotsOmitted ?? 0) > 0 && (
        <p className="message__note muted">{t('render.screenshotsOmitted', { count: message.screenshotsOmitted })}</p>
      )}

      {/* CONTINUE_GENERATION: the stop marker is derived from the status, not baked into the
          text, so the stored content stays exactly the partial answer to resume from. */}
      {stopped && (
        <div className="msg-stop">
          <div className="msg-stop__label" role="status">{t('message.answerStopped')}</div>
          {directRetry && (
            <button
              type="button"
              className="msg-stop__retry"
              onClick={() => directRetry(message.id)}
            >
              <RefreshIcon size={15} />
              {t('message.retryAnswer')}
            </button>
          )}
        </div>
      )}
      {hasIncompleteArtifact && !stopped && (
        <div className="msg-stopped msg-stopped--error">{t('render.artifactInterruptedHint')}</div>
      )}

      {showActions && (
        <MessageActions
          content={exportContent}
          onRegenerate={isLast && onRegenerate && !directRetry && !(stopped && dimmed)
            ? () => onRegenerate(message.id)
            : undefined}
          onContinue={
            (message.status === 'stopped' || hasIncompleteArtifact) && onContinue
              ? () => onContinue(message.id)
              : undefined
          }
        />
      )}

      {message.versions && message.versions.length > 1 && !streaming && (
        <VariantPager
          current={(message.activeVersion ?? 0) + 1}
          total={message.versions.length}
          onChange={(index) => onVersionChange?.(message.id, index)}
        />
      )}

      {/* AI_DISCLAIMER: добавлено 2026-10-01 — честная приписка под каждым ответом модели
          (чат, flash/pro, Coder, Cowork). Показываем только у завершённого ответа. */}
      {!streaming && <p className="msg-disclaimer">{t('message.disclaimer')}</p>}

      {/* NEW_CHAT_LOGO: добавлено 2026-09-20 — after generation the reply ends with a static
          mark that opens a new conversation (with a hint bubble on hover / keyboard focus). */}
      {isLast && !streaming && (
        <div className="msg-newchat">
          <button
            type="button"
            className="msg-newchat__btn"
            onClick={onNewChat}
            disabled={!onNewChat}
            aria-label={t('chat.newChatTooltip')}
          >
            <ConexyLogo size={26} />
          </button>
          <span className="msg-newchat__bubble" role="tooltip">
            {t('chat.newChatTooltip')}
          </span>
        </div>
      )}
    </div>
  );
}

// BUGFIX_PERF: добавлено 2026-09-21
// Every streamed token replaces one message object in the session list, which re-renders the whole
// feed. Memoising the bubble keeps that O(1) instead of re-rendering (and re-parsing) every
// message in a long conversation — that was what made the action row feel laggy to click.
// All callbacks passed in from App are stable (useCallback), so the memo actually holds.
export const MessageBubble = memo(MessageBubbleBase);
