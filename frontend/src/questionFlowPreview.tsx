// QUESTION_FLOW_PREVIEW: живой flow вопроса агента на РЕАЛЬНЫХ компонентах чата без бэкенда:
// ход стримится → вопрос выпадает в док над композером (веб/мобилка/визуальный десктоп) →
// человек отвечает вариантом или своим текстом → карточка сворачивается в историю ответа,
// ход продолжается и артефакт дописывается. Открывается как http://localhost:5173/question-flow.html
import { useRef, useState, type CSSProperties } from 'react';
import ReactDOM from 'react-dom/client';
import './styles/index.css';
import './i18n';
import { applyTheme } from './theme';
import { applyDisplayPrefs } from './utils/displayPrefs';
import { installMotionVars } from './motion/motionConfig';
import { ChatFeed } from './components/ChatFeed';
import { DeviceQuestionDock, DeviceTurnContext } from './components/DeviceTurnExtras';
import type { ChatSession, ChatMessage } from './types/chat';

installMotionVars();
applyTheme('dark');
applyDisplayPrefs();

const THINKING =
  'Смотрю задачу: презентация по ОБЗР с картинками из интернета. Сначала структура слайдов, ' +
  'затем изображения и сборка файла. Формат пользователь не указал — без него нельзя выбрать инструмент.';

const BEFORE_QUESTION = 'Собираю структуру презентации. Уточню один момент, чтобы не переделывать.\n\n';

const ARTIFACT =
  '<conexy_artifact identifier="obzr-deck" type="text/html" title="Предпросмотр слайдов ОБЗР" language="html">' +
  '<!doctype html><html><head><style>body{font-family:sans-serif;margin:24px}h1{font-size:22px}</style></head>' +
  '<body><h1>Основы безопасности жизнедеятельности</h1><p>Слайд 1. Что такое чрезвычайная ситуация</p>' +
  '<p>Слайд 2. Классификация ЧС</p><p>Слайд 3. Правила поведения</p></body></html></conexy_artifact>';

let uid = 1;
const nextId = (p: string) => `${p}${uid++}`;

