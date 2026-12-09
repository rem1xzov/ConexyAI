// ISLAND: добавлено 2026-12-08 — динамический островок вместо круглого пузырька (FLOAT_BUBBLE).
// Визуальный язык и поведение скопированы с exuupery/island: активная вкладка — пилюля с иконкой и
// подписью, остальные — только иконки; плитки «иконка + текст»; строки «иконка-квадрат + две строки»;
// подсказки — одна микро-строка внизу; карточки событий с тонкой линией жизни. Никаких эмодзи и
// никаких «нейрослопных» зелёных кружков-индикаторов.
// ISLAND_CUSTOM: кастомизация как в референсе — тема, любой акцентный цвет, прозрачность свёрнутого
// и раскрытого острова отдельно, размер 80–200%.
// ISLAND_STUDIO: «Мастерская» — вайб-кодинг island-виджетов (как GenAI Apps на заднем экране
// Xiaomi 18 Pro Max): юзер описывает виджет словами, ConexyAI генерирует спеку, виджет живёт в
// пилюле и своей вкладке; спеку можно править руками (JSON) и переделывать промптом. Экшены
// виджетов ходят в команды острова и в агента ConexyAI. Контракт onGenerateWidget позволяет
// приложению заменить локальный генератор настоящим вызовом модели.
// Функционал старого пузырька перенесён целиком: клик открывает Conexy и гасит значки, перетаскивание
// ТОЛЬКО за свёрнутую пилюлю, брошенные файлы → полка, янтарный значок подтверждения, показ при
// активном демоне, «Открыть/Закрыть Conexy» в настройках.
import { useCallback, useEffect, useMemo, useRef, useState, type ReactNode } from 'react';
import { AssistantContent } from '../artifacts/AssistantContent';
import { ThinkingStep } from '../ThinkingStep';
import { StatusLane } from '../motion/StatusLane';
import './island.css';

export type IslandPhase = 'idle' | 'thinking' | 'working' | 'answering' | 'approval' | 'done' | 'error';

export interface IslandCard {
  id: number;
  kind: 'approval' | 'done' | 'files' | 'info' | 'error';
  title: string;
  body?: string;
}

export interface ShelfFile {
  id: string;
  name: string;
  size: number;
  at: number;
}

export interface IslandMessage {
  id: number | string;
  role: 'user' | 'agent';
  text: string;
  /** Reasoning-текст: рисуется тем же ThinkingStep, что и в визуальном десктопе. */
  thinking?: string;
  /** Ответ ещё стримится: AssistantContent сглаживает его как в основном приложении. */
  streaming?: boolean;
  createdAt?: number;
}

export interface IslandChatInfo {
  id: string;
  title: string;
  at: number;
  preview?: string;
  active?: boolean;
}

export interface IslandClip {
  id: number;
  text: string;
  at: number;
}

/* ── Виджеты Мастерской: декларативная спека, безопасная для рендера и для AI-генерации. ── */
export type WidgetAction =
  | { kind: 'command'; command: string }
  | { kind: 'agent'; prompt: string }
  | { kind: 'url'; url: string }
  | { kind: 'toast'; text: string }
  | { kind: 'set'; path: string; value: string | number };

export interface WidgetSpec {
  id: string;
  name: string;
  icon: string;
  accent?: string;
  enabled?: boolean;
  /** Что видно в свёрнутой пилюле, когда агент свободен. */
  pill?: { text?: string; value?: string; progress?: number; timer?: number };
  rows?: { icon?: string; title: string; sub?: string; action?: WidgetAction }[];
  tiles?: { icon?: string; label: string; action?: WidgetAction }[];
  progress?: { label: string; value: number };
  input?: { placeholder: string; action: WidgetAction };
  note?: string;
  /** Промпт, из которого виджет создан — для «переделай». */
  source?: string;
}

export interface ConexyIslandProps {
  daemon: boolean;
  phase: IslandPhase;
  label?: string;
  model?: string;
  turnStartedAt?: number;
  approvals?: number;
  attention?: boolean;
  clientFocused?: boolean;
  card?: IslandCard | null;
  onCardDecision?: (id: number, allow: boolean) => void;
  onCardClose?: (id: number) => void;
  messages?: IslandMessage[];
  streaming?: string;
  onSend?: (text: string, model?: IslandModel) => void;
  files?: ShelfFile[];
  onRemoveFile?: (id: string) => void;
  onSendFiles?: () => void;
  clips?: IslandClip[];
  onCopyClip?: (id: number) => void;
  onOpenChat?: () => void;
  onNewChat?: () => void;
  onStop?: () => void;
  onQuit?: () => void;
  onDaemonChange?: (on: boolean) => void;
  onAck?: () => void;
  onFilesDropped?: (files: File[]) => void;
  /** Настоящий ConexyAI: приложение генерирует виджеты моделью, а не локальным генератором. */
  onGenerateWidget?: (prompt: string, current?: WidgetSpec, model?: IslandModel) => Promise<WidgetSpec>;
  /** Экшен виджета, который приложение хочет обработать само (например, свой сценарий). */
  onWidgetAction?: (widget: WidgetSpec, action: WidgetAction, value?: string) => boolean | void;
  /** ISLAND_LIMITS: в острове работают только Coder/Cowork; переключаются в настройках. */
  islandModel?: IslandModel;
  onIslandModelChange?: (model: IslandModel) => void;
  /** Квота аккаунта: остров списывает её как обычный вайб-кодинг в десктопе/вебе. */
  quota?: { used: number; limit: number };
  /** Приложение списывает квоту аккаунта за AI-операцию острова (генерация, ход агента). */
  onQuotaUse?: (units: number) => void;
  /** ISLAND_CHATS: история чатов острова — те же сессии, что в основном приложении. */
  chats?: IslandChatInfo[];
  /** Открыть чат внутри островка. */
  onOpenChatInIsland?: (id: string) => void;
  /** Открыть чат в основном приложении (сохранённая сессия). */
  onOpenChatInApp?: (id: string) => void;
  /** Живая подпись действия последнего хода — полоса статуса как в десктопе. */
  actionLabel?: string | null;
  /** ISLAND_WINDOW: островок живёт в отдельном окне-компаньоне демона (поверх всех приложений). */
  standalone?: boolean;
}

export type IslandModel = 'coder' | 'cowork';

type BuiltinTab = 'home' | 'chat' | 'chats' | 'shelf' | 'clips' | 'studio' | 'settings';

function Icon({ d, size = 16 }: { d: string; size?: number }) {
  return (
    <svg width={size} height={size} viewBox="0 0 24 24" fill="none"
      stroke="currentColor" strokeWidth={1.7} strokeLinecap="round" strokeLinejoin="round" aria-hidden="true">
      <path d={d} />
    </svg>
  );
}

const IC: Record<string, string> = {
  home: 'M3 10.5 12 3l9 7.5M5 9.5V21h5v-6h4v6h5V9.5',
  chat: 'M21 12a8 8 0 0 1-8 8H4l2.2-3.3A8 8 0 1 1 21 12Z',
  shelf: 'M3 13h4l2 3h6l2-3h4M5 6h14l2 7v6H3v-6l2-7Z',
  clips: 'M9 3h6v4H9zM9 5H6v16h12V5h-3M9 12h6M9 16h6',
  sliders: 'M4 7h10M18 7h2M4 17h4M12 17h8M14 4v6M8 14v6',
  cmd: 'M4 5h16v14H4zM7 9l3 3-3 3M12 15h5',
  collapse: 'M6 14l6-6 6 6',
  plus: 'M12 5v14M5 12h14',
  stop: 'M7 7h10v10H7z',
  send: 'M4 12l16-8-6 16-2.5-6.5L4 12Z',
  search: 'M11 4a7 7 0 1 1 0 14 7 7 0 0 1 0-14ZM20 20l-4-4',
  x: 'M6 6l12 12M18 6L6 18',
  check: 'M5 13l4 4L19 7',
  alert: 'M12 4l9 16H3l9-16ZM12 10v4M12 17.5v.5',
  file: 'M6 3h8l4 4v14H6zM14 3v4h4',
  copy: 'M9 9h11v11H9zM5 15H4V4h11v1',
  info: 'M12 3a9 9 0 1 1 0 18 9 9 0 0 1 0-18ZM12 11v5M12 8v.5',
  trash: 'M4 7h16M9 7V4h6v3M6 7l1 14h10l1-14M10 11v6M14 11v6',
  wand: 'M15 4V2M15 10V8M11.5 6.5h-2M20.5 6.5h-2M17.8 3.7l1.4-1.4M17.8 9.3l1.4 1.4M12.2 3.7l-1.4-1.4M3 21l9-9M12.2 9.3l-1.4 1.4',
  timer: 'M12 8v5l3 2M12 3a9 9 0 1 1 0 18 9 9 0 0 1 0-18ZM9 2h6',
  cloud: 'M7 18a4 4 0 0 1 0-8 5 5 0 0 1 9.6-1.3A4.5 4.5 0 0 1 17 18H7Z',
  coin: 'M12 3a9 9 0 1 1 0 18 9 9 0 0 1 0-18ZM12 7v10M15 9.5c0-1.4-1.3-2.5-3-2.5s-3 1.1-3 2.5 1.3 2.5 3 2.5 3 1.1 3 2.5-1.3 2.5-3 2.5-3-1.1-3-2.5',
  list: 'M8 6h13M8 12h13M8 18h13M3.5 6h.5M3.5 12h.5M3.5 18h.5',
  play: 'M7 4l13 8-13 8V4Z',
  refresh: 'M20 11a8 8 0 1 0-2.3 6.3M20 5v6h-6',
  bolt: 'M13 2L4 14h6l-1 8 9-12h-6l1-8Z',
  heart: 'M12 20s-7-4.6-7-9.5A4 4 0 0 1 12 8a4 4 0 0 1 7 2.5C19 15.4 12 20 12 20Z',
  code: 'M8 6l-5 6 5 6M16 6l5 6-5 6M13 4l-2 16',
};

const iconOf = (key?: string) => IC[key ?? ''] ?? IC.bolt;

const TABS: { id: BuiltinTab; title: string; icon: string }[] = [
  { id: 'home', title: 'Главная', icon: IC.home },
  { id: 'chat', title: 'Чат', icon: IC.chat },
  { id: 'chats', title: 'История', icon: IC.list },
  { id: 'shelf', title: 'Полка', icon: IC.shelf },
  { id: 'clips', title: 'Буфер', icon: IC.clips },
  { id: 'studio', title: 'Мастерская', icon: IC.wand },
  { id: 'settings', title: 'Остров', icon: IC.sliders },
];

const POS_KEY = 'conexy-island-pos';
const SETTINGS_KEY = 'conexy-island-settings';
const WIDGETS_KEY = 'conexy-island-widgets';

interface Settings {
  autoHide: boolean;
  passThrough: boolean;
  light: boolean;
  scale: number;
  accent: string;
  opacityCollapsed: number;
  opacityExpanded: number;
}

