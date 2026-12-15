// STATES_PREVIEW: превью новых состояний на РЕАЛЬНЫХ компонентах без бэкенда и модели:
// живой вопрос агента с вариантами (док над композером), карточка артефакта «создаю /
// не создан / готов», панель артефакта с ошибкой обрыва и маркер «Продолжить» под ответом.
// Открывается как http://localhost:5173/states-preview.html
import { useState } from 'react';
import ReactDOM from 'react-dom/client';
import './styles/index.css';
import './i18n';
import { applyTheme } from './theme';
import { applyDisplayPrefs } from './utils/displayPrefs';
import { installMotionVars } from './motion/motionConfig';
import { splitArtifacts } from './utils/artifacts';
import { ArtifactCard } from './components/artifacts/ArtifactCard';
import { openArtifact, registerMessageArtifacts } from './components/artifacts/store';
import { ArtifactPanelHost } from './components/artifacts/ArtifactPanel';
import { AssistantContent } from './components/artifacts/AssistantContent';
import { DeviceQuestionDock, DeviceQuestionCards, DeviceTurnContext } from './components/DeviceTurnExtras';
import { MessageActions } from './components/MessageActions';
import type { ChatMessage } from './types/chat';

installMotionVars();
applyTheme('dark');
applyDisplayPrefs();

const TRUNCATED = [
  'Собрал презентацию, открывай артефакт:',
  '',
  '<conexy_artifact identifier="obzr-deck" type="text/html" title="Презентация ОБЗР" language="html">',
  '<!doctype html><html><head><style>body{font-family:sans-serif}</style></head>',
  '<body><h1>Основы безопасности</h1><p>Слайд 1. Что такое чрезвычайная ситуация</p>',
  '<p>Слайд 2. Классификация ЧС</p><p>Слайд 3. Правила поведения</p>',
  // закрывающего тега нет: генерация оборвана лимитом вывода
].join('\n');

const COMPLETE = [
  'Готовый артефакт:',
  '',
  '<conexy_artifact identifier="ok-demo" type="text/html" title="Готовое превью" language="html">',
  '<!doctype html><html><body><h1>Готово</h1><p>Артефакт дописан целиком.</p></body></html>',
  '</conexy_artifact>',
].join('\n');

const STREAMING = [
  '<conexy_artifact identifier="live-demo" type="text/html" title="Ещё создаётся" language="html">',
  '<!doctype html><html><body><h1>Пишется…</h1>',
].join('\n');

function assistant(id: string, content: string, status: ChatMessage['status']): ChatMessage {
  return { id, role: 'assistant', content, status, createdAt: Date.now() - 30_000 };
}

// Регистрируем артефакты в сторе панели: оборванный — как interrupted, готовый — как complete.
const truncatedArtifacts = splitArtifacts(TRUNCATED, false).flatMap((s) => (s.kind === 'artifact' ? [s.artifact] : []));
const completeArtifacts = splitArtifacts(COMPLETE, false).flatMap((s) => (s.kind === 'artifact' ? [s.artifact] : []));
const streamingArtifacts = splitArtifacts(STREAMING, true).flatMap((s) => (s.kind === 'artifact' ? [s.artifact] : []));
registerMessageArtifacts('demo-truncated', Date.now() - 30_000, truncatedArtifacts, false);
registerMessageArtifacts('demo-complete', Date.now() - 20_000, completeArtifacts, false);
registerMessageArtifacts('demo-streaming', Date.now() - 10_000, streamingArtifacts, true);

function Section({ title, children }: { title: string; children: React.ReactNode }) {
  return (
    <section style={{ maxWidth: 760, margin: '0 auto', padding: '18px 16px' }}>
      <h2 style={{ color: '#8b93a7', fontSize: 13, textTransform: 'uppercase', letterSpacing: 0.6 }}>{title}</h2>
      {children}
    </section>
  );
}

