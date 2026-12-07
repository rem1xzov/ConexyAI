import { memo, type CSSProperties } from 'react';
import './spinner-frames.css';
import './motion.css';

// OPENCODE_MOTION: порт «Soft Radar» из opencode (packages/ui/src/components/spinner.tsx, MIT).
// Вся AI-активность крутит один и тот же спиннер: сетка 5×5 точек, голова обходит кольца по часовой
// стрелке и оставляет затухающий след, центр горит ровно. Кадры запечены в APNG и красятся через
// CSS-маску ОДНИМ элементом: ни одной CSS-анимации на точку, все спиннеры в фазе без скрипта,
// main thread не перестиливает ничего на каждом кадре (у opencode per-dot вариант ронял меню
// фоновой активности ниже 1 FPS при 20 субагентах).
export interface SpinnerProps {
  /** Размер в px, как width/height у SVG; классы могут переопределить через CSS. */
  width?: number;
  className?: string;
}

export const Spinner = memo(function Spinner({ width = 16, className }: SpinnerProps) {
  return (
    <span
      data-component="spinner"
      data-slot="spinner-dots"
      className={className}
      aria-hidden="true"
      style={{ '--spinner-width': `${width}px` } as CSSProperties}
    />
  );
});