const ACCENTS = ['#0a84ff', '#bf5af2', '#ff375f', '#ff9f0a', '#ffd60a', '#30d158', '#f5f5f7'];

function loadSettings(): Settings {
  const base: Settings = { autoHide: false, passThrough: false, light: false, scale: 1, accent: '#0a84ff', opacityCollapsed: 1, opacityExpanded: 1 };
  try {
    const raw = localStorage.getItem(SETTINGS_KEY);
    if (raw) return { ...base, ...JSON.parse(raw) };
  } catch { /* приватный режим */ }
  return base;
}

function loadPos(): { x: number; y: number } | null {
  try {
    const raw = localStorage.getItem(POS_KEY);
    if (raw) {
      const [x, y] = raw.split(',').map(Number);
      if (Number.isFinite(x) && Number.isFinite(y)) return { x, y };
    }
  } catch { /* ignore */ }
  return null;
}

function loadWidgets(): WidgetSpec[] {
  try {
    const raw = localStorage.getItem(WIDGETS_KEY);
    if (raw) {
      const list = JSON.parse(raw);
      if (Array.isArray(list)) return list.filter((w) => w && typeof w.id === 'string' && typeof w.name === 'string');
    }
  } catch { /* ignore */ }
  return [];
}

/* ── Контрастно-безопасный акцент: цвет красит только декор и сам подстраивается под фон,
   чтобы текст и поверхности острова никогда не теряли читаемость. ── */
function hexRgb(hex: string): [number, number, number] {
  const m = /^#?([0-9a-f]{6})$/i.exec(hex.trim());
  if (!m) return [10, 132, 255];
  const n = parseInt(m[1], 16);
  return [(n >> 16) & 255, (n >> 8) & 255, n & 255];
}

function luminance(hex: string): number {
  const [r, g, b] = hexRgb(hex).map((v) => {
    const s = v / 255;
    return s <= 0.03928 ? s / 12.92 : Math.pow((s + 0.055) / 1.055, 2.4);
  });
  return 0.2126 * r + 0.7152 * g + 0.0722 * b;
}

function contrast(a: string, b: string): number {
  const la = luminance(a);
  const lb = luminance(b);
  return (Math.max(la, lb) + 0.05) / (Math.min(la, lb) + 0.05);
}

function mixHex(a: string, b: string, t: number): string {
  const ca = hexRgb(a);
  const cb = hexRgb(b);
  const c = ca.map((v, i) => Math.round(v + (cb[i] - v) * t));
  return `#${c.map((v) => v.toString(16).padStart(2, '0')).join('')}`;
}

/** Акцент, который видно на фоне текущей темы: слишком тёмный/светлый подтягиваем к контрасту. */
function safeAccent(accent: string, light: boolean): string {
  const bg = light ? '#fbfbfd' : '#000000';
  let a = /^#[0-9a-f]{6}$/i.test(accent) ? accent : '#0a84ff';
  let guard = 0;
  while (contrast(a, bg) < 2.2 && guard++ < 14) a = mixHex(a, light ? '#000000' : '#ffffff', 0.16);
  return a;
}

/**
 * ISLAND_TINT: выбранный цвет красит ВЕСЬ остров — поверхности становятся оттенками цвета и
 * плавно переливаются при смене. Читаемость гарантирована: текст и приглушённый текст
 * доводятся до контраста к фону автоматически, какой бы цвет юзер ни выбрал.
 */
function buildPalette(accent: string, light: boolean) {
  const a = /^#[0-9a-f]{6}$/i.test(accent) ? accent : '#0a84ff';
  const bg = light ? mixHex(a, '#ffffff', 0.96) : mixHex(a, '#000000', 0.9);
  const block = light ? mixHex(a, '#ffffff', 0.9) : mixHex(a, '#000000', 0.84);
  const tile = light ? mixHex(a, '#ffffff', 0.84) : mixHex(a, '#000000', 0.78);
  const tileHover = light ? mixHex(a, '#ffffff', 0.76) : mixHex(a, '#000000', 0.7);
  let fg = light ? mixHex(a, '#000000', 0.86) : mixHex(a, '#ffffff', 0.92);
  let muted = light ? mixHex(a, '#000000', 0.55) : mixHex(a, '#ffffff', 0.62);
  let guard = 0;
  while (contrast(fg, bg) < 7 && guard++ < 14) fg = mixHex(fg, light ? '#000000' : '#ffffff', 0.2);
  guard = 0;
  while (contrast(muted, bg) < 3.4 && guard++ < 14) muted = mixHex(muted, light ? '#000000' : '#ffffff', 0.2);
  return { bg, block, tile, tileHover, fg, muted, line: `${a}${light ? '2e' : '3d'}` };
}

function fmtSize(bytes: number): string {
  if (bytes < 1024) return `${bytes} Б`;
  if (bytes < 1024 * 1024) return `${(bytes / 1024).toFixed(0)} КБ`;
  return `${(bytes / 1024 / 1024).toFixed(1)} МБ`;
}

function fmtClock(d: Date): string {
  return `${d.getHours().toString().padStart(2, '0')}:${d.getMinutes().toString().padStart(2, '0')}`;
}

function fmtElapsed(ms: number): string {
  const s = Math.max(0, Math.floor(ms / 1000));
  return `${Math.floor(s / 60)}:${(s % 60).toString().padStart(2, '0')}`;
}

