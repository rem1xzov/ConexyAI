import { memo, useEffect, useRef, useState } from 'react';
import { useTranslation } from 'react-i18next';
import type { TFunction } from 'i18next';
import { useSmoothStream } from '../hooks/useSmoothStream';
import { ChevronDownIcon, LightbulbIcon, SearchIcon } from './Icons';
import { Spinner } from './motion/Spinner';
import { TextShimmer } from './motion/TextShimmer';
// I18N_L2: единицы времени берём из общего локализованного помощника, а не пишем «сек» в коде —
// иначе в английском интерфейсе таймер размышлений оставался русским.
import { formatDuration } from './StepDuration';

/**
 * OPENCODE_MOTION: переписано 2026-12-07 — размышление как строка ленты opencode (ThoughtRow):
 *  - во время работы — точечный радар + мерцающий глагол «Размышление» и живой таймер;
 *  - после завершения — статичная строка «Размышлял N с» с приглушённой иконкой;
 *  - тело раскрыто кликом: приглушённый текст размышления, без телесуфлёра-маски и без аккордеона.
 * Прежний «мобильный DeepSeek» (окно с маской и автоскроллом) убран: в opencode живой текст
 * просто течёт в раскрытой строке, а свёрнутая строка не занимает места.
 */
export interface ThinkingSearchInfo {
  count: number;
  hosts: string[];
  onClick?: () => void;
}

interface ThinkingStepProps {
  /** Reasoning text shown when expanded. */
  text: string;
  /** True while the model is still thinking in this step. */
  running: boolean;
  /** When thinking started (for the in-header timer). */
  startedAt?: number;
  /** Final duration for a finished block, if the source already knows it. */
  durationMs?: number;
  /** Optional web-search step rendered inside the reasoning flow. */
  search?: ThinkingSearchInfo;
}

function formatThinkingDuration(ms: number, t: TFunction): string {
  // Минимум 1с — как было у прежней локальной версии: «0с» у только что открытого блока выглядит сбоем.
  return formatDuration(Math.max(1, Math.round(ms / 1000)), t);
}

export const ThinkingStep = memo(function ThinkingStep({
  text,
  running,
  startedAt,
  durationMs,
  search,
}: ThinkingStepProps) {
  const { t } = useTranslation();
  // STREAM_FLICKER_FIX: reasoning-чанки приходят сетевыми пачками. Сглаживаем их в равномерный
  // посимвольный поток, как и текст ответа, — иначе «Размышление» растёт рывками и дёргает ленту.
  const smoothText = useSmoothStream(text, running);
  // null — автоматический режим: во время генерации открыто, после — свёрнуто.
  const [manual, setManual] = useState<boolean | null>(null);
  const [elapsed, setElapsed] = useState(() =>
    startedAt ? Math.max(0, Date.now() - startedAt) : 0,
  );
  const streamRef = useRef<HTMLDivElement>(null);
  const finalRef = useRef(durationMs ?? 0);

  // Сброс ручного выбора на смене фазы: завершение всегда сворачивает блок.
  useEffect(() => {
    setManual(null);
  }, [running]);

  // Живой таймер в заголовке.
  useEffect(() => {
    if (!running) {
      if (startedAt && !durationMs) finalRef.current = Math.max(finalRef.current, elapsed);
      return;
    }
    const from = startedAt ?? Date.now();
    const tick = () => setElapsed(Math.max(0, Date.now() - from));
    tick();
    const timer = window.setInterval(tick, 500);
    return () => window.clearInterval(timer);
    // eslint-disable-next-line react-hooks/exhaustive-deps
  }, [running, startedAt]);

  // Автоскролл живого текста к последним пришедшим токенам.
  useEffect(() => {
    if (!running || manual === true) return;
    const el = streamRef.current;
    if (!el) return;
    el.scrollTop = el.scrollHeight;
  }, [smoothText, running, manual]);

  const bodyVisible = manual ?? running;
  const finalMs = durationMs ?? finalRef.current ?? elapsed;
  const shownMs = running ? elapsed : finalMs;

  function toggle() {
    setManual(bodyVisible ? false : true);
  }

  return (
    <div className="oc-thought">
      <button
        type="button"
        className="oc-thought__head"
        onClick={toggle}
        aria-expanded={bodyVisible}
      >
        <span className="oc-thought__icon" aria-hidden="true">
          {running ? <Spinner width={14} /> : <LightbulbIcon size={14} />}
        </span>
        <span className="oc-thought__verb">
          {running ? (
            <TextShimmer text={t('timeline.reasoningActive')} active />
          ) : (
            t('timeline.reasonedFor', { duration: formatThinkingDuration(shownMs, t) })
          )}
        </span>
        {running && <span className="oc-thought__elapsed">{formatThinkingDuration(shownMs, t)}</span>}
        <ChevronDownIcon
          size={14}
          className={`oc-thought__chevron ${bodyVisible ? 'oc-thought__chevron--open' : ''}`}
        />
      </button>

      {bodyVisible && smoothText.trim() && (
        <div
          ref={streamRef}
          className={`oc-thought__body${running && manual !== true ? ' oc-thought__body--stream' : ''}`}
        >
          {smoothText}
        </div>
      )}
      {bodyVisible && search && search.count > 0 && (
        <button
          type="button"
          className="oc-thought__search"
          onClick={search.onClick}
          disabled={!search.onClick}
        >
          <SearchIcon size={14} />
          <span>{t('timeline.webPages', { count: search.count })}</span>
        </button>
      )}
    </div>
  );
});