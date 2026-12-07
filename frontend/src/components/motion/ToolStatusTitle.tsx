import { memo, useLayoutEffect, useRef, useState, type CSSProperties } from 'react';
import { TextShimmer } from './TextShimmer';
import './motion.css';

// OPENCODE_MOTION: порт ToolStatusTitle из opencode (packages/session-ui/src/components, MIT).
// Заголовок действия живёт в двух слоях: «Читаю …» (мерцает) и «Прочитал …» (статичный). При смене
// состояния слои кроссфейдятся с микро-блюром и сдвигом на 0.03em, а ширина контейнера пружинит
// к новой длине (480ms, cubic-bezier(0.22, 1, 0.36, 1)) — строка не прыгает и не обрезается.
// Общий префикс двух формулировок («Поиск: ») остаётся неподвижным: меняется только хвост.
const SPRING_MS = 480;

function commonPrefix(a: string, b: string): number {
  const x = Array.from(a);
  const y = Array.from(b);
  let i = 0;
  while (i < x.length && i < y.length && x[i] === y[i]) i++;
  return i;
}

function measuredWidth(el: HTMLSpanElement | null): string | undefined {
  if (!el?.isConnected) return undefined;
  const width = Math.ceil(el.getBoundingClientRect().width);
  return width > 0 ? `${width}px` : undefined;
}

export interface ToolStatusTitleProps {
  active: boolean;
  activeText: string;
  doneText: string;
  className?: string;
}

export const ToolStatusTitle = memo(function ToolStatusTitle({
  active,
  activeText,
  doneText,
  className,
}: ToolStatusTitleProps) {
  const prefixLen = commonPrefix(activeText, doneText);
  const suffix = prefixLen >= 2 && prefixLen < Array.from(activeText).length && prefixLen < Array.from(doneText).length;
  const prefix = suffix ? Array.from(activeText).slice(0, prefixLen).join('') : '';
  const activeTail = suffix ? Array.from(activeText).slice(prefixLen).join('') : activeText;
  const doneTail = suffix ? Array.from(doneText).slice(prefixLen).join('') : doneText;

  const activeRef = useRef<HTMLSpanElement>(null);
  const doneRef = useRef<HTMLSpanElement>(null);
  const [width, setWidth] = useState<string | undefined>(undefined);
  const [animating, setAnimating] = useState(false);

  useLayoutEffect(() => {
    const target = active ? activeRef.current : doneRef.current;
    const next = measuredWidth(target);
    if (next === undefined) return;
    setWidth((prev) => {
      if (prev === undefined) return next; // первый монтаж: без пружины
      if (prev !== next) setAnimating(true);
      return next;
    });
  }, [active, activeTail, doneTail]);

  useLayoutEffect(() => {
    if (!animating) return;
    const timer = window.setTimeout(() => setAnimating(false), SPRING_MS);
    return () => window.clearTimeout(timer);
  }, [animating, width]);

  const tailStyle: CSSProperties = { width };

  return (
    <span
      data-component="tool-status-title"
      data-active={active ? 'true' : 'false'}
      data-ready={animating ? 'true' : 'false'}
      className={className}
      aria-label={active ? activeText : doneText}
    >
      {suffix ? (
        <span data-slot="tool-status-suffix">
          <span data-slot="tool-status-prefix">
            <TextShimmer text={prefix} active={active} offset={0} />
          </span>
          <span data-slot="tool-status-tail" style={tailStyle}>
            <span data-slot="tool-status-active" ref={activeRef}>
              <TextShimmer text={activeTail} active={active} offset={prefixLen} />
            </span>
            <span data-slot="tool-status-done" ref={doneRef}>
              <TextShimmer text={doneTail} active={false} offset={prefixLen} />
            </span>
          </span>
        </span>
      ) : (
        <span data-slot="tool-status-swap" style={tailStyle}>
          <span data-slot="tool-status-active" ref={activeRef}>
            <TextShimmer text={activeTail} active={active} offset={0} />
          </span>
          <span data-slot="tool-status-done" ref={doneRef}>
            <TextShimmer text={doneTail} active={false} offset={0} />
          </span>
        </span>
      )}
    </span>
  );
});