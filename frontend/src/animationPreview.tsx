// ANIMATION_PREVIEW: превью анимаций на РЕАЛЬНЫХ компонентах (ChatFeed → MessageBubble →
// AssistantContent → useSmoothStream) без бэкенда и модели. Открывается как
// http://localhost:5173/animation-preview.html — сымитирован жизненный цикл хода:
// размышление (скролл следует) → ответ (скролл фиксируется, текст течёт словами).
import { useRef, useState, type CSSProperties } from 'react';
import ReactDOM from 'react-dom/client';
import './styles/index.css';
import './i18n';
import { applyTheme } from './theme';
import { applyDisplayPrefs } from './utils/displayPrefs';
import { installMotionVars } from './motion/motionConfig';
import { ChatFeed } from './components/ChatFeed';
import type { ChatSession, ChatMessage } from './types/chat';

installMotionVars();
applyTheme('dark');
applyDisplayPrefs();

// Достаточно длинное размышление, чтобы на телефоне оно переполнило экран — тогда видно,
// как лента плавно следует за ним вниз.
const THINKING = [
  'Смотрю на текущую логику скролла в ChatFeed. Сейчас экран жёстко прилипает к нижнему краю на каждый токен — это дёргает ленту при стриминге.',
  'Проверяю фазы хода: пока модель рассуждает, нужно мягко следовать за текстом; как только начинается сам ответ, вид должен зафиксироваться на его начале и больше не тянуть вниз.',
  'Смотрю вывод текста: посимвольная печать заставляет каждую перенесённую строку переползать. План — выводить текст целыми словами с плавным появлением, а скролл вести только в фазе размышления.',
  'Ещё надо убрать дублирующую плашку статуса: живое размышление уже показано строкой «Размышление», вторая строка «Анализирую…» под ней не нужна.',
].join(' ');

const ANSWER = [
  'Готово — вот что изменилось и почему теперь это работает плавно.',
  '',
  '## 1. Скролл как в DeepSeek',
  'Пока модель размышляет — лента мягко следует за текстом с отступом снизу. Как только начинается ответ, экран один раз доводится до начала ответа и фиксируется: длинный текст печатается ниже и не утягивает пользователя вниз.',
  '',
  '## 2. Плавный вывод текста',
  'Текст дописывается целыми словами, а не посимвольно, поэтому перенесённые строки не переползают и не дёргаются. Новое слово появляется с мягким проявлением.',
  '',
  '## 3. Один статус размышления',
  'Во время размышления показывается только строка «Размышление», без второй плашки «Анализирую…» под ней.',
  '',
  '## 4. Поле ввода без свечения',
  'Кликните в поле внизу — в фокусе оно остаётся плоским, без акцентной рамки и glow.',
  '',
  'Пример кода:',
  '```ts',
  'const revealEnd = (text, currentLen, budget) => {',
  '  let end = currentLen + budget;',
  '  while (end < text.length && !/\\s/.test(text[end])) end += 1;',
  '  return end;',
  '};',
  '```',
].join('\n');

let uid = 1;
const nextId = (p: string) => `${p}${uid++}`;

function userMsg(text: string): ChatMessage {
  return { id: nextId('u'), role: 'user', content: text, status: 'complete', createdAt: Date.now() - 60_000 };
}

function assistantMsg(text: string): ChatMessage {
  return {
    id: nextId('a'),
    role: 'assistant',
    content: text,
    status: 'complete',
    createdAt: Date.now() - 60_000,
    model: 'ConexyV1-pro',
  };
}

function seedSession(): ChatSession {
  return {
    id: 'preview',
    title: 'Превью анимаций',
    status: 'Completed',
    model: 'ConexyV1-pro',
    kind: 'chat',
    createdAt: Date.now() - 5 * 60_000,
    messages: [
      userMsg('Покажи, как теперь работает скролл и вывод текста.'),
      assistantMsg('Нажми «Начать ход» вверху — я сымитирую полный ход: сначала размышление (лента будет следовать), потом ответ (лента зафиксируется, текст будет течь вниз).'),
    ],
  };
}

const ctrlBtn: CSSProperties = {
  padding: '7px 14px',
  borderRadius: 999,
  fontSize: 13,
  fontWeight: 600,
  border: '1px solid rgba(255,255,255,.16)',
  background: 'rgba(255,255,255,.06)',
  color: '#e8eaf0',
  cursor: 'pointer',
};

const ctrlBtnAccent: CSSProperties = {
  ...ctrlBtn,
  background: 'rgba(126,231,135,.18)',
  borderColor: 'rgba(126,231,135,.45)',
  color: '#baf7c1',
};

