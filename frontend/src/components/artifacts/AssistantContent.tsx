import { memo, useEffect, useMemo, useRef } from 'react';
import { splitArtifacts } from '../../utils/artifacts';
import { closeStreamingInline } from '../../utils/streamText';
import { useSmoothStream } from '../../hooks/useSmoothStream';
import { Markdown } from '../Markdown';
import { ArtifactCard } from './ArtifactCard';
import { getArtifactState, openArtifact, registerMessageArtifacts, unregisterMessage } from './store';

interface AssistantContentProps {
  messageId: string;
  createdAt: number;
  content: string;
  streaming: boolean;
  /** ISLAND_ARTIFACT_OPEN: подменяет «Открыть» у карточки (в островке нет боковой панели). */
  onOpenArtifact?: (identifier: string, entryKey: string) => void;
}

/** Artifacts already auto-opened in this tab, so a finished one never pops the panel again. */
const autoOpened = new Set<string>();

function isWideScreen(): boolean {
  return typeof window.matchMedia === 'function' && window.matchMedia('(min-width: 1024px)').matches;
}

/**
 * ARTIFACTS: добавлено 2026-09-24 — текст ответа ассистента: Markdown между тегами
 * <conexy_artifact> и карточки артефактов на месте самих тегов.
 *
 * STREAM_RENDER_WHOLE: во время стрима через Markdown рендерится ВЕСЬ сглаженный текст, а не
 * «разобранный префикс + plain-хвост». Раньше хвост (последняя недописанная строка) выводился
 * открытым текстом ПОСЛЕ разметки — и буквы из незакрытого блока кода «вытекали» наружу (`d;`, `};`
 * вне ```). Теперь незавершённые инлайн-токены закрываются (closeStreamingInline), поэтому блок кода,
 * список и таблица остаются целыми, пока текст растёт. Плавность даёт useSmoothStream (равномерный
 * посимвольный поток), а не пошаговый ре-парсинг раз в 180 мс.
 */
export const AssistantContent = memo(function AssistantContent({
  messageId,
  createdAt,
  content,
  streaming,
  onOpenArtifact,
}: AssistantContentProps) {
  // SMOOTH_STREAM: сетевые чанки сглаживаются в равномерный поток на rAF.
  const smoothContent = useSmoothStream(content, streaming);

  const segments = useMemo(() => {
    const parts = splitArtifacts(smoothContent, streaming);
    if (!streaming) return parts;
    // Закрываем незавершённые ** / ` / ~~ / ``` только в markdown-частях; содержимое артефактов
    // не трогаем, чтобы код внутри них не искажался.
    return parts.map((segment) =>
      segment.kind === 'markdown' ? { ...segment, text: closeStreamingInline(segment.text) } : segment,
    );
  }, [smoothContent, streaming]);

  const artifacts = useMemo(
    () => segments.flatMap((s) => (s.kind === 'artifact' && !s.artifact.pendingTag ? [s.artifact] : [])),
    [segments],
  );

  useEffect(() => {
    // STREAM_ABORT: передаём факт стрима, чтобы стор и панель отличали «создаю» от «оборвано».
    registerMessageArtifacts(messageId, createdAt, artifacts, streaming);
  }, [messageId, createdAt, artifacts, streaming]);

  useEffect(() => () => unregisterMessage(messageId), [messageId]);

  // Like Claude: an artifact that starts arriving in the live answer opens the panel by itself
  // (desktop only — on a phone the panel is full screen and would hide the chat). A panel the user
  // opened on something else is left alone. Only text that actually grows on screen counts as
  // "arriving": a message restored in the streaming state after a reload must not pop it open.
  const initialContent = useRef(content);
  useEffect(() => {
    if (!streaming || content === initialContent.current || !isWideScreen()) return;
    const live = artifacts.findIndex((a) => !a.complete);
    if (live < 0) return;
    const key = `${messageId}:${live}`;
    if (autoOpened.has(key)) return;
    autoOpened.add(key);
    const open = getArtifactState().open;
    if (open && !open.auto) return;
    openArtifact(artifacts[live].identifier, null, { auto: true });
  }, [streaming, content, artifacts, messageId]);

  return (
    <>
      {segments.map((segment, i) =>
        segment.kind === 'markdown' ? (
          <Markdown key={`md-${i}`} text={segment.text} />
        ) : (
          <ArtifactCard
            key={`artifact-${segment.index}`}
            artifact={segment.artifact}
            entryKey={`${messageId}:${segment.index}`}
            interrupted={!streaming && !segment.artifact.complete}
            onOpen={onOpenArtifact}
          />
        ),
      )}
    </>
  );
});
