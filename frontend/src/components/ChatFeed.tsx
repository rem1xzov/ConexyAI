import { useCallback, useEffect, useRef, useState } from 'react';
import { useTranslation } from 'react-i18next';
import type { ChatSession } from '../types/chat';
import type { CommandDecisionHandler } from '../types/signalr';
import { MessageBubble } from './MessageBubble';
import { ScrollToBottomButton } from './ScrollToBottomButton';
import { prefersReducedMotion } from '../motion/motionConfig';

interface ChatFeedProps {
  session: ChatSession | null;
  isMobile?: boolean;
  nickname?: string | null;
  onRegenerate?: (assistantMessageId: string) => void;
  onEditMessage?: (messageId: string, newContent: string) => void;
  // COMPOSER_EDIT: на телефоне редактирование открывается в поле ввода сообщения.
  onBeginEdit?: (messageId: string, content: string) => void;
  // BRANCHING / VERSIONS: переключение вариантов без запроса к серверу.
  onBranchChange?: (userMessageId: string, index: number) => void;
  onVersionChange?: (assistantMessageId: string, index: number) => void;
  /** Сообщение, открытое в композере: остальные приглушаются. */
  editingId?: string | null;
  // COMMAND_CONFIRM: добавлено 2026-09-20
  onCommandDecision?: CommandDecisionHandler;
  // NEW_CHAT_LOGO: добавлено 2026-09-20
  onNewChat?: () => void;
  // CONTINUE_GENERATION: добавлено 2026-09-21
  onStopComputer?: () => void;
  onContinue?: (messageId: string) => void;
  // AGENT_FEED_ZED: добавлено 2026-09-23
  /** Opens a file mentioned by an agent action row in the workspace editor. */
  onOpenFile?: (path: string) => void;
  // LOCAL_STORAGE_BUDGET: добавлено 2026-09-24 (M22/M25) — переписка чата грузится с сервера
  // (её нет в кеше этого устройства); без этого открытый чат выглядел бы пустым.
  loading?: boolean;
  loadFailed?: boolean;
  onRetryLoad?: () => void;
  // SMART_AUTOSCROLL: флаг оставлен для совместимости с App (передаётся isAgent), но больше не
  // меняет поведение: и агентские вкладки, и обычный чат теперь следуют за РАЗМЫШЛЕНИЕМ и
  // фиксируются на начале ответа (см. эффект роста ниже).
  followStream?: boolean;
}