function App() {
  const [questionMessage, setQuestionMessage] = useState<ChatMessage>(() => ({
    ...assistant('q-msg', 'Уточняю требование перед сборкой презентации.', 'streaming'),
    taskId: 'demo-task',
    deviceQuestions: [
      {
        requestId: 'q-1',
        taskId: 'demo-task',
        question: 'В каком формате собрать презентацию?',
        options: ['PowerPoint (.pptx)', 'HTML-слайды в артефакте', 'PDF'],
      },
    ],
  }));
  const [continued, setContinued] = useState(false);

  const actions = {
    runInSandbox: async () => undefined,
    cancelQueued: async () => undefined,
    answerQuestion: async (messageId: string, requestId: string, answer: string) => {
      setQuestionMessage((m) => ({
        ...m,
        deviceQuestions: (m.deviceQuestions ?? []).map((q) => (q.requestId === requestId ? { ...q, answer } : q)),
      }));
    },
  };

  return (
    <DeviceTurnContext.Provider value={actions}>
      {/* .app — как в реальном приложении: body.artifact-docked сдвигает колонку чата padding'ом,
          и панель артефакта ничего не перекрывает. Док вопросов — в потоке колонки, как над композером. */}
      <div className="app">
        {/* Одна колонка внутри flex-.app, как main в реальном приложении: скроллится сама. */}
        <div style={{ flex: 1, minWidth: 0, height: '100%', overflowY: 'auto', paddingBottom: 300 }}>
        <Section title="1. Вопрос агента: живой док над композером (веб / мобилка / десктоп-окно)">
          <p style={{ color: '#8b93a7', fontSize: 13 }}>
            Раньше вопрос не показывался нигде. Теперь ask_user доступен во всех режимах, карточка приходит
            событием OnDeviceQuestion и переживает перезагрузку. Выберите вариант — карточка свернётся в историю ответа.
          </p>
          <DeviceQuestionCards message={questionMessage} />
        </Section>

        <Section title="2. Карточка артефакта: три состояния">
          <div style={{ display: 'grid', gap: 10 }}>
            <ArtifactCard artifact={streamingArtifacts[0]} entryKey="demo-streaming:0" />
            <ArtifactCard artifact={truncatedArtifacts[0]} entryKey="demo-truncated:0" interrupted />
            <ArtifactCard artifact={completeArtifacts[0]} entryKey="demo-complete:0" />
          </div>
          <p style={{ color: '#8b93a7', fontSize: 13 }}>
            Сверху — «Создаю артефакт…» (поток идёт). middle — ошибка: поток умер, тега нет. Снизу — готов.
            Клик по оборванной карточке открывает панель с черновиком и плашкой ошибки.
          </p>
        </Section>

        <Section title="3. Ответ с оборванным артефактом: маркер ошибки и «Продолжить»">
          <div className="w-full chat-text leading-relaxed">
            <AssistantContent messageId="demo-truncated" createdAt={Date.now() - 30_000} content={TRUNCATED} streaming={false} />
          </div>
          <div className="msg-stopped msg-stopped--error">
            Генерация оборвана на полуслове — артефакт не завершён. Черновик доступен во вкладке «Код»;
            нажмите «Продолжить» под ответом, чтобы дописать.
          </div>
          <MessageActions
            content={TRUNCATED}
            onContinue={() => setContinued(true)}
          />
          {continued && (
            <p style={{ color: '#70ad47', fontSize: 13 }}>
              «Продолжить» отправлено: сервер допишет ответ с места обрыва (assistantPrefix), артефакт закроется.
            </p>
          )}
        </Section>

        <Section title="4. Панель артефакта при ошибке">
          <button
            type="button"
            className="artifact-panel__btn"
            onClick={() => openArtifact('obzr-deck', 'demo-truncated:0')}
          >
            Открыть оборванный артефакт в панели
          </button>
        </Section>
        {/* Док живых вопросов — в потоке колонки .app, липнет к низу экрана как над композером. */}
        <div style={{ position: 'sticky', bottom: 0, background: '#0b0d13', padding: '10px 0' }}>
          <DeviceQuestionDock messages={[questionMessage]} />
        </div>
        </div>
      </div>
      <ArtifactPanelHost />
    </DeviceTurnContext.Provider>
  );
}

ReactDOM.createRoot(document.getElementById('root')!).render(<App />);
