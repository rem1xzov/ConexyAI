import { useCallback, useEffect, useRef, useState } from 'react';
import { prefersReducedMotion } from '../motion/motionConfig';

/**
 * SMOOTH_STREAM
 * Сетевые чанки приходят рывками. Буфер отдаёт уже пришедший текст равномерными порциями
 * на requestAnimationFrame, чтобы текст рос плавно, а не «вспрыгивал» за один кадр.
 *
 * Скорость задана во ВРЕМЕНИ (символов в секунду), а не «символов за кадр»: дельта между кадрами
 * накапливается в дробном счётчике, поэтому текст печатается ровно и непрерывно на любой частоте
 * кадров (60/90/120 Гц). На большом отставании включается плавный догон с потолком — быстрая
 * модель не копит секундный хвост, а медленная не «дёргается».
 *
 * Читает target через ref, поэтому каждый новый токен не пересоздаёт rAF-цикл.
 * Вне активного стрима (история, завершённый ответ) сразу отдаёт полный текст — без анимации.
 */

// Базовая скорость «печати» (символов/сек) — спокойно и непрерывно.
const BASE_CPS = 110;
// Потолок догона при большом отставании (быстрая модель не должна копить хвост).
const MAX_CPS = 1200;
// Отставание, при котором скорость догона выходит на потолок.
const BACKLOG_CHARS = 420;
// Один кадр не «проглатывает» паузу (скрытая вкладка/GC): дельта режется.
const MAX_FRAME_MS = 100;

export function useSmoothStream(target: string, streaming: boolean, pausePaint?: () => boolean): string {
  const [display, setDisplay] = useState(target);
  const targetRef = useRef(target);
  const pausePaintRef = useRef(pausePaint);
  pausePaintRef.current = pausePaint;
  const displayRef = useRef(display);
  const streamingRef = useRef(streaming);
  // True, пока мы догоняем хвост только что закончившегося стрима. Историю (без стрима) показываем
  // сразу, а не «печатаем» заново.
  const wasStreamingRef = useRef(streaming);
  const frameRef = useRef<number | null>(null);
  const pausedTimer = useRef<number | null>(null);
  // Дробный накопитель: сюда складывается «сколько символов натекло» за кадры, целая часть — шаг.
  const carryRef = useRef(0);
  // Метка времени прошлого кадра для дельты. 0 = «кадр только что запланирован».
  const lastTimeRef = useRef(0);

  targetRef.current = target;
  streamingRef.current = streaming;

  /** One frame of smoothing. Schedules the next frame only while the target is still ahead. */
  const tick = useCallback(() => {
    frameRef.current = null;
    const current = displayRef.current;
    const nextTarget = targetRef.current;
    // A held text selection must not have its DOM nodes replaced by an already-buffered suffix.
    if (pausePaintRef.current?.()) {
      lastTimeRef.current = 0;
      if (current !== nextTarget && pausedTimer.current === null) {
        pausedTimer.current = window.setTimeout(() => {
          pausedTimer.current = null;
          if (frameRef.current === null) frameRef.current = requestAnimationFrame(tick);
        }, 120);
      }
      return;
    }

    // Reduced motion: никакой анимации — сразу полный текст.
    if (prefersReducedMotion()) {
      wasStreamingRef.current = false;
      carryRef.current = 0;
      if (current !== nextTarget) {
        displayRef.current = nextTarget;
        setDisplay(nextTarget);
      }
      return;
    }

    const now = performance.now();
    const elapsed = lastTimeRef.current > 0 ? Math.min(now - lastTimeRef.current, MAX_FRAME_MS) : 0;
    lastTimeRef.current = now;

    // Сколько символов вывести в этом кадре: время × скорость, с потолком на догоне.
    const advance = (remaining: number): number => {
      if (remaining <= 0) return 0;
      const rate = BASE_CPS + (MAX_CPS - BASE_CPS) * Math.min(1, remaining / BACKLOG_CHARS);
      carryRef.current += (elapsed / 1000) * rate;
      let step = Math.floor(carryRef.current);
      if (step > remaining) step = remaining;
      carryRef.current -= step;
      return step;
    };

    if (!streamingRef.current) {
      // Только что закончившийся стрим: дописываем последний хвост плавно, но только если target
      // действительно продолжает показанное (а не заменяет его — версия/ветка/регенерация).
      if (wasStreamingRef.current && current.length < nextTarget.length && nextTarget.startsWith(current)) {
        const step = advance(nextTarget.length - current.length);
        if (step > 0) {
          displayRef.current = nextTarget.slice(0, current.length + step);
          setDisplay(displayRef.current);
        }
        if (displayRef.current !== nextTarget) {
          frameRef.current = requestAnimationFrame(tick);
        } else {
          wasStreamingRef.current = false;
          carryRef.current = 0;
        }
        return;
      }
      wasStreamingRef.current = false;
      carryRef.current = 0;
      if (current !== nextTarget) {
        displayRef.current = nextTarget;
        setDisplay(nextTarget);
      }
      return;
    }

    // Контент отредактировали/перегенерировали — не догоняем старый хвост.
    if (nextTarget.length < current.length || !nextTarget.startsWith(current)) {
      carryRef.current = 0;
      displayRef.current = nextTarget;
      setDisplay(nextTarget);
    } else if (current.length < nextTarget.length) {
      const step = advance(nextTarget.length - current.length);
      if (step > 0) {
        displayRef.current = nextTarget.slice(0, current.length + step);
        setDisplay(displayRef.current);
      }
    }

    // Ещё не догнали — продолжим в следующем кадре. Если догнали, цикл завершается: следующий
    // запустит эффект на изменении target/streaming.
    if (displayRef.current !== nextTarget) {
      frameRef.current = requestAnimationFrame(tick);
    }
  }, []);

  // Кадр нужен только на входе в стрим, на новом чанке и на закрытии стрима (догнать хвост).
  useEffect(() => {
    if (prefersReducedMotion() && !pausePaintRef.current?.()) {
      wasStreamingRef.current = false;
      carryRef.current = 0;
      if (displayRef.current !== target) {
        displayRef.current = target;
        setDisplay(target);
      }
      return;
    }

    if (streaming) {
      wasStreamingRef.current = true;
    } else if (!wasStreamingRef.current && !pausePaintRef.current?.()) {
      // История / завершённый ответ без активного стрима: показываем сразу, без анимации.
      if (displayRef.current !== target) {
        displayRef.current = target;
        setDisplay(target);
      }
      return;
    }

    if (frameRef.current === null && pausedTimer.current === null) {
      // Первый кадр после простоя: обнуляем метку и накопитель, чтобы пауза между чанками не
      // вылилась в скачок. Первый кадр фиксирует момент, символы текут со следующего.
      lastTimeRef.current = 0;
      carryRef.current = 0;
      frameRef.current = requestAnimationFrame(tick);
    }
  }, [target, streaming, tick]);

  // Размонтирование пузыря обязано снять запланированный кадр — иначе цикл продолжит жить.
  useEffect(
    () => () => {
      if (pausedTimer.current !== null) window.clearTimeout(pausedTimer.current);
      pausedTimer.current = null;
      if (frameRef.current !== null) {
        cancelAnimationFrame(frameRef.current);
        frameRef.current = null;
      }
    },
    [],
  );

  return display;
}