export function ChatFeed({
  session,
  isMobile = false,
  nickname,
  onRegenerate,
  onEditMessage,
  onBeginEdit,
  onBranchChange,
  onVersionChange,
  editingId,
  onCommandDecision,
  onNewChat,
  onStopComputer,
  onContinue,
  onOpenFile,
  loading,
  loadFailed,
  onRetryLoad,
  followStream = true,
}: ChatFeedProps) {
  const { t } = useTranslation();
  const scrollRef = useRef<HTMLDivElement>(null);

  // FOLLOW_BOTTOM: добавлено 2026-09-22
  // `pinned` = «пользователь смотрит хвост ленты», то есть автоследование разрешено. Держим его в ref
  // (а не только в state), чтобы эффект слежения читал актуальное значение без перезапуска на
  // каждом изменении флага, и чтобы программный скролл не отключал сам себя.
  const pinnedRef = useRef(true);
  const [showScrollButton, setShowScrollButton] = useState(false);

  const sessionId = session?.id ?? null;
  const messageCount = session?.messages.length ?? 0;
  const lastMessage = session?.messages[messageCount - 1] ?? null;

  // GEOMETRY_SYNC: кнопка «вниз» позиционируется App'ом по измеренному блоку композера
  // (`--scroll-right`/`--scroll-bottom`), а не по краю ленты. Лента с сообщениями появляется и
  // меняется БЕЗ изменения размера своего слота (загрузка транскрипта заменяет заглушку, смена
  // чата переставляет обёртку), поэтому ни ResizeObserver, ни scroll/resize этот момент не видят.
  // Здесь только просим пересчитать геометрию — сам замер остаётся одним (App).
  const hasMessages = Boolean(session && session.messages.length > 0);
  useEffect(() => {
    if (!hasMessages) return;
    window.dispatchEvent(new Event('dsh:composer-geometry'));
  }, [hasMessages, sessionId]);

  const prevSessionIdRef = useRef<string | null>(null);
  // While a programmatic smooth scroll is running, its own scroll events must not be mistaken for
  // the user moving away from the bottom — otherwise clicking the button instantly re-shows it.
  const programmaticUntilRef = useRef(0);
  // SMART_AUTOSCROLL: rAF-цикл плавного следования за хвостом (фаза размышления).
  const followRafRef = useRef<number | null>(null);
  // true, пока rAF-цикл сам двигает scrollTop вниз — такие события нельзя путать с уходом юзера.
  const autoFollowingRef = useRef(false);
  // true, когда у текущего хода уже начался ТЕКСТ ответа — после этого следование выключено.
  const answerStartedRef = useRef(false);

  // One epsilon for «мы всё ещё у хвоста»: осознанного движения вверх на 10px достаточно, чтобы
  // выключить автоследование, поэтому читающего выше пользователя больше никуда не тянет.
  const MANUAL_SCROLL_EPSILON_PX = 10;
  // Кнопка «вниз» скрыта, пока пользователь в пределах 80px от низа.
  const SCROLL_BUTTON_THRESHOLD_PX = 80;

  /** Instant scroll (no animation) — смена сессии, новый ход, resize/клавиатура. */
  const jumpToBottom = useCallback(() => {
    const el = scrollRef.current;
    if (!el) return;
    if (followRafRef.current !== null) {
      cancelAnimationFrame(followRafRef.current);
      followRafRef.current = null;
    }
    autoFollowingRef.current = false;
    el.scrollTop = el.scrollHeight;
  }, []);

  const handleScroll = useCallback(() => {
    const el = scrollRef.current;
    if (!el) return;
    const distance = el.scrollHeight - el.scrollTop - el.clientHeight;
    if (Date.now() < programmaticUntilRef.current) return;
    // Пока rAF-цикл сам ведёт scrollTop вниз — пин по расстоянию не пересчитываем.
    if (autoFollowingRef.current) {
      setShowScrollButton(distance > SCROLL_BUTTON_THRESHOLD_PX);
      return;
    }
    pinnedRef.current = distance <= MANUAL_SCROLL_EPSILON_PX;
    setShowScrollButton(distance > SCROLL_BUTTON_THRESHOLD_PX);
  }, []);

  // Clicking the button re-enables following and animates to the newest message.
  const scrollToBottom = useCallback(() => {
    const el = scrollRef.current;
    if (!el) return;
    if (followRafRef.current !== null) {
      cancelAnimationFrame(followRafRef.current);
      followRafRef.current = null;
    }
    autoFollowingRef.current = false;
    pinnedRef.current = true;
    setShowScrollButton(false);
    programmaticUntilRef.current = Date.now() + 800;
    el.scrollTo({ top: el.scrollHeight, behavior: prefersReducedMotion() ? 'auto' : 'smooth' });
  }, []);

  // SMART_AUTOSCROLL: плавное следование за хвостом (фаза размышления). Каждый кадр lerp-им
  // scrollTop к низу с отступом ~48px, поэтому экран мягко «течёт» вниз и не прилипает жёстко на
  // каждый токен. При prefers-reduced-motion — мгновенный снэп.
  const followBottom = useCallback(() => {
    const el = scrollRef.current;
    if (!el) return;
    if (prefersReducedMotion()) {
      el.scrollTop = el.scrollHeight;
      return;
    }
    if (followRafRef.current !== null) return;
    autoFollowingRef.current = true;
    const tick = () => {
      const node = scrollRef.current;
      if (!node || !pinnedRef.current) {
        followRafRef.current = null;
        autoFollowingRef.current = false;
        return;
      }
      const target = node.scrollHeight - node.clientHeight - 48;
      if (node.scrollTop >= target - 1) {
        followRafRef.current = null;
        autoFollowingRef.current = false;
        return;
      }
      node.scrollTop += (target - node.scrollTop) * 0.2;
      followRafRef.current = requestAnimationFrame(tick);
    };
    followRafRef.current = requestAnimationFrame(tick);
  }, []);

  // SMART_AUTOSCROLL: один раз при старте ответа мягко доскролливаем до низа (где начинается ответ)
  // и фиксируемся — дальше длинный ответ печатается ниже, не утягивая экран.
  const revealAnswerStart = useCallback(() => {
    const el = scrollRef.current;
    if (!el) return;
    if (followRafRef.current !== null) {
      cancelAnimationFrame(followRafRef.current);
      followRafRef.current = null;
    }
    autoFollowingRef.current = false;
    pinnedRef.current = false;
    programmaticUntilRef.current = Date.now() + 800;
    if (prefersReducedMotion()) el.scrollTop = el.scrollHeight;
    else el.scrollTo({ top: el.scrollHeight, behavior: 'smooth' });
  }, []);

  // Касание/тап/колесо вверх мгновенно гасят следование — не ждём события scroll.
  const stopUserFollow = useCallback(() => {
    if (followRafRef.current !== null) {
      cancelAnimationFrame(followRafRef.current);
      followRafRef.current = null;
    }
    autoFollowingRef.current = false;
    pinnedRef.current = false;
  }, []);

  // Snap to the bottom (no animation) when switching sessions, and start following again —
  // a new conversation should never open already scrolled away from its own tail.
  useEffect(() => {
    if (prevSessionIdRef.current !== sessionId) {
      prevSessionIdRef.current = sessionId;
      answerStartedRef.current = false;
      pinnedRef.current = true;
      setShowScrollButton(false);
      jumpToBottom();
    }
  }, [sessionId, jumpToBottom]);

  // FOLLOW_BOTTOM: единый ключ «в ленте что-то выросло», и ключ «появился новый ход». Разделены
  // намеренно: реакция на них разная (см. эффекты ниже).
  const turnKey = `${messageCount}|${lastMessage?.id ?? ''}`;
  const growthKey = [
    lastMessage?.content.length ?? 0,
    lastMessage?.thinking?.length ?? 0,
    lastMessage?.toolActions?.length ?? 0,
    lastMessage?.steps?.length ?? 0,
    lastMessage?.todos?.length ?? 0,
    lastMessage?.currentAction?.label ?? '',
    lastMessage?.status ?? '',
  ].join('|');
  const prevTurnKeyRef = useRef(turnKey);

  // A new turn is a deliberate step forward: jump to it and start following again, even if the user
  // had scrolled up in the history before typing.
  useEffect(() => {
    if (prevTurnKeyRef.current === turnKey) return;
    prevTurnKeyRef.current = turnKey;
    answerStartedRef.current = false;
    pinnedRef.current = true;
    setShowScrollButton(false);
    jumpToBottom();
  }, [turnKey, jumpToBottom]);

  // SMART_AUTOSCROLL (как в DeepSeek):
  //   фаза размышления/инструментов — экран плавно следует за хвостом;
  //   как только начался текст ответа — один раз показываем начало ответа и ФИКСИРУЕМСЯ:
  //   длинный ответ печатается ниже и не утягивает пользователя вниз.
  //   Прокрутил вверх/вниз (или коснулся) — следование сразу выключается (см. handleScroll/touch).
  useEffect(() => {
    const msg = lastMessage;
    if (!msg || msg.status !== 'streaming') return;
    const answerStarted = (msg.content?.length ?? 0) > 0;
    if (answerStarted) {
      if (!answerStartedRef.current) {
        answerStartedRef.current = true;
        // The first token must not steal the viewport after a manual scroll or selection.
        if (pinnedRef.current) revealAnswerStart();
      }
      // Ответ растёт ниже зафиксированного вида: кнопка «вниз» должна честно появляться.
      const el = scrollRef.current;
      if (el) {
        const distance = el.scrollHeight - el.scrollTop - el.clientHeight;
        setShowScrollButton(distance > SCROLL_BUTTON_THRESHOLD_PX);
      }
      return;
    }
    if (pinnedRef.current) followBottom();
  }, [growthKey, followBottom, revealAnswerStart]);

  // Keep the pin honest when the viewport or content box changes without a scroll event
  // (window resize, mobile keyboard opening, opening the sidebar).
  useEffect(() => {
    const el = scrollRef.current;
    if (!el || typeof ResizeObserver === 'undefined') return;
    const observer = new ResizeObserver(() => {
      if (pinnedRef.current) jumpToBottom();
    });
    observer.observe(el);
    return () => observer.disconnect();
  }, [jumpToBottom]);

  // DEVICE_APPROVAL_RESERVE: App добавляет ленте нижний отступ, пока над композером видна карточка
  // подтверждения, и сигналит об этом событием. Если пользователь смотрел хвост, догоняем низ в
  // том же кадре: иначе последнее сообщение осталось бы под карточкой до следующего роста ленты.
  // Прокрученную вверх историю не трогаем — отступ всего лишь даёт возможность доскроллить.
  useEffect(() => {
    const onReserveChange = () => {
      if (pinnedRef.current) jumpToBottom();
    };
    window.addEventListener('dsh:approval-reserve', onReserveChange);
    return () => window.removeEventListener('dsh:approval-reserve', onReserveChange);
  }, [jumpToBottom]);

  if ((loading || loadFailed) && (!session || session.messages.length === 0)) {
    return (
      <div className="feed feed--empty">
        <div className="hero">
          <p className="muted" role="status" aria-live="polite">
            {loadFailed ? t('sync.transcriptFailed') : t('sync.loadingChat')}
          </p>
          {loadFailed && onRetryLoad && (
            <button className="admin-btn" type="button" onClick={onRetryLoad}>
              {t('sync.retry')}
            </button>
          )}
        </div>
      </div>
    );
  }

  if (!session || session.messages.length === 0) {
    return (
      <div className="feed feed--empty">
        <div className="hero">
          <h1 className="hero__title">{t('chat.heroTitle', { name: nickname ?? t('chat.defaultName') })}</h1>
          <p className="hero__subtitle">{t('chat.heroSubtitle')}</p>
        </div>
      </div>
    );
  }

  // BUGFIX_LAST_USER_ACTIONS: добавлено 2026-09-22 — панель «изменить / отправить снова» имеет
  // смысл только у актуального запроса. Ищем индекс последнего сообщения пользователя: он
  // пересчитывается на каждый рендер, поэтому при новом сообщении панель у предыдущего гаснет
  // сразу, без перезагрузки.
  let lastUserIndex = -1;
  for (let i = session.messages.length - 1; i >= 0; i--) {
    if (session.messages[i].role === 'user') {
      lastUserIndex = i;
      break;
    }
  }

  return (
    // The wrapper is the positioning context for the scroll button: it must sit OUTSIDE the
    // scrollable `.feed`, otherwise the button would scroll away with the content.
    <div className="chat-feed-wrap">
      <div
        className="feed"
        ref={scrollRef}
        onScroll={handleScroll}
        onTouchStart={stopUserFollow}
        onPointerDown={(e) => {
          if (e.pointerType !== 'touch' && e.button !== 0) return;
          stopUserFollow();
        }}
        onWheel={(e) => {
          if (e.deltaY < 0) stopUserFollow();
        }}
      >
        {session.messages.map((m, index) => (
          <MessageBubble
            key={m.id}
            message={m}
            isMobile={isMobile}
            onRegenerate={onRegenerate}
            onEditMessage={onEditMessage}
            onBeginEdit={onBeginEdit}
            onBranchChange={onBranchChange}
            onVersionChange={onVersionChange}
            dimmed={Boolean(editingId && editingId !== m.id)}
            onCommandDecision={onCommandDecision}
            isLast={index === session.messages.length - 1}
            isLastUserMessage={index === lastUserIndex}
            onNewChat={onNewChat}
            onStopComputer={onStopComputer}
            onContinue={onContinue}
            onOpenFile={onOpenFile}
            chatId={session.id}
            // INTERLEAVED_STREAM: only the agent tabs build a chronological feed of their turn.
            agentTurn={(session.kind ?? 'chat') === 'projects'}
          />
        ))}
      </div>

      <ScrollToBottomButton visible={showScrollButton} onClick={scrollToBottom} />
    </div>
  );
}