/** Локальный генератор Мастерской (демо/офлайн). Приложение подменяет его вызовом ConexyAI. */
export function generateWidgetLocally(prompt: string, current?: WidgetSpec): WidgetSpec {
  const p = prompt.toLowerCase();
  const id = current?.id ?? `w${Date.now().toString(36)}`;
  const base = { id, source: prompt, enabled: true };
  if (/таймер|помидор|pomodoro|专注/.test(p)) {
    return {
      ...base, name: 'Помидор', icon: 'timer',
      pill: { timer: 0, text: 'Помидор' },
      progress: { label: 'Фокус', value: -1 },
      tiles: [
        // now+<ms>: отсчёт от момента НАЖАТИЯ, а не от момента генерации виджета.
        { icon: 'play', label: 'Старт 25 мин', action: { kind: 'set', path: 'ends', value: 'now+1500000' } },
        { icon: 'refresh', label: 'Сброс', action: { kind: 'set', path: 'ends', value: 0 } },
      ],
      note: 'Таймер виден в пилюле, пока идёт. Значения live — можно править в JSON.',
    };
  }
  if (/погод|weather|дожд|температур/.test(p)) {
    return {
      ...base, name: 'Погода', icon: 'cloud',
      pill: { text: 'Погода', value: '+17°' },
      rows: [
        { icon: 'cloud', title: 'Сейчас: +17°, облачно', sub: 'Ощущается как +15°' },
        { icon: 'timer', title: 'Дождь через ~40 мин', sub: 'Возьми зонт' },
      ],
      note: 'Демо-данные. В проде строки обновляет агент или твой источник.',
    };
  }
  if (/курс|биткоин|btc|крипт|цен/.test(p)) {
    return {
      ...base, name: 'Курс', icon: 'coin',
      pill: { text: 'BTC', value: '$67 420' },
      rows: [
        { icon: 'coin', title: 'BTC · $67 420', sub: '+2.4% за сутки' },
        { icon: 'coin', title: 'ETH · $3 512', sub: '+1.1% за сутки' },
      ],
      tiles: [{ icon: 'refresh', label: 'Спросить агента', action: { kind: 'agent', prompt: 'Обнови курсы BTC и ETH и верни виджету новые значения' } }],
    };
  }
  if (/задач|список|todo|дел/.test(p)) {
    return {
      ...base, name: 'Задачи', icon: 'list',
      pill: { text: 'Задачи', value: '2/4' },
      rows: [
        { icon: 'check', title: 'Сделать стриминг плавным', sub: 'готово' },
        { icon: 'check', title: 'Починить drag островка', sub: 'готово' },
        { icon: 'list', title: 'Выкатить островок на прод', sub: 'ждёт решения', action: { kind: 'toast', text: 'Решение за тобой: выкатывать или нет' } },
        { icon: 'list', title: 'Собрать APK с островком', sub: 'в очереди' },
      ],
    };
  }
  if (/кнопк|сценар|запуск|команд/.test(p)) {
    return {
      ...base, name: 'Мои кнопки', icon: 'bolt',
      tiles: [
        { icon: 'chat', label: 'Новый чат', action: { kind: 'command', command: 'new' } },
        { icon: 'stop', label: 'Стоп хода', action: { kind: 'command', command: 'stop' } },
        { icon: 'bolt', label: 'Спросить агента', action: { kind: 'agent', prompt: 'Что мне сделать дальше по плану?' } },
        { icon: 'code', label: 'Открыть репозиторий', action: { kind: 'url', url: 'https://github.com/rem1xzov/ConexyAI' } },
      ],
    };
  }
  // Свободная форма: промпт сам по себе может быть JSON-спекой — полная свобода без шаблонов.
  if (prompt.trim().startsWith('{')) {
    try {
      const spec = JSON.parse(prompt.trim()) as WidgetSpec;
      if (spec && spec.name) return { ...spec, id: spec.id ?? id, source: prompt, enabled: true };
    } catch { /* не JSON — разбираем словами ниже */ }
  }

  // Композиция из любого промпта: числа, списки, ссылки, глаголы-кнопки, прогресс.
  const words = prompt.replace(/[«»"']/g, '').split(/\s+/).filter(Boolean);
  const name = (current?.name ?? (words.slice(0, 3).join(' ').slice(0, 24) || 'Мой виджет')).replace(/^./, (c) => c.toUpperCase());
  const minutes = /(\d+)\s*(?:мин|min)/i.exec(prompt);
  const hours = /(\d+)\s*(?:час|h\b)/i.exec(prompt);
  const seconds = /(\d+)\s*(?:сек|sec)/i.exec(prompt);
  const pct = /(\d+)\s*%/.exec(prompt);
  const money = /([$€₽]\s?[\d][\d\s.,]*)/.exec(prompt);
  const urls = prompt.match(/https?:\/\/\S+/g) ?? [];
  const parts = prompt.split(/[,;\n]|\sи\s/).map((s) => s.trim()).filter((s) => s.length > 2);
  const durationMs = minutes ? +minutes[1] * 60_000 : hours ? +hours[1] * 3_600_000 : seconds ? +seconds[1] * 1000 : 0;

  const spec: WidgetSpec = {
    ...base, name, icon: current?.icon ?? (durationMs ? 'timer' : urls.length ? 'bolt' : parts.length > 1 ? 'list' : 'wand'),
    pill: {
      text: name,
      value: money ? money[1].trim() : pct ? `${pct[1]}%` : undefined,
      // Таймер живёт только в values.ends (ставится кнопкой «Старт»), не в спеке.
    },
    rows: parts.length > 1
      ? parts.slice(0, 6).map((p) => ({ icon: 'list', title: p.slice(0, 60), sub: 'из промпта' }))
      : [{ icon: 'wand', title: prompt.slice(0, 60), sub: 'создан в Мастерской' }],
    tiles: [
      ...(urls.slice(0, 2).map((u) => ({ icon: 'bolt', label: 'Открыть ссылку', action: { kind: 'url', url: u } as WidgetAction }))),
      ...(durationMs ? [
        { icon: 'play', label: `Старт ${minutes ? `${minutes[1]} мин` : hours ? `${hours[1]} ч` : `${seconds![1]} сек`}`, action: { kind: 'set', path: 'ends', value: `now+${durationMs}` } as WidgetAction },
        { icon: 'refresh', label: 'Сброс', action: { kind: 'set', path: 'ends', value: 0 } as WidgetAction },
      ] : []),
      { icon: 'chat', label: 'Спросить агента', action: { kind: 'agent', prompt: `Продолжи виджет «${name}»: ${prompt}` } as WidgetAction },
    ],
    progress: pct ? { label: name, value: +pct[1] } : durationMs ? { label: name, value: -1 } : undefined,
    input: { placeholder: 'Спросить агента…', action: { kind: 'agent', prompt: '{value}' } },
    note: 'Собрано из промпта. Уточни словами или правь JSON руками — полная свобода.',
  };
  return spec;
}

function Companion({ svgRef, eyesRef, size = 24 }: { svgRef?: React.Ref<SVGGElement>; eyesRef?: React.Ref<SVGGElement>; size?: number }) {
  return (
    <svg className="island-companion" width={size} height={size} viewBox="0 0 64 64" aria-hidden="true">
      <g ref={svgRef}>
        <g fill="currentColor">
          <ellipse cx="22" cy="30" rx="9" ry="9" />
          <ellipse cx="32" cy="24" rx="12" ry="12" />
          <ellipse cx="42" cy="30" rx="9" ry="9" />
          <ellipse cx="32" cy="36" rx="20" ry="8" />
        </g>
        <g ref={eyesRef} fill="var(--island-bg)">
          <rect x="24" y="27" width="6" height="11" rx="3" />
          <rect x="34" y="27" width="6" height="11" rx="3" />
        </g>
      </g>
    </svg>
  );
}

function Equalizer() {
  return (
    <span className="island-eq" aria-hidden="true">
      <i /><i /><i /><i />
    </span>
  );
}

function Switch({ checked, onChange }: { checked: boolean; onChange: (v: boolean) => void }) {
  return (
    <label className="island-switch">
      <input type="checkbox" checked={checked} onChange={(e) => onChange(e.target.checked)} />
      <span className="island-switch__track"><span className="island-switch__thumb" /></span>
    </label>
  );
}

export function ConexyIsland(props: ConexyIslandProps) {
  const {
    daemon, phase, label, model, turnStartedAt, approvals = 0, attention = false, clientFocused = false,
    card, onCardDecision, onCardClose, messages = [], streaming = '', onSend, files = [], onRemoveFile,
    onSendFiles, clips = [], onCopyClip, onOpenChat, onNewChat, onStop, onQuit, onDaemonChange, onAck,
    onFilesDropped, onGenerateWidget, onWidgetAction,
    islandModel = 'coder', onIslandModelChange, quota, onQuotaUse,
    chats = [], onOpenChatInIsland, onOpenChatInApp, actionLabel = null, standalone = false,
  } = props;

  const [expanded, setExpanded] = useState(false);
  const [pinned, setPinned] = useState(false);
  const [tab, setTab] = useState<string>('home');
  const [cards, setCards] = useState<IslandCard[]>([]);
  const [settings, setSettings] = useState<Settings>(loadSettings);
  // ISLAND_WINDOW: в отдельном окне позицию задаёт сама Windows — сохранённое смещение внутри
  // страницы здесь не нужно (иначе островок был бы сдвинут от центра).
  const [pos, setPos] = useState<{ x: number; y: number } | null>(() => (standalone ? null : loadPos()));
  const [autoHidden, setAutoHidden] = useState(false);
  // Сквозной режим не запирает юзера: кромка сверху будит остров, пока курсор на ней.
  const [passSuspended, setPassSuspended] = useState(false);
  const wakeTimer = useRef<number | null>(null);
  const [cmdOpen, setCmdOpen] = useState(false);
  const [cmdQuery, setCmdQuery] = useState('');
  const [clipQuery, setClipQuery] = useState('');
  const [draft, setDraft] = useState('');
  const [clock, setClock] = useState(() => fmtClock(new Date()));
  const [elapsed, setElapsed] = useState(0);
  const [now, setNow] = useState(() => Date.now());

  // Мастерская
  const [widgets, setWidgets] = useState<WidgetSpec[]>(loadWidgets);
  const [widgetValues, setWidgetValues] = useState<Record<string, Record<string, string | number>>>({});
  const [studioPrompt, setStudioPrompt] = useState('');
  const [studioHint, setStudioHint] = useState('');
  const [generating, setGenerating] = useState(false);
  const [draftWidget, setDraftWidget] = useState<WidgetSpec | null>(null);
  const [editorText, setEditorText] = useState('');
  const [editorError, setEditorError] = useState('');
  const [widgetInput, setWidgetInput] = useState('');
  const studioInputRef = useRef<HTMLInputElement>(null);

  const rootRef = useRef<HTMLDivElement>(null);
  const shapeRef = useRef<HTMLDivElement>(null);
  // ISLAND_AA: видимый жидкий силуэт — антиалиасированный SVG-путь (тот самый плавный стиль).
  // Геометрия пути и многоугольника для региона окна — ОДНА и та же кривая, без расхождений.
  const liquidSvgRef = useRef<SVGSVGElement>(null);
  const liquidPathRef = useRef<SVGPathElement>(null);
  // Bounding box силуэта с волной/каплей: по нему демон ставит размер и позицию layered-окна.
  const boxRef = useRef<{ x: number; y: number; w: number; h: number } | null>(null);
  const dropRef = useRef<HTMLDivElement>(null);
  const cloudRef = useRef<SVGGElement>(null);
  const eyesRef = useRef<SVGGElement>(null);
  const pointerRef = useRef({ x: -9999, y: -9999 });
  // ISLAND_LIQUID: силуэт свёрнутой пилюли с жидким низом уходит демону многоугольником, и он
  // режет окно ровно по нему (region). Поэтому волнистая/тянущаяся к курсору кромка реально
  // видна — как феррофлюид в exuupery/island.
  const outlineRef = useRef<number[] | null>(null);
  // ISLAND_SMOOTH: сглаженные «тяга» кромки и точка капля (пружина в rAF ниже).
  const liquidRef = useRef({ pull: 0, bx: 0 });
  const dropState = useRef({ x: 0, y: 0, r: 0, impulse: 0 });
  const hoverTimer = useRef<number | null>(null);
  const leaveTimer = useRef<number | null>(null);
  const hideTimer = useRef<number | null>(null);
  const dragRef = useRef<{ startX: number; startY: number; baseX: number; baseY: number; moved: boolean } | null>(null);
  const expandedRef = useRef(expanded);
  expandedRef.current = expanded;
  const lastCardId = useRef(0);
  const chatEndRef = useRef<HTMLDivElement>(null);
  const cmdInputRef = useRef<HTMLInputElement>(null);

  const running = phase === 'thinking' || phase === 'working' || phase === 'answering';
  const badge = (approvals > 0 || attention) && !clientFocused;
  const featured = widgets.find((w) => w.enabled !== false);
  // Таймер в пилюле живёт только пока идёт: выключенный виджет и истёкшее время не показываются.
  const featuredEnds = featured ? Number(widgetValues[featured.id]?.ends ?? featured.pill?.timer ?? 0) : 0;
  const featuredLeft = featuredEnds > 0 ? Math.max(0, featuredEnds - now) : 0;
  const showFeatured = Boolean(featured) && (featuredEnds === 0 || featuredLeft > 0);
  const finishedNotified = useRef<Set<string>>(new Set());
  useEffect(() => {
    if (!featured || featuredEnds <= 0 || featuredLeft > 0 || finishedNotified.current.has(featured.id)) return;
    finishedNotified.current.add(featured.id);
    setCards((prev) => [...prev.slice(-1), { id: Date.now(), kind: 'done', title: `${featured.name}: время вышло` }]);
  }, [featured, featuredEnds, featuredLeft]);
  const accent = useMemo(() => safeAccent(settings.accent, settings.light), [settings.accent, settings.light]);
  const onAccent = luminance(accent) > 0.45 ? '#000000' : '#ffffff';
  const palette = useMemo(() => buildPalette(settings.accent, settings.light), [settings.accent, settings.light]);
  // ISLAND_CHROMA: ключевой цвет прозрачности — фон пилюли + 1 LSB, чтобы антиалиасированная
  // кромка (смесь фона и ключа) оставалась видимой и совпадала по цвету с пилюлей, а чистый ключ
  // вырезался Windows. Сдвигаем канал, у которого есть запас до 255: если фон уже бел по каналу,
  // ключ совпал бы с фоном и вырезал саму пилюлю (светлая тема / белый акцент).
  const keyColor = useMemo(() => {
    const rgb = hexRgb(palette.bg);
    const out = [...rgb];
    const up = out.findIndex((v) => v < 255);
    if (up >= 0) out[up] += 1;
    else out[2] = 254; // все каналы 255 — уводим синий вниз, чтобы ключ отличался от фона
    return `#${out.map((v) => v.toString(16).padStart(2, '0')).join('')}`;
  }, [palette.bg]);
  const passActive = settings.passThrough && !expanded && !passSuspended;
  const quotaLeft = quota ? Math.max(0, quota.limit - quota.used) : null;
  const quotaExhausted = quotaLeft !== null && quotaLeft <= 0;

  // ISLAND_WINDOW: окно-компаньон демона. Стиль островка не меняется — демону сообщается только
  // РЕАЛЬНАЯ форма пилюли (прямоугольник + радиус), чтобы он обрезал окно ровно по ней: вокруг
  // пилюли прозрачно, клики уходят в приложения под ней. Канал — console.log: демон слушает его
  // через remote-debugging порт Chromium-окна, который сам же и запустил (без WebView2 и расширений).
  const postHost = useCallback((payload: Record<string, unknown>) => {
    if (!standalone) return;
    try { console.log('@@island ' + JSON.stringify(payload)); } catch { /* ignore */ }
  }, [standalone]);

  useEffect(() => {
    if (!standalone) return;
    // ISLAND_HEADLESS: подложка прозрачная — демон снимает страницу headless-браузера и выводит
    // только пиксели островка в нативное layered-окно; вокруг него виден рабочий стол.
    document.documentElement.style.background = 'transparent';
    document.body.style.background = 'transparent';
  }, [standalone]);

  function spendQuota(): boolean {
    if (quotaExhausted) {
      setCards((prev) => [...prev.slice(-1), { id: Date.now(), kind: 'error', title: 'Лимит аккаунта исчерпан', body: 'Остров работает на квоте Coder/Cowork — пополните тариф' }]);
      return false;
    }
    onQuotaUse?.(1);
    return true;
  }

  useEffect(() => {
    try { localStorage.setItem(WIDGETS_KEY, JSON.stringify(widgets)); } catch { /* ignore */ }
  }, [widgets]);

  useEffect(() => {
    if (!card || card.id === lastCardId.current) return;
    lastCardId.current = card.id;
    setCards((prev) => [...prev.slice(-1), card]);
    if (card.kind !== 'approval') {
      const id = window.setTimeout(() => {
        setCards((prev) => prev.filter((c) => c.id !== card.id));
        onCardClose?.(card.id);
      }, 4500);
      return () => window.clearTimeout(id);
    }
  }, [card, onCardClose]);

  useEffect(() => {
    const id = window.setInterval(() => {
      setClock(fmtClock(new Date()));
      setNow(Date.now());
      if (turnStartedAt) setElapsed(Date.now() - turnStartedAt);
    }, 500);
    return () => window.clearInterval(id);
  }, [turnStartedAt]);

  useEffect(() => {
    if (phase === 'done') dropState.current.impulse = 1;
  }, [phase]);

  useEffect(() => {
    try { localStorage.setItem(SETTINGS_KEY, JSON.stringify(settings)); } catch { /* ignore */ }
  }, [settings]);

  useEffect(() => {
    function onMove(e: PointerEvent) {
      pointerRef.current = { x: e.clientX, y: e.clientY };
      if (settings.autoHide && e.clientY < 28) {
        setAutoHidden(false);
        if (hideTimer.current) window.clearTimeout(hideTimer.current);
        hideTimer.current = window.setTimeout(() => setAutoHidden(true), 2600);
      }
    }
    window.addEventListener('pointermove', onMove);
    return () => window.removeEventListener('pointermove', onMove);
  }, [settings.autoHide]);

  useEffect(() => {
    if (!settings.autoHide) { setAutoHidden(false); return; }
    hideTimer.current = window.setTimeout(() => setAutoHidden(true), 3200);
    return () => { if (hideTimer.current) window.clearTimeout(hideTimer.current); };
  }, [settings.autoHide]);

  // ISLAND_LIQUID: «феррофлюидный» низ пилюли как в exuupery/island: кромка медленно колышется,
  // когда курсор рядом — тянется к нему каплей-языком, при событии «готово» отрывается капля-бусина.
  // Силуэт строится в координатах вьюпорта и уходит демону многоугольником (region окна), поэтому
  // волнистая кромка реально видна, а не срезается прямоугольником.
  useEffect(() => {
    let raf = 0;
    let phaseAcc = 0;
    let nextBlink = performance.now() + 1500;
    let blinkUntil = 0;
    let last = performance.now();

    const tick = (t: number) => {
      raf = requestAnimationFrame(tick);
      const dt = Math.min(64, t - last);
      last = t;
      phaseAcc += dt * 0.0022;

      const shape = shapeRef.current;
      if (!shape) return;
      const rect = shape.getBoundingClientRect();
      const localW = parseFloat(shape.style.width) || rect.width || 1;
      const localH = parseFloat(shape.style.height) || rect.height || 1;
      const scale = rect.width / localW;
      const radiusLocal = parseFloat(shape.style.borderRadius) || 20;
      const W = rect.width;
      const H = rect.height;
      const R = Math.max(2, Math.min(radiusLocal * scale, H / 2, W / 2));
      const left = rect.left;
      const top = rect.top;
      const right = left + W;
      const bottomY = top + H;
      const cx = left + W / 2;
      const p = pointerRef.current;
      const expandedNow = expandedRef.current;

      // Насколько курсор «тянет» нижнюю кромку: чем ближе к пилюле, тем сильнее.
      const dxp = p.x - cx;
      const dyp = p.y - bottomY;
      const dist = Math.hypot(dxp, dyp);
      const pullTarget = expandedNow ? 0 : Math.max(0, Math.min(1, 1 - dist / 280));
      // ISLAND_SMOOTH: «тяга» и точка капля идут через пружину, а не напрямую за курсором.
      // Курсор в окно-компаньон приходит дискретными кадрами (CDP-кормилка), и без сглаживания
      // кромка дёргалась ступеньками. Пружина даёт ту же инерцию жидкости, что в exuupery/island.
      const liq = liquidRef.current;
      const kPull = 1 - Math.pow(0.00004, dt / 1000);   // ~90 мс до цели
      const kBulge = 1 - Math.pow(0.000001, dt / 1000); // ~60 мс до цели
      liq.pull += (pullTarget - liq.pull) * kPull;
      const bulgeTarget = Math.max(left + R + 2, Math.min(right - R - 2, p.x));
      liq.bx += (bulgeTarget - liq.bx) * kBulge;
      const pull = liq.pull;
      const unit = H / 44;
      const bulgeX = liq.bx;
      const amp = (1.0 + 2.0 * pull) * unit;
      const waveLen = Math.max(26, W / 5.5);
      const wavePhase = (t / 1000) * (1.3 + 1.5 * pull);
      const bulgeDepth = pull * (10 + 16 * pull) * unit;
      const bulgeWidth = 34 + 44 * pull;
      const sag = (1 - pull) * 1.4 * unit;

      // ISLAND_SMOOTH: огибающая на всю ширину (Rb — малое скругление низа): тяга у края плавно
      // сходит на нет, без прямого обрыва ступенькой между скруглениями.
      const Rb = Math.min(R, 10);
      const liquidY = (x: number): number => {
        if (expandedNow) return bottomY;
        const span = Math.max(1, W - 2 * Rb);
        const u = Math.max(0, Math.min(1, (x - (left + Rb)) / span));
        const env = Math.sin(Math.PI * u);
        const wave =
          amp * env * Math.sin((2 * Math.PI * (x - left)) / waveLen + wavePhase) +
          0.42 * amp * env * Math.sin((4 * Math.PI * (x - left)) / waveLen - wavePhase * 1.3);
        const bump = bulgeDepth * env * Math.exp(-Math.pow((x - bulgeX) / bulgeWidth, 2));
        return bottomY + wave + bump + sag * env;
      };

      // ISLAND_SMOOTH: силуэт режется Win32-регионом без антиалиасинга, поэтому кривые должны
      // быть плотными: дуги по 16 сегментов, жидкий низ — шаг ~2 px, координаты с точностью 0.25 px.
      // Редкий многоугольник (шаг 12 px) давал «пиксельные» зубцы на кромке, особенно в светлой теме.
      const q = (v: number) => Math.round(v * 4) / 4;
      const pts: number[] = [];
      const push = (x: number, y: number) => { pts.push(q(x), q(y)); };
      const arc = (cxp: number, cyp: number, a0: number, a1: number, steps = 16) => {
        for (let i = 0; i <= steps; i++) {
          const a = a0 + ((a1 - a0) * i) / steps;
          push(cxp + R * Math.cos(a), cyp + R * Math.sin(a));
        }
      };

      // Верх и боковые скругления — обычный rounded-rect; низ — жидкость.
      arc(left + R, top + R, Math.PI, Math.PI * 1.5);
      arc(right - R, top + R, -Math.PI / 2, 0);
      arc(right - Rb, bottomY - Rb, 0, Math.PI / 2);
      const bottomSamples = Math.max(48, Math.round((W - 2 * Rb) / 2));
      for (let i = 1; i < bottomSamples; i++) {
        const x = right - Rb - ((W - 2 * Rb) * i) / bottomSamples;
        push(x, liquidY(x));
      }
      arc(left + Rb, bottomY - Rb, Math.PI / 2, Math.PI);

      // Многоугольник для region: только свёрнутая пилюля (у раскрытой панели — обычный прямоугольник).
      outlineRef.current = !expandedNow && localW <= 320 && pts.length >= 24 ? pts : null;

      // ISLAND_AA: рисуем тот же силуэт антиалиасированным SVG-путём — в браузере и в превью
      // кромка идеально ровная; в окне-компаньоне регион режет по той же кривой (ушей нет).
      const svg = liquidSvgRef.current;
      const path = liquidPathRef.current;
      if (svg && path) {
        // ISLAND_SCALE: путь живёт в ЛОКАЛЬНЫХ координатах SVG-слоя, а сам `.island` масштабируется
        // CSS-свойством scale (80–200%). Поэтому координаты вьюпорта переводим в локальные:
        // (визуальная_координата - shape.left) / scale + смещение слоя (60/20). Без деления на scale
        // силуэт на 200% рисовался бы в scale² раз больше и вылезал далеко за пределы box.
        const P = (x: number, y: number) =>
          `${((x - left) / scale + 60).toFixed(2)} ${((y - top) / scale + 20).toFixed(2)}`;
        let d = `M ${P(left, top + R)} A ${R} ${R} 0 0 1 ${P(left + R, top)} L ${P(right - R, top)} A ${R} ${R} 0 0 1 ${P(right, top + R)} L ${P(right, bottomY - Rb)} A ${Rb} ${Rb} 0 0 1 ${P(right - Rb, bottomY)}`;
        for (let i = 1; i < bottomSamples; i++) {
          const x = right - Rb - ((W - 2 * Rb) * i) / bottomSamples;
          d += ` L ${P(x, liquidY(x))}`;
        }
        d += ` A ${Rb} ${Rb} 0 0 1 ${P(left, bottomY - Rb)} L ${P(left, top + R)} Z`;
        path.setAttribute('d', d);
      }
      // BEAD: «капля отрывается», когда агент закончил — падает от нижней кромки и тает.
      const ds = dropState.current;
      const drop = dropRef.current;
      if (ds.impulse > 0) {
        ds.impulse = Math.max(0, ds.impulse - dt / 650);
        const k = 1 - ds.impulse;
        const fall = 4 + 62 * k * k;
        const scl = Math.max(0.001, 0.95 - k * 0.45);
        if (drop) {
          drop.style.opacity = '1';
          drop.style.transform = `translate(0px, ${fall.toFixed(1)}px) scale(${scl.toFixed(3)})`;
        }
      } else if (drop) {
        drop.style.opacity = '0';
        drop.style.transform = 'translate(0px, 0px) scale(0.001)';
      }

      // ISLAND_BOX: bounding box ВСЕХ нарисованных пикселей островка в координатах вьюпорта (CSS px) —
      // по нему демон задаёт размер/позицию layered-окна и clip для Page.captureScreenshot.
      // Верх/бока — прямоугольник силуэта, низ — жидкая кромка (волна + тяга), а во время «готово»
      // ещё и оторвавшаяся капля-бусина. Считаем ПОСЛЕ обновления transform капли, чтобы box и
      // отправленное в консоль сообщение описывали один и тот же кадр. Раскрытая панель —
      // просто прямоугольник (её низ не волнистый).
      let bottom = expandedNow ? bottomY : bottomY + amp * 1.42 + bulgeDepth + sag;
      if (drop && ds.impulse > 0) {
        const dr = drop.getBoundingClientRect();
        if (dr.width > 0 && dr.height > 0) bottom = Math.max(bottom, dr.bottom);
      }
      boxRef.current = { x: left - 2, y: top - 2, w: W + 4, h: bottom - top + 4 };

      const cloud = cloudRef.current;
      const eyes = eyesRef.current;
      if (cloud) cloud.setAttribute('transform', `translate(0 ${(Math.sin(phaseAcc) * 2.2).toFixed(2)})`);
      if (eyes) {
        if (t > nextBlink) {
          blinkUntil = t + 130;
          nextBlink = t + 2200 + Math.random() * 3000;
        }
        const blink = t < blinkUntil;
        let ex = 0;
        let ey = 0;
        const lx = p.x - cx;
        const ly = p.y - (rect.top + rect.height / 2);
        const dist2 = Math.hypot(lx, ly);
        if (dist2 > 1 && dist2 < 220) {
          ex = Math.max(-2.2, Math.min(2.2, lx / 34));
          ey = Math.max(-1.6, Math.min(1.6, ly / 44));
        }
        if (phase === 'thinking') ey = -1.4;
        eyes.setAttribute('transform', `translate(${ex.toFixed(2)} ${ey.toFixed(2)}) scale(1 ${blink ? 0.18 : 1})`);
        eyes.style.transformOrigin = '32px 32px';
        eyes.style.transformBox = 'view-box';
      }
    };
    raf = requestAnimationFrame(tick);
    return () => cancelAnimationFrame(raf);
  }, [phase]);

  // ISLAND_GEOMETRY: сообщаем демону РЕАЛЬНУЮ форму и позицию островка. Канал — console.log: демон
  // слушает его через remote-debugging порт headless-браузера, который сам же и запустил (без
  // WebView2 и расширений). Эффект объявлен ПОСЛЕ rAF силуэта намеренно: в каждом кадре сначала
  // пересчитывается boxRef (жидкая кромка и капля), и только потом уходит сообщение — демон
  // никогда не получает устаревший или пустой box. Сам по себе box тоже null-safe: без него демон
  // берёт прямоугольник x/y/w/h.
  useEffect(() => {
    if (!standalone) return;
    let raf = 0;
    let last = '';
    const q = (v: number) => Math.round(v * 2) / 2;
    const tick = () => {
      raf = requestAnimationFrame(tick);
      const shape = shapeRef.current;
      if (!shape) return;
      const rect = shape.getBoundingClientRect();
      if (rect.width <= 0 || rect.height <= 0) return;
      const radius = parseFloat(getComputedStyle(shape).borderTopLeftRadius) || 0;
      const dropEl = dropRef.current;
      let drop: { x: number; y: number; w: number; h: number; r: number } | null = null;
      // Жидкая капля у нижней кромки рисуется вне пилюли — её тоже включаем в форму окна.
      if (dropEl && (parseFloat(getComputedStyle(dropEl).opacity) || 0) > 0.02) {
        const dr = dropEl.getBoundingClientRect();
        if (dr.width > 0 && dr.height > 0) {
          drop = { x: q(dr.left), y: q(dr.top), w: q(dr.width), h: q(dr.height), r: q(Math.min(dr.width, dr.height) / 2) };
        }
      }
      const box = boxRef.current ?? {
        x: q(rect.left), y: q(rect.top), w: q(rect.width), h: q(rect.height),
      };
      const payload: Record<string, unknown> = {
        t: 'geometry',
        dpr: window.devicePixelRatio || 1,
        // Размер области страницы внутри окна: Chromium рисует свою полосу заголовка в клиентской
        // области, и клиент по этим числам вычисляет, где именно на окне начинается страница.
        iw: window.innerWidth,
        ih: window.innerHeight,
        x: q(rect.left), y: q(rect.top), w: q(rect.width), h: q(rect.height), r: q(radius),
        drop,
        // Тайтовый bounding box всех видимых пикселей островка (силуэт + жидкий низ + капля).
        box,
        // ISLAND_CHROMA: ключ прозрачности для нативного layered-окна. Шлём только в standalone —
        // эффект целиком под `if (!standalone) return`, в обычном окне приложения поля нет вовсе.
        key: keyColor,
      };
      // ISLAND_LIQUID: для свёрнутой пилюли шлём весь силуэт многоугольником — клиент режет окно
      // по нему (CreatePolygonRgn), поэтому низ может быть волнистым и тянуться к курсору.
      // Для раскрытой панели достаточно прямоугольника со скруглением.
      const outline = outlineRef.current;
      if (outline && outline.length >= 24)
        payload.outline = outline;
      const next = JSON.stringify(payload);
      if (next === last) return;
      last = next;
      try { console.log('@@island ' + next); } catch { /* ignore */ }
    };
    raf = requestAnimationFrame(tick);
    return () => cancelAnimationFrame(raf);
  }, [standalone, keyColor]);

  const open = useCallback((why: 'hover' | 'pin') => {
    if (leaveTimer.current) window.clearTimeout(leaveTimer.current);
    if (why === 'pin') setPinned(true);
    setExpanded(true);
    setAutoHidden(false);
  }, []);

  const scheduleClose = useCallback(() => {
    if (pinned) return;
    if (leaveTimer.current) window.clearTimeout(leaveTimer.current);
    // ISLAND_HOVER: не сворачиваем мгновенно — человеку нужно успеть дотянуться до Проводника
    // (перетащить файл на полку) или вернуть курсор. 0.7 с — компромисс: не «прилипает», но и
    // не исчезает из-под руки.
    leaveTimer.current = window.setTimeout(() => {
      setExpanded(false);
      setCmdOpen(false);
    }, 700);
  }, [pinned]);

  function onEnter() {
    if (settings.passThrough && !pinned) return;
    if (hoverTimer.current) window.clearTimeout(hoverTimer.current);
    hoverTimer.current = window.setTimeout(() => open('hover'), 110);
  }

  function onLeave() {
    if (hoverTimer.current) window.clearTimeout(hoverTimer.current);
    scheduleClose();
  }

  function onPointerDown(e: React.PointerEvent) {
    if (e.button !== 0 || expandedRef.current) return;
    const t = e.target as Element;
    if (t.closest('button, input, a, select, textarea, label')) return;
    // ISLAND_WINDOW: в отдельном окне островок перетаскивается как обычное окно — перемещение
    // начинает сама Windows (демон получает @@island drag), а страница позицию не сдвигает.
    const base = standalone ? { x: 0, y: 0 } : (pos ?? { x: 0, y: 0 });
    dragRef.current = { startX: e.clientX, startY: e.clientY, baseX: base.x, baseY: base.y, moved: false };
  }

  useEffect(() => {
    function onMove(e: PointerEvent) {
      const d = dragRef.current;
      if (!d) return;
      const dx = e.clientX - d.startX;
      const dy = e.clientY - d.startY;
      if (!d.moved && Math.abs(dx) < 6 && Math.abs(dy) < 6) return;
      d.moved = true;
      if (standalone) {
        dragRef.current = null;
        postHost({ t: 'drag' });
        return;
      }
      setPos({ x: d.baseX + dx, y: d.baseY + dy });
    }
    function onUp(e: PointerEvent) {
      const d = dragRef.current;
      dragRef.current = null;
      if (!d) return;
      if (d.moved) {
        if (standalone) return;
        try {
          localStorage.setItem(POS_KEY, `${Math.round(d.baseX + (e.clientX - d.startX))},${Math.round(d.baseY + (e.clientY - d.startY))}`);
        } catch { /* ignore */ }
        return;
      }
      onAck?.();
      onOpenChat?.();
      setTab('chat');
      open('pin');
    }
    window.addEventListener('pointermove', onMove);
    window.addEventListener('pointerup', onUp);
    return () => {
      window.removeEventListener('pointermove', onMove);
      window.removeEventListener('pointerup', onUp);
    };
  }, [onAck, onOpenChat, open, standalone, postHost]);

  function onDrop(e: React.DragEvent) {
    e.preventDefault();
    const list = Array.from(e.dataTransfer.files ?? []);
    if (list.length === 0) return;
    onFilesDropped?.(list);
    // ISLAND_DROP: файл принесли из Проводника — показываем «Полку» и держим островок открытым,
    // чтобы было видно, что файл долетел.
    setTab('shelf');
    open('pin');
  }

  function onFileDragEnter(e: React.DragEvent) {
    // Файл тянут над островком: раскрываем и закрепляем, иначе панель свернётся, пока человек
    // ведёт курсор от Проводника, и бросить файл будет некуда.
    if (Array.from(e.dataTransfer.types ?? []).includes('Files')) {
      open('pin');
      if (!tab.startsWith('shelf')) setTab('shelf');
    }
  }

  const runCommand = useCallback((command: string) => {
    switch (command) {
      case 'chat': setTab('chat'); onOpenChat?.(); break;
      case 'new': onNewChat?.(); break;
      case 'stop': onStop?.(); break;
      case 'shelf': setTab('shelf'); break;
      case 'clips': setTab('clips'); break;
      case 'studio': setTab('studio'); break;
      case 'theme': setSettings((s) => ({ ...s, light: !s.light })); break;
      case 'pass': {
        const enabling = !settings.passThrough;
        setSettings((s) => ({ ...s, passThrough: !s.passThrough }));
        if (enabling) {
          setCards((prev) => [...prev.slice(-1), { id: Date.now(), kind: 'info', title: 'Сквозной режим включён', body: 'Клик проходит сквозь остров. Разбудить: кромка сверху или Alt+Space' }]);
        }
        break;
      }
      case 'hide': setSettings((s) => ({ ...s, autoHide: !s.autoHide })); break;
      case 'reset': setPos(null); try { localStorage.removeItem(POS_KEY); } catch { /* ignore */ } break;
      case 'quit': onQuit?.(); break;
      default: setCards((prev) => [...prev.slice(-1), { id: Date.now(), kind: 'info', title: 'Неизвестная команда', body: command }]);
    }
  }, [onOpenChat, onNewChat, onStop, onQuit, settings.passThrough]);

  // Сквозной режим: после сворачивания остров снова засыпает, если курсор ушёл.
  useEffect(() => {
    if (expanded || !settings.passThrough) return;
    const id = window.setTimeout(() => setPassSuspended(false), 1200);
    return () => window.clearTimeout(id);
  }, [expanded, settings.passThrough]);

  useEffect(() => {
    function onKey(e: KeyboardEvent) {
      if (e.altKey && e.code === 'Space') {
        e.preventDefault();
        open('pin');
        setCmdOpen(true);
        setCmdQuery('');
        window.setTimeout(() => cmdInputRef.current?.focus(), 60);
      }
      if (e.key === 'Escape') {
        setCmdOpen(false);
        setPinned(false);
        setExpanded(false);
      }
    }
    window.addEventListener('keydown', onKey);
    return () => window.removeEventListener('keydown', onKey);
  }, [open]);

  useEffect(() => {
    chatEndRef.current?.scrollIntoView({ block: 'end' });
  }, [messages, streaming, tab]);

  const commands = useMemo(() => [
    { id: 'chat', title: 'Открыть чат', run: () => runCommand('chat') },
    { id: 'new', title: 'Новый чат', run: () => runCommand('new') },
    { id: 'stop', title: 'Остановить ход', run: () => runCommand('stop') },
    { id: 'shelf', title: 'Полка файлов', run: () => runCommand('shelf') },
    { id: 'clips', title: 'История буфера', run: () => runCommand('clips') },
    { id: 'studio', title: 'Мастерская виджетов', run: () => runCommand('studio') },
    { id: 'theme', title: 'Тема острова: светлая/тёмная', run: () => runCommand('theme') },
    { id: 'pass', title: 'Сквозной режим', run: () => runCommand('pass') },
    { id: 'hide', title: 'Автоскрытие', run: () => runCommand('hide') },
    { id: 'reset', title: 'Вернуть остров по центру', run: () => runCommand('reset') },
    { id: 'quit', title: 'Закрыть Conexy', run: () => runCommand('quit') },
  ], [runCommand]);

  const filteredCommands = commands.filter((c) => c.title.toLowerCase().includes(cmdQuery.toLowerCase()));
  const filteredClips = clips.filter((c) => c.text.toLowerCase().includes(clipQuery.toLowerCase()));

  // ── Мастерская: генерация, правка, применение. ──
  async function generate() {
    const prompt = studioPrompt.trim();
    // STUDIO_HINT: кнопка «Создать» больше не выглядит рабочей при пустом поле и «ничего не делает»:
    // поясняем, что нужно описание, и сразу ставим фокус в поле.
    if (!prompt) {
      setStudioHint('Сначала опиши виджет словами — например «таймер-помидор» или «курс BTC»');
      studioInputRef.current?.focus();
      return;
    }
    if (generating) return;
    if (!spendQuota()) return;
    setStudioHint('');
    setGenerating(true);
    setEditorError('');
    try {
      const spec = onGenerateWidget
        ? await onGenerateWidget(prompt, draftWidget ?? undefined, islandModel)
        : await new Promise<WidgetSpec>((res) => window.setTimeout(() => res(generateWidgetLocally(prompt, draftWidget ?? undefined)), 700));
      setDraftWidget(spec);
      setEditorText(JSON.stringify(spec, null, 2));
      // Показываем результат, даже если панель прокручена вниз.
      window.setTimeout(() => {
        try { document.querySelector('.island-studio__preview')?.scrollIntoView({ block: 'nearest' }); } catch { /* ignore */ }
      }, 60);
    } catch (err) {
      setEditorError(String(err));
    } finally {
      setGenerating(false);
    }
  }

  function applyEditor() {
    try {
      const spec = JSON.parse(editorText) as WidgetSpec;
      if (!spec.id || !spec.name) throw new Error('нужны поля id и name');
      setDraftWidget(spec);
      setEditorError('');
    } catch (err) {
      setEditorError(err instanceof Error ? err.message : String(err));
    }
  }

  function commitWidget() {
    if (!draftWidget) return;
    setWidgets((prev) => {
      const i = prev.findIndex((w) => w.id === draftWidget.id);
      const next = i >= 0 ? prev.map((w) => (w.id === draftWidget.id ? { ...draftWidget, enabled: w.enabled } : w)) : [...prev, { ...draftWidget, enabled: true }];
      return next;
    });
    setDraftWidget(null);
    setEditorText('');
    setStudioPrompt('');
    setTab(`w:${draftWidget.id}`);
  }

  function widgetValue(w: WidgetSpec, path: string): string | number {
    return widgetValues[w.id]?.[path] ?? 0;
  }

  function fillTemplate(w: WidgetSpec, text: string): string {
    return text.replace(/\{(\w+)\}/g, (_, key) => String(widgetValue(w, key)));
  }

  function runWidgetAction(w: WidgetSpec, action?: WidgetAction, value?: string) {
    if (!action) return;
    if (onWidgetAction?.(w, action, value) === true) return;
    switch (action.kind) {
      case 'command': runCommand(action.command); break;
      case 'agent': {
        if (!spendQuota()) return;
        const prompt = fillTemplate(w, action.prompt).replace('{value}', value ?? '');
        setTab('chat');
        open('pin');
        onSend?.(prompt, islandModel);
        break;
      }
      case 'url': window.open(action.url, '_blank', 'noopener'); break;
      case 'toast': setCards((prev) => [...prev.slice(-1), { id: Date.now(), kind: 'info', title: action.text }]); break;
      case 'set': {
        setWidgetValues((prev) => {
          const cur = prev[w.id]?.[action.path] ?? 0;
          let next: string | number = action.value;
          if (action.value === 'toggle') next = cur ? 0 : 1;
          else if (typeof action.value === 'string' && action.value.startsWith('now+')) next = Date.now() + Number(action.value.slice(4) || 0);
          return { ...prev, [w.id]: { ...prev[w.id], [action.path]: next } };
        });
        break;
      }
    }
  }

  /** Тело виджета: строки, плитки, прогресс, поле ввода — всё из спеки. */
  function renderWidget(w: WidgetSpec, preview = false): ReactNode {
    const values = widgetValues[w.id] ?? {};
    const ends = Number(values.ends ?? w.pill?.timer ?? 0);
    const left = ends > 0 ? Math.max(0, ends - now) : 0;
    const progress = w.progress ? Math.min(100, Math.max(0, w.progress.value === -1 ? (ends > 0 ? 100 - (left / (25 * 60_000)) * 100 : 0) : w.progress.value)) : null;
    return (
      <div
        className="island-widget"
        style={w.accent ? ({
          ['--island-accent' as string]: safeAccent(w.accent, settings.light),
          ['--island-on-accent' as string]: luminance(safeAccent(w.accent, settings.light)) > 0.45 ? '#000000' : '#ffffff',
        } as React.CSSProperties) : undefined}
      >
        {progress !== null && (
          <div className="island-widget__progress">
            <div className="island-widget__progress-head">
              <span>{w.progress!.label}</span>
              <span>{ends > 0 ? fmtElapsed(left) : `${Math.round(progress)}%`}</span>
            </div>
            <div className="island-widget__bar"><span style={{ width: `${progress}%` }} /></div>
          </div>
        )}
        {w.rows?.map((r, i) => (
          <button key={i} type="button" className="island-row island-row--btn" disabled={!r.action} onClick={() => runWidgetAction(w, r.action)}>
            <span className="island-row__icon"><Icon d={iconOf(r.icon)} size={15} /></span>
            <span className="island-row__text">
              <span className="island-row__title">{fillTemplate(w, r.title)}</span>
              {r.sub && <span className="island-row__sub">{fillTemplate(w, r.sub)}</span>}
            </span>
          </button>
        ))}
        {w.tiles && (
          <div className="island-home__grid">
            {w.tiles.map((t, i) => (
              <button key={i} type="button" className="island-tile" onClick={() => runWidgetAction(w, t.action)}>
                <Icon d={iconOf(t.icon)} size={17} />{t.label}
              </button>
            ))}
          </div>
        )}
        {w.input && (
          <form
            className="island-chat__composer"
            onSubmit={(e) => {
              e.preventDefault();
              const v = widgetInput.trim();
              if (!v) return;
              setWidgetInput('');
              runWidgetAction(w, w.input!.action, v);
            }}
          >
            <div className="island-field island-chat__field">
              <input className="island-field__input" placeholder={w.input.placeholder} value={widgetInput} onChange={(e) => setWidgetInput(e.target.value)} />
            </div>
            <button type="submit" className="island-round-btn" aria-label="Отправить"><Icon d={IC.send} size={15} /></button>
          </form>
        )}
        {w.note && <div className="island-foot">{w.note}</div>}
        {!preview && (
          <div className="island-widget__edit">
            <button type="button" className="island-pill-btn" onClick={() => { setDraftWidget(w); setEditorText(JSON.stringify(w, null, 2)); setStudioPrompt(w.source ?? ''); setTab('studio'); }}>
              Изменить в Мастерской
            </button>
          </div>
        )}
      </div>
    );
  }

  // ── Пилюля: виджет-фаворит занимает место часов, пока агент свободен. ──
  let pillCenter: ReactNode;
  if (phase !== 'idle') {
    if (phase === 'thinking') pillCenter = <span className="island-pill__verb island-shimmer">Размышление</span>;
    else if (phase === 'approval') pillCenter = <span className="island-pill__verb island-pill__verb--warn">Нужно подтверждение</span>;
    else if (phase === 'done') pillCenter = <span className="island-pill__verb island-pill__verb--ok">Готово</span>;
    else if (phase === 'error') pillCenter = <span className="island-pill__verb island-pill__verb--err">Ошибка</span>;
    else pillCenter = <span className="island-pill__verb">{label ?? (phase === 'answering' ? 'Отвечаю' : 'Работаю')}</span>;
  } else if (showFeatured && featured) {
    pillCenter = (
      <span className="island-pill__widget">
        <span className="island-pill__widget-name">{featured.name}</span>
        {featuredLeft > 0
          ? <span className="island-pill__clock">{fmtElapsed(featuredLeft)}</span>
          : featured.pill?.value
            ? <span className="island-pill__clock">{featured.pill.value}</span>
            : null}
      </span>
    );
  } else {
    pillCenter = <span className="island-pill__clock">{clock}</span>;
  }

  const pillWidth = expanded ? 600 : phase === 'idle' ? (showFeatured ? 210 : 168) : phase === 'approval' ? 250 : 236;
  const pillHeight = expanded ? 360 : 40;

  const style: React.CSSProperties = {
    ['--island-scale' as string]: settings.scale,
    ['--island-accent' as string]: accent,
    ['--island-on-accent' as string]: onAccent,
    ['--island-bg' as string]: palette.bg,
    ['--island-fg' as string]: palette.fg,
    ['--island-muted' as string]: palette.muted,
    ['--island-block' as string]: palette.block,
    ['--island-tile' as string]: palette.tile,
    ['--island-tile-hover' as string]: palette.tileHover,
    ['--island-line' as string]: palette.line,
    opacity: daemon ? (expanded ? settings.opacityExpanded : settings.opacityCollapsed) : 0,
    transform: `translate(${pos?.x ?? 0}px, ${pos?.y ?? 0}px) translateY(${autoHidden && !expanded ? '-130%' : '0'})`,
  };

  const cardIcon = (kind: IslandCard['kind']) =>
    kind === 'approval' ? IC.alert : kind === 'done' ? IC.check : kind === 'files' ? IC.file : kind === 'error' ? IC.x : IC.info;

  const activeWidget = tab.startsWith('w:') ? widgets.find((w) => `w:${w.id}` === tab) : undefined;

  return (
    <div
      ref={rootRef}
      className={`island${settings.light ? ' island--light' : ''}${daemon ? '' : ' island--off'}${passActive ? ' island--pass' : ''}${standalone ? ' island--standalone' : ''}`}
      style={style}
      onDragOver={(e) => { e.preventDefault(); onFileDragEnter(e); }}
      onDragEnter={onFileDragEnter}
      onDrop={onDrop}
    >
      {/* Кромка-будильник: в сквозном режиме остров пропускает клики, но наведение на верхнюю
          кромку возвращает его к жизни — юзер никогда не заперт вне настроек. */}
      {settings.passThrough && !expanded && (
        <div
          className="island__wake"
          style={{ width: pillWidth }}
          title="Разбудить остров"
          onMouseEnter={() => {
            if (wakeTimer.current) window.clearTimeout(wakeTimer.current);
            setPassSuspended(true);
            // Кромка не просто будит, а раскрывает: иначе курсор уже внутри пилюли и
            // mouseenter контента не сработает повторно — остров казался бы «залипшим».
            open('hover');
          }}
          onMouseLeave={() => {
            if (expandedRef.current || pinned) return;
            if (wakeTimer.current) window.clearTimeout(wakeTimer.current);
            wakeTimer.current = window.setTimeout(() => setPassSuspended(false), 900);
          }}
          onClick={() => { open('pin'); setTab('home'); }}
        />
      )}
      {/* ISLAND_AA: жидкий силуэт рисует SVG (антиалиасинг); shape-div — только измеритель геометрии.
          Goo-фильтр удалён: его альфа-порог и давал пиксельные края. */}
      <svg ref={liquidSvgRef} className="island__liquid" aria-hidden="true">
        <path ref={liquidPathRef} fill="var(--island-bg)" />
      </svg>
      <div ref={shapeRef} className="island__shape" style={{ width: pillWidth, height: pillHeight, borderRadius: expanded ? 24 : 20 }} />
      <div ref={dropRef} className="island__drop" />

      <div
        className="island__content"
        style={{ width: pillWidth, height: pillHeight }}
        onMouseEnter={onEnter}
        onMouseLeave={onLeave}
        onPointerDown={onPointerDown}
      >
        {!expanded && (
          <div className="island-pill" role="button" tabIndex={0} aria-label="Conexy: открыть">
            <span className={`island-pill__companion island-pill__companion--${phase}`}>
              <Companion svgRef={cloudRef} eyesRef={eyesRef} size={28} />
            </span>
            {pillCenter}
            <span className="island-pill__right">
              {running && <Equalizer />}
              {running && turnStartedAt ? <span className="island-pill__time">{fmtElapsed(elapsed)}</span> : null}
              {badge && (
                <span className="island-pill__badge" title="Нужно подтверждение">
                  {approvals > 0 ? approvals : <Icon d={IC.alert} size={10} />}
                </span>
              )}
            </span>
          </div>
        )}

        {expanded && (
          <div className="island-panel">
            <div className="island-panel__head">
              <div className="island-panel__tabs" role="tablist">
                {TABS.map((t) => (
                  <button
                    key={t.id}
                    type="button"
                    role="tab"
                    aria-selected={tab === t.id}
                    title={t.title}
                    className={`island-panel__tab${tab === t.id ? ' island-panel__tab--on' : ''}`}
                    onClick={() => { setTab(t.id); setCmdOpen(false); }}
                  >
                    <Icon d={t.icon} size={15} />
                    {tab === t.id && <span className="island-panel__tab-label">{t.title}</span>}
                    {t.id === 'shelf' && files.length > 0 && <span className="island-panel__count">{files.length}</span>}
                  </button>
                ))}
                {widgets.filter((w) => w.enabled !== false).map((w) => (
                  <button
                    key={w.id}
                    type="button"
                    role="tab"
                    aria-selected={tab === `w:${w.id}`}
                    title={w.name}
                    className={`island-panel__tab${tab === `w:${w.id}` ? ' island-panel__tab--on' : ''}`}
                    onClick={() => { setTab(`w:${w.id}`); setCmdOpen(false); }}
                  >
                    <Icon d={iconOf(w.icon)} size={15} />
                    {tab === `w:${w.id}` && <span className="island-panel__tab-label">{w.name}</span>}
                  </button>
                ))}
              </div>
              <button type="button" className="island-panel__icon-btn" title="Командная строка (Alt+Space)" onClick={() => { setCmdOpen((v) => !v); window.setTimeout(() => cmdInputRef.current?.focus(), 40); }}>
                <Icon d={IC.cmd} size={15} />
              </button>
              <button type="button" className="island-panel__icon-btn" title="Свернуть остров" onClick={() => { setPinned(false); setExpanded(false); }}>
                <Icon d={IC.collapse} size={15} />
              </button>
            </div>

            {cmdOpen && (
              <div className="island-cmd">
                <div className="island-field">
                  <Icon d={IC.search} size={14} />
                  <input
                    ref={cmdInputRef}
                    className="island-field__input"
                    placeholder="Команда: новый чат, стоп, тема, мастерская…"
                    value={cmdQuery}
                    onChange={(e) => setCmdQuery(e.target.value)}
                    onKeyDown={(e) => {
                      if (e.key === 'Enter' && filteredCommands[0]) {
                        filteredCommands[0].run();
                        setCmdOpen(false);
                      }
                    }}
                  />
                </div>
                <div className="island-cmd__list">
                  {filteredCommands.slice(0, 5).map((c) => (
                    <button key={c.id} type="button" className="island-row island-row--btn" onClick={() => { c.run(); setCmdOpen(false); }}>
                      <span className="island-row__title">{c.title}</span>
                    </button>
                  ))}
                </div>
              </div>
            )}

            <div className="island-panel__body">
              {tab === 'home' && (
                <div className="island-home">
                  <div className="island-cardblock island-home__status">
                    <span className="island-home__phase-icon"><Icon d={phase === 'approval' ? IC.alert : phase === 'done' ? IC.check : phase === 'error' ? IC.x : running ? IC.bolt : IC.home} size={15} /></span>
                    <span className="island-home__phase">
                      {phase === 'idle' ? 'Демон активен, агент свободен'
                        : phase === 'thinking' ? 'Агент размышляет'
                        : phase === 'approval' ? 'Ждёт вашего решения'
                        : phase === 'done' ? 'Ход завершён'
                        : phase === 'error' ? 'Ход завершился ошибкой'
                        : label ?? 'Агент работает'}
                    </span>
                    {model && <span className="island-home__model">{model}</span>}
                  </div>
                  <div className="island-home__grid">
                    <button type="button" className="island-tile" onClick={() => { setTab('chat'); onOpenChat?.(); }}>
                      <Icon d={IC.chat} size={17} />Открыть чат
                    </button>
                    <button type="button" className="island-tile" onClick={() => onNewChat?.()}>
                      <Icon d={IC.plus} size={17} />Новый чат
                    </button>
                    <button type="button" className="island-tile" disabled={!running} onClick={() => onStop?.()}>
                      <Icon d={IC.stop} size={17} />Остановить
                    </button>
                    <button type="button" className="island-tile" onClick={() => setTab('studio')}>
                      <Icon d={IC.wand} size={17} />Мастерская
                    </button>
                  </div>
                  <div className="island-foot">Клик по пилюле — чат · drag пилюли — позиция · Alt+Space — команды</div>
                </div>
              )}

              {tab === 'chat' && (
                <div className="island-chat">
                  <div className="island-chat__feed">
                    {messages.length === 0 && !streaming && (
                      <div className="island-empty">Спросите агента — ответ появится здесь и в большом чате.</div>
                    )}
                    {messages.map((m) => m.role === 'user' ? (
                      <div key={m.id} className="island-chat__msg island-chat__msg--user">{m.text}</div>
                    ) : (
                      // ISLAND_DESKTOP_MOTION: ответ рисуется ТЕМИ ЖЕ компонентами, что визуальный
                      // десктоп: ThinkingStep (шиммер размышления), AssistantContent (сглаженный
                      // стрим + Markdown), StatusLane (живая фаза). Анимации один в один.
                      <div key={m.id} className="island-chat__turn">
                        {m.thinking && (
                          <ThinkingStep text={m.thinking} running={Boolean(m.streaming) && !m.text} startedAt={m.createdAt} />
                        )}
                        <AssistantContent
                          messageId={`island-${m.id}`}
                          createdAt={m.createdAt ?? 0}
                          content={m.text}
                          streaming={Boolean(m.streaming)}
                        />
                        {m.streaming && actionLabel && <StatusLane label={actionLabel} />}
                      </div>
                    ))}
                    {streaming && <div className="island-chat__msg island-chat__msg--agent">{streaming}<span className="island-chat__caret" /></div>}
                    <div ref={chatEndRef} />
                  </div>
                  <form
                    className="island-chat__composer"
                    onSubmit={(e) => {
                      e.preventDefault();
                      const text = draft.trim();
                      if (!text) return;
                      if (!spendQuota()) return;
                      setDraft('');
                      onSend?.(text, islandModel);
                    }}
                  >
                    <div className="island-field island-chat__field">
                      <input className="island-field__input" placeholder="Сообщение агенту…" value={draft} onChange={(e) => setDraft(e.target.value)} />
                    </div>
                    <button type="submit" className="island-round-btn" aria-label="Отправить">
                      <Icon d={IC.send} size={15} />
                    </button>
                  </form>
                </div>
              )}

              {tab === 'chats' && (
                <div className="island-list">
                  {chats.length === 0 && (
                    <div className="island-empty">Чаты островка сохраняются в основном приложении. Здесь их история — клик открывает чат в островке.</div>
                  )}
                  {chats.map((c) => (
                    <div
                      key={c.id}
                      role="button"
                      tabIndex={0}
                      className={`island-row island-row--btn${c.active ? ' island-row--active' : ''}`}
                      onClick={() => onOpenChatInIsland?.(c.id)}
                      onKeyDown={(e) => { if (e.key === 'Enter') onOpenChatInIsland?.(c.id); }}
                    >
                      <span className="island-row__icon"><Icon d={IC.chat} size={15} /></span>
                      <span className="island-row__text">
                        <span className="island-row__title">{c.title}</span>
                        <span className="island-row__sub">{c.preview ? `${c.preview} · ` : ''}{fmtClock(new Date(c.at))}</span>
                      </span>
                      <button
                        type="button"
                        className="island-row__action"
                        title="Открыть в основном приложении"
                        onClick={(e) => { e.stopPropagation(); onOpenChatInApp?.(c.id); }}
                      >
                        <Icon d={IC.home} size={14} />
                      </button>
                    </div>
                  ))}
                  <div className="island-foot">Клик — чат в островке · иконка дома — тот же чат в основном приложении</div>
                </div>
              )}

              {tab === 'shelf' && (
                <div className="island-list">
                  {files.length === 0 && (
                    <div className="island-empty">Бросьте файлы на остров — они подождут здесь, пока вы не отправите их агенту.</div>
                  )}
                  {files.map((f) => (
                    <div key={f.id} className="island-row">
                      <span className="island-row__icon"><Icon d={IC.file} size={15} /></span>
                      <span className="island-row__text">
                        <span className="island-row__title">{f.name}</span>
                        <span className="island-row__sub">{fmtSize(f.size)} · {fmtClock(new Date(f.at))}</span>
                      </span>
                      <button type="button" className="island-row__action" title="Убрать с полки" onClick={() => onRemoveFile?.(f.id)}>
                        <Icon d={IC.trash} size={14} />
                      </button>
                    </div>
                  ))}
                  {files.length > 0 && (
                    <button type="button" className="island-wide-btn" onClick={() => onSendFiles?.()}>
                      Отправить все в чат · {files.length}
                    </button>
                  )}
                  <div className="island-foot">Файлы с полки уходят вложениями нового сообщения</div>
                </div>
              )}

              {tab === 'clips' && (
                <div className="island-list">
                  <div className="island-field">
                    <Icon d={IC.search} size={14} />
                    <input className="island-field__input" placeholder="Поиск по истории" value={clipQuery} onChange={(e) => setClipQuery(e.target.value)} />
                  </div>
                  {filteredClips.length === 0 && <div className="island-empty">Скопированный текст появится здесь.</div>}
                  {filteredClips.map((c) => (
                    <button key={c.id} type="button" className="island-row island-row--btn" onClick={() => onCopyClip?.(c.id)}>
                      <span className="island-row__icon island-row__icon--text">T</span>
                      <span className="island-row__text">
                        <span className="island-row__title">{c.text}</span>
                        <span className="island-row__sub">{fmtClock(new Date(c.at))}</span>
                      </span>
                      <span className="island-row__action"><Icon d={IC.copy} size={14} /></span>
                    </button>
                  ))}
                  <div className="island-foot">Клик — копировать запись в буфер</div>
                </div>
              )}

              {tab === 'studio' && (
                <div className="island-studio">
                  {!draftWidget && (
                    <>
                      <div className="island-field island-studio__prompt">
                        <Icon d={IC.wand} size={14} />
                        <input
                          ref={studioInputRef}
                          className="island-field__input"
                          placeholder="Опиши виджет: «таймер-помидор», «курс BTC», «мои кнопки»…"
                          value={studioPrompt}
                          onChange={(e) => { setStudioPrompt(e.target.value); if (studioHint) setStudioHint(''); }}
                          onKeyDown={(e) => { if (e.key === 'Enter') void generate(); }}
                        />
                        <button type="button" className="island-pill-btn island-pill-btn--primary" disabled={generating || quotaExhausted} onClick={() => void generate()}>
                          {generating ? 'Думаю…' : quotaExhausted ? 'Лимит' : 'Создать'}
                        </button>
                      </div>
                      {studioHint && <div className="island-studio__hint">{studioHint}</div>}
                      {widgets.length === 0 && (
                        <div className="island-empty">Свои виджеты живут в пилюле и вкладках. Опиши словами — ConexyAI соберёт, или правь JSON руками.</div>
                      )}
                      {widgets.map((w) => (
                        <div key={w.id} className="island-row">
                          <span className="island-row__icon"><Icon d={iconOf(w.icon)} size={15} /></span>
                          <span className="island-row__text">
                            <span className="island-row__title">{w.name}</span>
                            <span className="island-row__sub">{w.source ? `из промпта: ${w.source.slice(0, 40)}` : 'свой виджет'}</span>
                          </span>
                          <Switch checked={w.enabled !== false} onChange={(v) => setWidgets((prev) => prev.map((x) => (x.id === w.id ? { ...x, enabled: v } : x)))} />
                          <button type="button" className="island-row__action" title="Править" onClick={() => { setDraftWidget(w); setEditorText(JSON.stringify(w, null, 2)); setStudioPrompt(w.source ?? ''); }}>
                            <Icon d={IC.code} size={14} />
                          </button>
                          <button type="button" className="island-row__action" title="Удалить" onClick={() => setWidgets((prev) => prev.filter((x) => x.id !== w.id))}>
                            <Icon d={IC.trash} size={14} />
                          </button>
                        </div>
                      ))}
                      <div className="island-foot">
                        {islandModel === 'coder' ? 'Coder' : 'Cowork'}
                        {quotaLeft !== null ? ` · квота ${quotaLeft}/${quota!.limit}` : ''}
                        {' · промпт → спека → живой островок'}
                      </div>
                    </>
                  )}
                  {draftWidget && (
                    <>
                      <div className="island-studio__preview">
                        <div className="island-studio__preview-title">Превью · {draftWidget.name}</div>
                        {renderWidget(draftWidget, true)}
                      </div>
                      <textarea
                        className="island-studio__editor"
                        spellCheck={false}
                        value={editorText}
                        onChange={(e) => setEditorText(e.target.value)}
                      />
                      {editorError && <div className="island-studio__error">{editorError}</div>}
                      <div className="island-settings__actions">
                        <button type="button" className="island-pill-btn" onClick={applyEditor}>Применить JSON</button>
                        <button type="button" className="island-pill-btn island-pill-btn--primary" onClick={commitWidget}>На остров</button>
                        <button type="button" className="island-pill-btn" onClick={() => { setDraftWidget(null); setEditorText(''); setEditorError(''); }}>Отмена</button>
                      </div>
                      <div className="island-foot">Правь спеку руками или опиши изменения выше и создай заново — полная свобода</div>
                    </>
                  )}
                </div>
              )}

              {activeWidget && renderWidget(activeWidget)}

              {tab === 'settings' && (
                <div className="island-settings">
                  <div className="island-cardblock">
                    <div className="island-settings__row">
                      <span>Модель острова</span>
                      <span className="island-seg" role="radiogroup" aria-label="Модель острова">
                        {(['coder', 'cowork'] as IslandModel[]).map((m) => (
                          <button
                            key={m}
                            type="button"
                            role="radio"
                            aria-checked={islandModel === m}
                            className={`island-seg__btn${islandModel === m ? ' island-seg__btn--on' : ''}`}
                            onClick={() => onIslandModelChange?.(m)}
                          >
                            {m === 'coder' ? 'Coder' : 'Cowork'}
                          </button>
                        ))}
                      </span>
                    </div>
                    {quota && (
                      <div className="island-settings__row island-settings__row--quota">
                        <span>Квота аккаунта · {quota.used}/{quota.limit}</span>
                        <span className="island-quota"><span style={{ width: `${Math.min(100, (quota.used / Math.max(1, quota.limit)) * 100)}%` }} /></span>
                      </div>
                    )}
                    <div className="island-settings__row"><span>Демон Conexy</span><Switch checked={daemon} onChange={(v) => onDaemonChange?.(v)} /></div>
                    <div className="island-settings__row"><span>Автоскрытие</span><Switch checked={settings.autoHide} onChange={(v) => setSettings((s) => ({ ...s, autoHide: v }))} /></div>
                    <div className="island-settings__row"><span>Сквозной режим</span><Switch checked={settings.passThrough} onChange={(v) => runCommand('pass')} /></div>
                    <div className="island-settings__row"><span>Светлая тема</span><Switch checked={settings.light} onChange={(v) => setSettings((s) => ({ ...s, light: v }))} /></div>
                    <div className="island-settings__row">
                      <span>Размер · {Math.round(settings.scale * 100)}%</span>
                      {/* ISLAND_SCALE_STEP: размер меняется кнопками «−/+», без ползунка. Тащить
                          ползунок мышью внутри окна-островка — источник мерцания: кнопка мыши
                          зажата, а регион окна меняется под курсором. Клик по кнопке меняет размер
                          на 10% ровно и предсказуемо, с плавным transition. */}
                      <span className="island-step">
                        <button
                          type="button"
                          className="island-step__btn"
                          title="Уменьшить"
                          disabled={settings.scale <= 0.8}
                          onClick={() => setSettings((s) => ({ ...s, scale: Math.max(0.8, Math.round((s.scale - 0.1) * 10) / 10) }))}
                        >−</button>
                        <button
                          type="button"
                          className="island-step__btn"
                          title="Увеличить"
                          disabled={settings.scale >= 2}
                          onClick={() => setSettings((s) => ({ ...s, scale: Math.min(2, Math.round((s.scale + 0.1) * 10) / 10) }))}
                        >+</button>
                      </span>
                    </div>
                    <div className="island-settings__row">
                      <span>Прозрачность свёрнутого · {Math.round(settings.opacityCollapsed * 100)}%</span>
                      <input className="island-range" type="range" min={0.3} max={1} step={0.05} value={settings.opacityCollapsed} onChange={(e) => setSettings((s) => ({ ...s, opacityCollapsed: Number(e.target.value) }))} />
                    </div>
                    <div className="island-settings__row">
                      <span>Прозрачность раскрытого · {Math.round(settings.opacityExpanded * 100)}%</span>
                      <input className="island-range" type="range" min={0.3} max={1} step={0.05} value={settings.opacityExpanded} onChange={(e) => setSettings((s) => ({ ...s, opacityExpanded: Number(e.target.value) }))} />
                    </div>
                    <div className="island-settings__row island-settings__row--color">
                      <span>Цвет острова</span>
                      <span className="island-swatches">
                        {ACCENTS.map((c) => (
                          <button
                            key={c}
                            type="button"
                            title={c}
                            className={`island-swatch${settings.accent === c ? ' island-swatch--on' : ''}`}
                            style={{ background: c }}
                            onClick={() => setSettings((s) => ({ ...s, accent: c }))}
                          />
                        ))}
                        <label className="island-swatch island-swatch--custom" title="Свой цвет">
                          <input type="color" value={settings.accent} onChange={(e) => setSettings((s) => ({ ...s, accent: e.target.value }))} />
                          <Icon d={IC.plus} size={12} />
                        </label>
                      </span>
                    </div>
                  </div>
                  <div className="island-settings__actions">
                    <button type="button" className="island-pill-btn" onClick={() => { setPos(null); try { localStorage.removeItem(POS_KEY); } catch { /* ignore */ } }}>По центру</button>
                    <button type="button" className="island-pill-btn" onClick={() => { onAck?.(); onOpenChat?.(); setTab('chat'); }}>Открыть Conexy</button>
                    <button type="button" className="island-pill-btn island-pill-btn--danger" onClick={() => onQuit?.()}>Закрыть Conexy</button>
                  </div>
                </div>
              )}
            </div>
          </div>
        )}
      </div>

      <div className="island-cards">
        {cards.map((c) => (
          <div key={c.id} className={`island-card island-card--${c.kind}`} role="status">
            <span className="island-card__icon"><Icon d={cardIcon(c.kind)} size={14} /></span>
            <span className="island-card__text">
              <span className="island-card__title">{c.title}</span>
              {c.body && <span className="island-card__body">{c.body}</span>}
            </span>
            {c.kind === 'approval' ? (
              <span className="island-card__actions">
                <button type="button" className="island-pill-btn island-pill-btn--primary" onClick={() => { onCardDecision?.(c.id, true); setCards((p) => p.filter((x) => x.id !== c.id)); }}>Разрешить</button>
                <button type="button" className="island-pill-btn" onClick={() => { onCardDecision?.(c.id, false); setCards((p) => p.filter((x) => x.id !== c.id)); }}>Запретить</button>
              </span>
            ) : (
              <button type="button" className="island-card__x" aria-label="Скрыть" onClick={() => { setCards((p) => p.filter((x) => x.id !== c.id)); onCardClose?.(c.id); }}>
                <Icon d={IC.x} size={13} />
              </button>
            )}
            {c.kind !== 'approval' && <span className="island-card__life" />}
          </div>
        ))}
      </div>
    </div>
  );
}