function seedSession(): ChatSession {
  return {
    id: 'qflow',
    title: 'Как выпадает вопрос агента',
    status: 'Completed',
    model: 'ConexyV1-pro',
    kind: 'chat',
    createdAt: Date.now() - 60_000,
    messages: [
      {
        id: nextId('u'),
        role: 'user',
        content: 'Сделай презентацию по ОБЗР с картинками из интернета.',
        status: 'complete',
        createdAt: Date.now() - 60_000,
      },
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

function Demo() {
  const [session, setSession] = useState<ChatSession>(seedSession);
  const [stage, setStage] = useState<'idle' | 'thinking' | 'question' | 'answer' | 'done'>('idle');
  const timers = useRef<number[]>([]);
  const agentIdRef = useRef<string>('');

  function later(fn: () => void, ms: number) {
    timers.current.push(window.setTimeout(fn, ms));
  }
  function clearTimers() {
    timers.current.forEach((t) => window.clearTimeout(t));
    timers.current = [];
  }
  function patch(id: string, patch: Partial<ChatMessage>) {
    setSession((prev) => ({
      ...prev,
      messages: prev.messages.map((m) => (m.id === id ? { ...m, ...patch } : m)),
    }));
  }

  function startTurn() {
    clearTimers();
    const agentId = nextId('a');
    agentIdRef.current = agentId;
    const agent: ChatMessage = {
      id: agentId,
      role: 'assistant',
      content: '',
      thinking: '',
      status: 'streaming',
      createdAt: Date.now(),
      model: 'ConexyV1-pro',
      taskId: 'qflow-task',
      currentAction: { stage: 'thinking', label: 'Анализирую задачу…' },
    };
    setSession((prev) => ({ ...prev, messages: [...prev.messages, agent] }));
    setStage('thinking');

    let ti = 0;
    const think = () => {
      ti = Math.min(THINKING.length, ti + 14 + Math.floor(Math.random() * 14));
      patch(agentId, { thinking: THINKING.slice(0, ti) });
      if (ti < THINKING.length) later(think, 90 + Math.random() * 120);
      else later(askQuestion, 450);
    };
    later(think, 300);
  }

  // QUESTION_DOCK: событие OnDeviceQuestion — карточка выпадает в док над композером, ход ждёт ответа.
  function askQuestion() {
    const agentId = agentIdRef.current;
    patch(agentId, {
      content: BEFORE_QUESTION,
      currentAction: { stage: 'executing', label: 'Жду вашего ответа…' },
      deviceQuestions: [
        {
          requestId: nextId('q'),
          taskId: 'qflow-task',
          question: 'В каком формате собрать презентацию?',
          options: ['PowerPoint (.pptx)', 'HTML-слайды в артефакте', 'PDF'],
        },
      ],
    });
    setStage('question');
  }

  // Ответ человека (вариант или свой текст) → tool-результат модели, ход продолжается тем же стримом.
  async function answerQuestion(messageId: string, requestId: string, answer: string) {
    setSession((prev) => ({
      ...prev,
      messages: prev.messages.map((m) =>
        m.id === messageId
          ? { ...m, deviceQuestions: (m.deviceQuestions ?? []).map((q) => (q.requestId === requestId ? { ...q, answer } : q)) }
          : m,
      ),
    }));
    setStage('answer');
    const agentId = agentIdRef.current;
    const tail = `\n\nПринято: ${answer}. Показываю HTML-превью слайдов. В этом демо файл не создаётся.\n\n`;
    let ci = 0;
    const stream = () => {
      ci = Math.min(tail.length + ARTIFACT.length, ci + 12 + Math.floor(Math.random() * 16));
      const full = tail + ARTIFACT;
      patch(agentId, { content: BEFORE_QUESTION + full.slice(0, ci), currentAction: null });
      if (ci < full.length) later(stream, 70 + Math.random() * 110);
      else {
        patch(agentId, { status: 'complete' });
        setStage('done');
      }
    };
    later(stream, 350);
  }

  function reset() {
    clearTimers();
    setSession(seedSession());
    setStage('idle');
  }

  const actions = {
    runInSandbox: async () => undefined,
    cancelQueued: async () => undefined,
    answerQuestion,
  };

  return (
    <DeviceTurnContext.Provider value={actions}>
      <div className="app" style={{ paddingTop: 62, paddingBottom: 52, boxSizing: 'border-box' }}>
        <div style={{ flex: 1, minWidth: 0, height: '100%', display: 'flex', flexDirection: 'column' }}>
          <ChatFeed session={session} followStream={false} />

          {/* Док живых вопросов — ровно там, где в реальном чате: над композером, в колонке .app. */}
          <DeviceQuestionDock messages={session.messages} />

          <div style={{ flex: '0 0 auto', padding: '8px 12px calc(10px + env(safe-area-inset-bottom))' }}>
            <div className="inputbar">
              <textarea className="inputbar__textarea" rows={1} placeholder="Сообщение…" />
              <button type="button" className="send-btn" aria-label="Отправить">
                <span style={{ fontSize: 16, lineHeight: 1 }}>➤</span>
              </button>
            </div>
          </div>
        </div>
      </div>

      <div
        style={{
          position: 'fixed', top: 10, left: '50%', transform: 'translateX(-50%)', zIndex: 9999,
          display: 'flex', gap: 8, background: 'rgba(0,0,0,.72)', border: '1px solid rgba(255,255,255,.12)',
          borderRadius: 999, padding: '6px 8px', backdropFilter: 'blur(8px)',
        }}
      >
        {stage === 'idle' || stage === 'done' ? (
          <button type="button" style={{ ...ctrlBtn, background: 'rgba(126,231,135,.18)', borderColor: 'rgba(126,231,135,.45)', color: '#baf7c1' }} onClick={startTurn}>
            Начать ход
          </button>
        ) : (
          <button type="button" style={ctrlBtn} onClick={reset}>Стоп</button>
        )}
        <button type="button" style={ctrlBtn} onClick={reset}>Сброс</button>
      </div>

      <div
        style={{
          position: 'fixed', bottom: 4, width: 'min(96vw, 680px)', maxHeight: 44, overflowY: 'auto', left: '50%', transform: 'translateX(-50%)', zIndex: 9998,
          fontSize: 12, color: 'var(--muted)', background: 'rgba(0,0,0,.6)', padding: '4px 12px',
          borderRadius: 8, whiteSpace: 'normal', textAlign: 'center',
        }}
      >
        {stage === 'idle' && 'Нажмите «Начать ход»: агент дойдёт до вопроса и выпадет в док над композером'}
        {stage === 'thinking' && 'Ход стримится: размышление, затем текст…'}
        {stage === 'question' && 'Вопрос выпал в док: ответьте вариантом или своим текстом — ход ждёт'}
        {stage === 'answer' && 'Ответ ушёл модели tool-результатом: ход продолжается, артефакт дописывается'}
        {stage === 'done' && 'Готово: в ленте свёрнутая строка «Ваш ответ: …», артефакт закрыт'}
      </div>
    </DeviceTurnContext.Provider>
  );
}

ReactDOM.createRoot(document.getElementById('root')!).render(<Demo />);
