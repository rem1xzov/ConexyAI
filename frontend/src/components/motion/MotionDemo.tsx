import { useEffect, useMemo, useState, type ReactNode } from 'react';
import { ChatLayout } from '../ChatLayout';
import { ThinkingStep } from '../ThinkingStep';
import { ActionStepLine, type ActionState } from '../ActionStepLine';
import { StatusLane } from './StatusLane';
import { Spinner } from './Spinner';
import { TextShimmer } from './TextShimmer';
import { DeviceQuestionCards, DeviceQuestionDock, DeviceTurnContext } from '../DeviceTurnExtras';
import type { ChatMessage, DeviceQuestion } from '../../types/chat';

// OPENCODE_MOTION: добавлено 2026-12-07 — живая демонстрация motion-языка opencode на настоящих
// компонентах ConexyAI (harness.html?view=motion). Ничего не мокается кроме времени: те же
// ThinkingStep / ActionStepLine / StatusLane / DeviceQuestionDock, что и в боевой ленте.
const THOUGHT_TEXT =
  'Смотрю структуру проекта: package.json, vite.config.ts и src/components. ' +
  'Лента агента уже хронологическая, значит motion-язык можно навесить на существующие строки, ' +
  'не трогая порядок блоков. Сначала строка размышления: радар вместо лампочки, мерцающий глагол, ' +
  'живой таймер. Потом строки действий: кроссфейд «Читаю → Прочитал» с пружиной ширины. ' +
  'Полоса статуса держит высоту, чтобы лента не прыгала. Вопрос агента уезжает вниз к композеру.';

interface DemoRow {
  id: string;
  kind: 'read_file' | 'command' | 'download' | 'install';
  label: string;
  doneLabel?: string;
  path?: string;
  start: number;
  end: number;
  state: ActionState;
  meta?: string;
  errorLine?: string;
  detail?: string;
}

const ROWS: DemoRow[] = [
  {
    id: 'r1',
    kind: 'read_file',
    label: 'Читаю',
    doneLabel: 'Прочитал',
    path: 'frontend/package.json',
    start: 2500,
    end: 4000,
    state: 'completed',
    detail: '{\n  "name": "conexy-frontend",\n  "scripts": { "dev": "vite" }\n}',
  },
  {
    id: 'r2',
    kind: 'command',
    label: 'npm test',
    start: 4000,
    end: 6500,
    state: 'completed',
    meta: 'exit 0',
    detail: 'PASS src/utils/turnBlocks.test.ts\nTests: 42 passed, 42 total',
  },
  {
    id: 'r3',
    kind: 'download',
    label: 'Скачиваю: Qwen4-35B-A3B-UD-IQ2_XS',
    doneLabel: 'Скачал: Qwen4-35B-A3B-UD-IQ2_XS',
    start: 6500,
    end: 8000,
    state: 'completed',
    meta: '12.9 ГБ',
  },
  {
    id: 'r4',
    kind: 'install',
    label: 'Устанавливаю: llama.cpp',
    doneLabel: 'Установил: llama.cpp',
    start: 8000,
    end: 9000,
    state: 'failed',
    errorLine: 'EOF: transport stream',
  },
];

const QUESTION: DeviceQuestion = {
  requestId: 'demo-question',
  question: 'Качаем 19.9 ГБ и запускаем на грани свопа, или сначала соберём рабочий стек?',
  options: [
    'Качай эти 20 ГБ и настрой как есть — хочу именно эту модель',
    'Сначала поставь llama.cpp и проверь на маленькой модели',
    'Возьми вместо неё UD-IQ2_XXS или модель поменьше под 16 ГБ RAM',
    'Отмени',
  ],
} as DeviceQuestion;

