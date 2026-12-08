import { useCallback, useEffect, useRef, useState } from 'react';
import { prefersReducedMotion } from '../motion/motionConfig';

/**
 * SMOOTH_STREAM
 * Сетевые чанки приходят рывками. Буфер отдаёт уже пришедший текст равномерными порциями
 * на requestAnimationFrame, чтобы Markdown-хвост рос плавно, а не «вспрыгивал» за один кадр.
 *
 * Читает target через ref, поэтому каждый новый токен не пересоздаёт rAF-цикл.
 * Вне активного стрима (история, завершённый ответ) сразу отдаёт полный текст — без анимации.
 *
 * FRAME_IDLE: цикл живёт только пока ему есть что догонять. Раньше после завершения ответа
 * requestAnimationFrame переназначался на каждом кадре, и у каждого пузыря ассистента навсегда
 * оставался собственный бесконечный цикл. Теперь кадр планируется, только когда display ещё не
 * совпал с target; следующий — когда target снова вырос (эффект ниже).
 */
export function useSmoothStream(target: string, streaming: boolean): string {
  const [display, setDisplay] = useState(target);
  const targetRef = useRef(target);
  const displayRef = useRef(display);
  const streamingRef = useRef(streaming);
  // True, пока мы догоняем хвост только что закончившегося стрима. Историю (без стрима) показываем
  // сразу, а не «печатаем» заново.
  const wasStreamingRef = useRef(streaming);
  const frameRef = useRef<number | null>(null);

  targetRef.current = target;
  streamingRef.current = streaming;

  /** One frame of smoothing. Schedules the next frame only while the target is still ahead. */
  const tick = useCallback(() => {
    frameRef.current = null;
    const current = displayRef.current;
    const nextTarget = targetRef.current;

    // Reduced motion: никакой анимации — сразу полный текст.
    if (prefersReducedMotion()) {
      wasStreamingRef.current = false;
      if (current !== nextTarget) {
        displayRef.current = nextTarget;
        setDisplay(nextTarget);
      }
      return;
    }

    if (!streamingRef.current) {
      // Только что закончившийся стрим: дописываем последний хвост плавно, но только если target
      // действительно продолжает показанное (а не заменяет его — версия/ветка/регенерация).
      if (wasStreamingRef.current && current.length < nextTarget.length && nextTarget.startsWith(current)) {
        const remaining = nextTarget.length - current.length;
        const step = Math.min(48, Math.max(8, Math.ceil(remaining / 4)));
        const next = nextTarget.slice(0, current.length + step);
        displayRef.current = next;
        setDisplay(next);
        frameRef.current = requestAnimationFrame(tick);
        return;
      }
      wasStreamingRef.current = false;
      if (current !== nextTarget) {
        displayRef.current = nextTarget;
        setDisplay(nextTarget);
      }
      // Догнали — больше кадров не нужно.
      return;
    }

    // Контент отредактировали/перегенерировали — не догоняем старый хвост.
    if (nextTarget.length < current.length || !nextTarget.startsWith(current)) {
      displayRef.current = nextTarget;
      setDisplay(nextTarget);
    } else if (current.length < nextTarget.length) {
      const remaining = nextTarget.length - current.length;
      // STREAM_FLICKER_FIX: пропорциональное догоняние вместо жёсткого потолка в 16 символов.
      // Шаг растёт вместе с отставанием (~1/8 хвоста за кадр), поэтому быстрые модели (Flash)
      // не копят секундное отставание, которое потом выливалось скачком, а малый хвост
      // дописывается спокойно — 2 символа за кадр. Отставание держится в пределах ~8 кадров.
      const step = Math.min(64, Math.max(2, Math.ceil(remaining / 8)));
      const next = nextTarget.slice(0, current.length + step);
      displayRef.current = next;
      setDisplay(next);
    }

    // Ещё не догнали — продолжим в следующем кадре. Если догнали, цикл завершается: следующий
    // запустит эффект на изменении target/streaming.
    if (displayRef.current !== nextTarget) {
      frameRef.current = requestAnimationFrame(tick);
    }
  }, []);

  // Кадр нужен только на входе в стрим, на новом чанке и на закрытии стрима (догнать хвост).
  useEffect(() => {
    if (prefersReducedMotion()) {
      wasStreamingRef.current = false;
      if (displayRef.current !== target) {
        displayRef.current = target;
        setDisplay(target);
      }
      return;
    }

    if (streaming) {
      wasStreamingRef.current = true;
    } else if (!wasStreamingRef.current) {
      // История / завершённый ответ без активного стрима: показываем сразу, без анимации.
      if (displayRef.current !== target) {
        displayRef.current = target;
        setDisplay(target);
      }
      return;
    }

    if (frameRef.current === null) frameRef.current = requestAnimationFrame(tick);
  }, [target, streaming, tick]);

  // Размонтирование пузыря обязано снять запланированный кадр — иначе цикл продолжит жить.
  useEffect(
    () => () => {
      if (frameRef.current !== null) {
        cancelAnimationFrame(frameRef.current);
        frameRef.current = null;
      }
    },
    [],
  );

  return display;
}