function Demo() {
  const [session, setSession] = useState<ChatSession>(seedSession);
  const [running, setRunning] = useState(false);
  const [stage, setStage] = useState<'idle' | 'thinking' | 'answer' | 'done'>('idle');
  const timers = useRef<number[]>([]);

  function clearTimers() {
    timers.current.forEach((t) => window.clearTimeout(t));
    timers.current = [];
  }

  function later(fn: () => void, ms: number) {
    timers.current.push(window.setTimeout(fn, ms));
  }

  function patchAssistant(id: string, patch: Partial<ChatMessage>) {
    setSession((prev) => ({
      ...prev,
      messages: prev.messages.map((m) => (m.id === id ? { ...m, ...patch } : m)),
    }));
  }

  function startTurn() {
    clearTimers();
    const agentId = nextId('a');
    const user: ChatMessage = {
      id: nextId('u'),
      role: 'user',
      content: 'Разбери, как устроен плавный скролл и вывод текста, с примером кода.',
      status: 'complete',
      createdAt: Date.now(),
    };
    const agent: ChatMessage = {
      id: agentId,
      role: 'assistant',
      content: '',
      thinking: '',
      status: 'streaming',
      createdAt: Date.now(),
      model: 'ConexyV1-pro',
      // Во время размышления бэкенд шлёт текущее действие — оно НЕ должно дублировать «Размышление».
      currentAction: { stage: 'thinking', label: 'Анализирую задачу и архитектуру…' },
    };
    setSession((prev) => ({ ...prev, messages: [...prev.messages, user, agent] }));
    setRunning(true);
    setStage('thinking');

    // Фаза 1: размышление растёт неровными чанками (content пустой → лента следует).
    let ti = 0;
    const think = () => {
      ti = Math.min(THINKING.length, ti + 18 + Math.floor(Math.random() * 18));
      patchAssistant(agentId, { thinking: THINKING.slice(0, ti) });
      if (ti < THINKING.length) {
        later(think, 110 + Math.random() * 170);
      } else {
        // Размышление закончилось — начинается ответ.
        later(() => {
          patchAssistant(agentId, { currentAction: null });
          setStage('answer');
          let ci = 0;
          const stream = () => {
            ci = Math.min(ANSWER.length, ci + 10 + Math.floor(Math.random() * 18));
            patchAssistant(agentId, { content: ANSWER.slice(0, ci) });
            if (ci < ANSWER.length) {
              later(stream, 90 + Math.random() * 220);
            } else {
              patchAssistant(agentId, { status: 'complete' });
              setRunning(false);
              setStage('done');
            }
          };
          stream();
        }, 500);
      }
    };
    later(think, 350);
  }

  function stopTurn() {
    clearTimers();
    setRunning(false);
    setStage('idle');
    setSession((prev) => {
      const msgs = [...prev.messages];
      const last = msgs[msgs.length - 1];
      if (last && last.status === 'streaming') msgs[msgs.length - 1] = { ...last, status: 'stopped' };
      return { ...prev, messages: msgs };
    });
  }

  function reset() {
    clearTimers();
    setRunning(false);
    setStage('idle');
    setSession(seedSession());
  }

  return (
    <div style={{ paddingTop: 62, paddingBottom: 52, boxSizing: 'border-box', height: '100dvh', display: 'flex', flexDirection: 'column', background: 'var(--bg-main)' }}>
      <ChatFeed session={session} followStream={false} />

      {/* Лёгкий композер: в фокусе поле плоское, без акцентной рамки/свечения. */}
      <div style={{ flex: '0 0 auto', padding: '8px 12px calc(10px + env(safe-area-inset-bottom))' }}>
        <div className="inputbar">
          <textarea
            className="inputbar__textarea"
            rows={1}
            placeholder="Сообщение… (кликните — в фокусе без свечения)"
          />
          <button type="button" className="send-btn" aria-label="Отправить">
            <span style={{ fontSize: 16, lineHeight: 1 }}>➤</span>
          </button>
        </div>
      </div>

      {/* Пульт */}
      <div
        style={{
          position: 'fixed', top: 10, left: '50%', transform: 'translateX(-50%)', zIndex: 9999,
          display: 'flex', gap: 8, background: 'rgba(0,0,0,.72)', border: '1px solid rgba(255,255,255,.12)',
          borderRadius: 999, padding: '6px 8px', backdropFilter: 'blur(8px)',
        }}
      >
        {!running ? (
          <button type="button" style={ctrlBtnAccent} onClick={startTurn}>Начать ход</button>
        ) : (
          <button type="button" style={ctrlBtn} onClick={stopTurn}>Стоп</button>
        )}
        <button type="button" style={ctrlBtn} onClick={reset}>Сброс</button>
      </div>

      {/* Подсказка о текущей фазе */}
      <div
        style={{
          position: 'fixed', bottom: 4, width: 'min(96vw, 680px)', maxHeight: 44, overflowY: 'auto', left: '50%', transform: 'translateX(-50%)', zIndex: 9999,
          fontSize: 12, color: 'var(--muted)', background: 'rgba(0,0,0,.6)', padding: '4px 12px',
          borderRadius: 8, whiteSpace: 'normal', textAlign: 'center',
        }}
      >
        {stage === 'thinking' && 'Размышление: лента плавно следует вниз (прокрутите вверх — следование остановится)'}
        {stage === 'answer' && 'Ответ: лента зафиксирована, текст течёт словами ниже'}
        {stage === 'done' && 'Готово. Нажмите «Начать ход» ещё раз или «Сброс»'}
        {stage === 'idle' && 'Нажмите «Начать ход», чтобы увидеть скролл и вывод текста'}
      </div>
    </div>
  );
}

ReactDOM.createRoot(document.getElementById('root')!).render(<Demo />);