export function MotionDemo({ composer }: { composer: ReactNode }) {
  const [startedAt, setStartedAt] = useState(() => Date.now());
  const [elapsed, setElapsed] = useState(0);
  const [answer, setAnswer] = useState<string | undefined>(undefined);

  useEffect(() => {
    const timer = window.setInterval(() => setElapsed(Date.now() - startedAt), 100);
    return () => window.clearInterval(timer);
  }, [startedAt]);

  // Лента демо короткая: док вопросов отъедает высоту, поэтому держим хвост в поле зрения.
  useEffect(() => {
    const feed = document.querySelector('.feed');
    if (feed) feed.scrollTop = feed.scrollHeight;
  }, [elapsed]);

  // Первые 1.2с — пауза до первого токена: мерцающая строка «Работаю…» (как у всех моделей
  // в MessageBubble), затем живое размышление занимает её место.
  const thinkStart = 1200;
  const thinkingDone = elapsed >= 6000;
  const thoughtChars = Math.max(
    0,
    Math.min(THOUGHT_TEXT.length, Math.floor(((elapsed - thinkStart) / 4800) * THOUGHT_TEXT.length)),
  );
  const lane =
    elapsed < thinkStart
      ? 'Работаю…'
      : elapsed >= 6000 && elapsed < 9500
        ? 'Проверяю изменения (аудитор)…'
        : null;
  const questionLive = elapsed >= 9500 && answer === undefined;

  const messages = useMemo<ChatMessage[]>(
    () => [
      {
        id: 'demo-turn',
        role: 'assistant',
        content: '',
        createdAt: startedAt,
        status: 'complete',
        deviceQuestions: answer !== undefined ? [{ ...QUESTION, answer }] : questionLive ? [QUESTION] : [],
      } as ChatMessage,
    ],
    [answer, questionLive, startedAt],
  );

  const actions = useMemo(
    () => ({
      runInSandbox: async () => undefined,
      cancelQueued: async () => undefined,
      answerQuestion: async (_messageId: string, _requestId: string, value: string) => {
        setAnswer(value);
      },
    }),
    [],
  );

  return (
    <DeviceTurnContext.Provider value={actions}>
      <ChatLayout
        empty={false}
        feed={
          <div className="feed">
            <div className="w-full max-w-3xl mx-auto my-6 px-2">
              <div className="mb-4 flex items-center gap-3 text-[12px] text-[color:var(--muted)]">
                <Spinner width={14} />
                <TextShimmer text="Демонстрация motion-языка opencode" active />
                <button
                  type="button"
                  className="cmd-confirm__btn"
                  onClick={() => {
                    setAnswer(undefined);
                    setElapsed(0);
                    setStartedAt(Date.now());
                  }}
                >
                  Повторить
                </button>
              </div>

              {elapsed >= thinkStart && (
                <ThinkingStep
                  text={THOUGHT_TEXT.slice(0, thoughtChars)}
                  running={!thinkingDone}
                  startedAt={startedAt + thinkStart}
                  durationMs={thinkingDone ? 4800 : undefined}
                />
              )}

              <div className="mt-4 flex flex-col gap-4">
                {ROWS.filter((row) => elapsed >= row.start).map((row) => (
                  <ActionStepLine
                    key={row.id}
                    kind={row.kind}
                    label={row.label}
                    doneLabel={row.doneLabel}
                    path={row.path}
                    state={elapsed >= row.end ? row.state : 'running'}
                    meta={elapsed >= row.end ? row.meta : undefined}
                    errorLine={elapsed >= row.end ? row.errorLine : undefined}
                    detail={row.detail}
                  />
                ))}
              </div>

              <StatusLane label={lane} collapsed={!lane} />

              {/* Отвеченный вопрос остаётся в ленте свёрнутой строкой — как история ответа. */}
              <DeviceQuestionCards message={messages[0]} />
            </div>
          </div>
        }
        composer={
          <>
            {questionLive && <DeviceQuestionDock messages={messages} />}
            {composer}
          </>
        }
      />
    </DeviceTurnContext.Provider>
  );
}