import { memo, useEffect, useState, type CSSProperties } from 'react';
import './motion.css';

// OPENCODE_MOTION: порт TextShimmer из opencode (packages/ui/src/typography/text-shimmer, MIT).
// Световое окно проходит по символам строки: базовый слой в слабом цвете, поверх — тот же текст
// в ярком цвете, видимый только через мягкую маску-окно. Окно и текст внутри едут в противоположные
// стороны на одинаковую величину, поэтому сам текст стоит на месте, а движется только окно —
// всё на transform'ах композитора, без перекраски текста каждый кадр.
const SWAP_MS = 220;

function useReducedMotion(): boolean {
  const [reduce, setReduce] = useState(
    () => typeof window !== 'undefined' && window.matchMedia('(prefers-reduced-motion: reduce)').matches,
  );
  useEffect(() => {
    const mq = window.matchMedia('(prefers-reduced-motion: reduce)');
    const onChange = () => setReduce(mq.matches);
    mq.addEventListener('change', onChange);
    return () => mq.removeEventListener('change', onChange);
  }, []);
  return reduce;
}

export interface TextShimmerProps {
  text: string;
  active?: boolean;
  /** Сдвиг фазы волны в символах — чтобы префикс и хвост одной строки мерцали синхронно. */
  offset?: number;
  className?: string;
}

export const TextShimmer = memo(function TextShimmer({
  text,
  active = true,
  offset = 0,
  className,
}: TextShimmerProps) {
  const reduce = useReducedMotion();
  // shown управляет кроссфейдом слоёв, run — самой волной: при выключении волна доживает
  // свои 220ms затухания, а не обрывается на полуслове.
  const [shown, setShown] = useState(active);
  const [run, setRun] = useState(active && !reduce);

  useEffect(() => {
    if (active) {
      setShown(true);
      setRun(!reduce);
      return;
    }
    setShown(false);
    const timer = window.setTimeout(() => setRun(false), SWAP_MS);
    return () => window.clearTimeout(timer);
  }, [active, reduce]);

  return (
    <span
      data-component="text-shimmer"
      data-active={shown ? 'true' : 'false'}
      className={className}
      aria-label={text}
      style={{ '--text-shimmer-index': offset } as CSSProperties}
    >
      <span data-slot="text-shimmer-char">
        <span data-slot="text-shimmer-char-base" aria-hidden="true">
          {text}
        </span>
        <span data-slot="text-shimmer-char-shimmer" data-run={run ? 'true' : 'false'} aria-hidden="true">
          {text}
          <span data-slot="text-shimmer-sweep">
            <span data-slot="text-shimmer-sweep-text">{text}</span>
          </span>
        </span>
      </span>
    </span>
  );
});