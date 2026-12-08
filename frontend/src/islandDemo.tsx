// ISLAND_DEMO: превью динамического островка до выкатки (не входит в прод-сборку: прод из index.html).
// Показывает полный цикл: чаты островка сохраняются как сессии «основного приложения» (окно слева),
// история внутри островка, открытие чата в приложении, анимации ответа как в визуальном десктопе
// (ThinkingStep + сглаженный стрим AssistantContent), Мастерская, лимиты Coder/Cowork.
import { useEffect, useRef, useState } from 'react';
import ReactDOM from 'react-dom/client';
import './styles/index.css';
import { ConexyIsland, type IslandCard, type IslandClip, type IslandMessage, type IslandPhase, type ShelfFile } from './components/island/ConexyIsland';

const ANSWER =
  'Готово! Я обновил стриминг ответа: текст больше не мерцает, слова не переанимируются при перестройке разметки. ' +
  'Reasoning теперь тоже течёт равномерно, а очередь токенов отпускает их покадрово — один ре-рендер на кадр. ' +
  'Проверил сборку и типы: всё чисто. Могу задеплоить на прод, когда скажешь.';

const THINKING =
  'Пользователь просит плавный стриминг. Смотрю, как сейчас рендерится ответ: Markdown разбивает текст на слова с fade-анимацией, ' +
  'и при каждой перестройке разметки слова перемонтируются — отсюда мерцание. Reasoning пишется в state сразу каждым чанком. ' +
  'План: убрать переанимацию слов, сгладить reasoning, батчить токены по кадрам и поднять потолок ускорения.';

const TOOLS = ['Читаю App.tsx', 'Правлю Markdown.tsx', 'Запускаю тесты: npm run build'];

interface DemoChat {
  id: string;
  title: string;
  at: number;
  messages: IslandMessage[];
}

let uid = 1;

function Demo() {
  const [daemon, setDaemon] = useState(true);
  const [phase, setPhase] = useState<IslandPhase>('idle');
  const [label, setLabel] = useState<string | undefined>();
  const [turnStartedAt, setTurnStartedAt] = useState<number | undefined>();
  const [approvals, setApprovals] = useState(0);
  const [attention, setAttention] = useState(false);
  const [clientFocused, setClientFocused] = useState(false);
  const [card, setCard] = useState<IslandCard | null>(null);
  const [files, setFiles] = useState<ShelfFile[]>([]);
  const [clips, setClips] = useState<IslandClip[]>([]);
  const [auto, setAuto] = useState(false);
  const [islandModel, setIslandModel] = useState<'coder' | 'cowork'>('coder');
  const [quota, setQuota] = useState({ used: 0, limit: 20 });

  // Чаты островка = сессии «основного приложения».
  const [chats, setChats] = useState<DemoChat[]>([]);
  const [activeChatId, setActiveChatId] = useState<string | null>(null);
  const [openedInApp, setOpenedInApp] = useState<string | null>(null);

  const timers = useRef<number[]>([]);
  const decisionRef = useRef<((allow: boolean) => void) | null>(null);
  const autoRef = useRef(auto);
  autoRef.current = auto;
  const activeChatRef = useRef(activeChatId);
  activeChatRef.current = activeChatId;

  function later(fn: () => void, ms: number) {
    timers.current.push(window.setTimeout(fn, ms));
  }

  function clearTimers() {
    timers.current.forEach((t) => window.clearTimeout(t));
    timers.current = [];
  }

  function pushCard(c: Omit<IslandCard, 'id'>) {
    setCard({ ...c, id: uid++ });
  }

  function patchMsg(chatId: string, msgId: number | string, patch: Partial<IslandMessage>) {
    setChats((prev) => prev.map((c) => c.id !== chatId ? c : {
      ...c,
      at: Date.now(),
      messages: c.messages.map((m) => (m.id === msgId ? { ...m, ...patch } : m)),
    }));
  }

  function stop() {
    clearTimers();
    decisionRef.current = null;
    setPhase('idle');
    setLabel(undefined);
    setApprovals(0);
    setTurnStartedAt(undefined);
    const cid = activeChatRef.current;
    if (cid) {
      setChats((prev) => prev.map((c) => c.id !== cid ? c : {
        ...c,
        messages: c.messages.map((m) => (m.streaming ? { ...m, streaming: false } : m)),
      }));
    }
  }

  function runTurn(userText: string) {
    clearTimers();
    // Чат островка: продолжаем активный или создаём новый — он сохраняется в «приложении».
    let chatId = activeChatRef.current;
    const msgUserId = uid++;
    const msgAgentId = uid++;
    if (!chatId || !chats.some((c) => c.id === chatId)) {
      chatId = `chat-${chatId ?? uid++}`;
      const fresh: DemoChat = {
        id: chatId,
        title: userText.slice(0, 42),
        at: Date.now(),
        messages: [
          { id: msgUserId, role: 'user', text: userText },
          { id: msgAgentId, role: 'agent', text: '', thinking: '', streaming: true, createdAt: Date.now() },
        ],
      };
      setChats((prev) => [fresh, ...prev]);
      setActiveChatId(chatId);
      setOpenedInApp(chatId);
    } else {
      setChats((prev) => prev.map((c) => c.id !== chatId ? c : {
        ...c,
        at: Date.now(),
        messages: [
          ...c.messages,
          { id: msgUserId, role: 'user', text: userText },
          { id: msgAgentId, role: 'agent', text: '', thinking: '', streaming: true, createdAt: Date.now() },
        ],
      }));
    }
    const cid = chatId;
    setAttention(false);
    setTurnStartedAt(Date.now());
    setPhase('thinking');
    setLabel(undefined);

    // Reasoning течёт равномерно — ThinkingStep показывает его как в десктопе.
    let ti = 0;
    const thinkStep = () => {
      ti = Math.min(THINKING.length, ti + 4);
      patchMsg(cid, msgAgentId, { thinking: THINKING.slice(0, ti) });
      if (ti < THINKING.length) later(thinkStep, 30);
    };
    thinkStep();

    later(() => setPhase('working'), 2600);
    TOOLS.forEach((tool, i) => later(() => setLabel(tool), 2600 + i * 1400));
    const afterTools = 2600 + TOOLS.length * 1400;

    later(() => {
      setPhase('approval');
      setApprovals(1);
      pushCard({ kind: 'approval', title: 'Агент просит разрешить команду', body: 'npm run build && npm run test' });
      decisionRef.current = (allow: boolean) => {
        decisionRef.current = null;
        setApprovals(0);
        if (!allow) {
          setPhase('error');
          patchMsg(cid, msgAgentId, { streaming: false, text: 'Ход остановлен: команда запрещена.' });
          pushCard({ kind: 'error', title: 'Команда запрещена', body: 'Ход остановлен пользователем' });
          later(() => setPhase('idle'), 2600);
          return;
        }
        setPhase('answering');
        setLabel('Отвечаю');
        let i = 0;
        const step = () => {
          i = Math.min(ANSWER.length, i + 3);
          patchMsg(cid, msgAgentId, { text: ANSWER.slice(0, i) });
          if (i < ANSWER.length) later(step, 24);
          else {
            patchMsg(cid, msgAgentId, { streaming: false });
            setPhase('done');
            setAttention(true);
            pushCard({ kind: 'done', title: 'Агент закончил', body: 'Чат сохранён в основном приложении' });
            later(() => {
              setPhase('idle');
              setTurnStartedAt(undefined);
              if (autoRef.current) later(() => runTurn('Продолжай: следующий шаг плана'), 3500);
            }, 3200);
          }
        };
        step();
      };
      later(() => decisionRef.current?.(true), 9000);
    }, afterTools);
  }

  useEffect(() => () => clearTimers(), []);

  function dropFiles(list: { name: string; size: number }[]) {
    const added: ShelfFile[] = list.map((f) => ({ id: `f${uid++}`, name: f.name, size: f.size, at: Date.now() }));
    setFiles((prev) => [...prev, ...added]);
    pushCard({ kind: 'files', title: `Файлы на полке: ${added.length}`, body: added.map((f) => f.name).join(', ') });
  }

  const activeChat = chats.find((c) => c.id === activeChatId) ?? null;
  const appChat = chats.find((c) => c.id === (openedInApp ?? activeChatId)) ?? null;
  const dockBtn = 'px-3 py-2 rounded-xl text-xs font-medium border border-white/15 bg-white/5 hover:bg-white/15 transition-colors';

  return (
    <div className="min-h-screen relative overflow-hidden" style={{ background: 'radial-gradient(1200px 700px at 70% -10%, #2b3a67 0%, #171a26 45%, #0b0d13 100%)' }}>
      {/* «Основное приложение»: окно слева показывает сохранённые чаты островка. */}
      <div className="absolute left-[6%] top-[20%] w-[44%] h-[56%] rounded-2xl border border-white/10 bg-[#141824]/95 shadow-2xl flex flex-col">
        <div className="flex items-center gap-2 px-4 py-3 border-b border-white/10">
          <span className="w-3 h-3 rounded-full bg-[#ff5f57]" /><span className="w-3 h-3 rounded-full bg-[#febc2e]" /><span className="w-3 h-3 rounded-full bg-[#28c840]" />
          <span className="ml-3 text-xs text-white/50">Conexy — основное приложение · {appChat ? appChat.title : 'чат не открыт'}</span>
        </div>
        <div className="flex-1 min-h-0 overflow-y-auto p-4 space-y-3">
          {!appChat && <div className="text-xs text-white/40">Отправьте сообщение из островка — чат сохранится здесь и откроется в истории.</div>}
          {appChat?.messages.map((m) => (
            <div key={m.id} className={m.role === 'user' ? 'flex justify-end' : ''}>
              <div className={`text-xs leading-relaxed rounded-xl px-3 py-2 max-w-[85%] whitespace-pre-wrap ${m.role === 'user' ? 'bg-white/90 text-black' : 'bg-white/5 text-white/85 border border-white/10'}`}>
                {m.role === 'agent' && m.thinking && !m.text && <div className="text-white/40 italic mb-1">{m.thinking.slice(0, 120)}…</div>}
                {m.text || (m.streaming ? '…' : '')}
              </div>
            </div>
          ))}
        </div>
        <div className="px-4 py-2 border-t border-white/10 text-[10px] text-white/40">
          Чатов сохранено: {chats.length} · откройте любой из вкладки «История» островка (иконка дома)
        </div>
      </div>
      <div className="absolute right-[6%] top-[34%] w-[30%] h-[40%] rounded-2xl border border-white/10 bg-[#10131c]/90 shadow-2xl">
        <div className="flex items-center gap-2 px-4 py-3 border-b border-white/10">
          <span className="w-3 h-3 rounded-full bg-[#ff5f57]" /><span className="w-3 h-3 rounded-full bg-[#febc2e]" /><span className="w-3 h-3 rounded-full bg-[#28c840]" />
          <span className="ml-3 text-xs text-white/50">Терминал</span>
        </div>
        <div className="p-4 font-mono text-[11px] text-emerald-300/70 space-y-1">
          <div>$ npm run build</div>
          <div>✓ 2515 modules transformed</div>
          <div>$ _</div>
        </div>
      </div>

      <ConexyIsland
        daemon={daemon}
        phase={phase}
        label={label}
        actionLabel={label ?? null}
        model={islandModel === 'coder' ? 'conexy-coder' : 'conexy-cowork'}
        turnStartedAt={turnStartedAt}
        approvals={approvals}
        attention={attention}
        clientFocused={clientFocused}
        card={card}
        onCardDecision={(id, allow) => decisionRef.current?.(allow)}
        messages={activeChat?.messages ?? []}
        chats={chats.map((c) => ({
          id: c.id,
          title: c.title,
          at: c.at,
          preview: (c.messages[c.messages.length - 1]?.text ?? '').slice(0, 36),
          active: c.id === activeChatId,
        }))}
        onOpenChatInIsland={(id) => setActiveChatId(id)}
        onOpenChatInApp={(id) => setOpenedInApp(id)}
        onSend={(text) => runTurn(text)}
        onNewChat={() => setActiveChatId(null)}
        onStop={stop}
        onQuit={() => { stop(); setDaemon(false); }}
        onDaemonChange={(on) => { setDaemon(on); if (!on) stop(); }}
        onAck={() => { setAttention(false); setApprovals(0); }}
        onFilesDropped={(list) => dropFiles(list.map((f) => ({ name: f.name, size: f.size })))}
        files={files}
        onRemoveFile={(id) => setFiles((prev) => prev.filter((f) => f.id !== id))}
        onSendFiles={() => {
          const n = files.length;
          setFiles([]);
          runTurn(`Отправил ${n} файл(ов) с полки — посмотри их`);
        }}
        clips={clips}
        onCopyClip={(id) => {
          const clip = clips.find((c) => c.id === id);
          if (!clip) return;
          void navigator.clipboard?.writeText(clip.text).catch(() => undefined);
          pushCard({ kind: 'info', title: 'Скопировано в буфер', body: clip.text.slice(0, 60) });
        }}
        islandModel={islandModel}
        onIslandModelChange={setIslandModel}
        quota={quota}
        onQuotaUse={(n) => setQuota((q) => ({ ...q, used: Math.min(q.limit, q.used + n) }))}
      />

      {/* Пульт демо */}
      <div className="fixed bottom-4 left-1/2 -translate-x-1/2 z-[9500] flex flex-col items-center gap-2 px-4 py-3 rounded-2xl border border-white/15 bg-black/70 backdrop-blur-md text-white max-w-[94vw]">
        <div className="text-[11px] text-white/50 text-center">
          Наведение — раскрыть · клик по пилюле — чат · «История» — сохранённые чаты · иконка дома — открыть в приложении слева
        </div>
        <div className="flex flex-wrap justify-center gap-2">
          <button type="button" className={dockBtn} onClick={() => runTurn('Сделай стриминг плавным, как в opencode')}>Запустить ход</button>
          <button type="button" className={dockBtn} onClick={() => decisionRef.current?.(true)}>Разрешить</button>
          <button type="button" className={dockBtn} onClick={() => decisionRef.current?.(false)}>Запретить</button>
          <button type="button" className={dockBtn} onClick={stop}>Стоп</button>
          <button type="button" className={dockBtn} onClick={() => setActiveChatId(null)}>Новый чат</button>
          <button type="button" className={dockBtn} onClick={() => dropFiles([{ name: 'screenshot.png', size: 482_113 }, { name: 'отчёт.docx', size: 20_480 }])}>Бросить файл</button>
          <button type="button" className={dockBtn} onClick={() => {
            const text = ANSWER.slice(0, 80);
            setClips((prev) => [{ id: uid++, text, at: Date.now() }, ...prev].slice(0, 12));
            void navigator.clipboard?.writeText(text).catch(() => undefined);
          }}>Скопировать текст</button>
          <button type="button" className={dockBtn} onClick={() => setDaemon((v) => !v)}>{daemon ? 'Демон: выкл' : 'Демон: вкл'}</button>
          <button type="button" className={`${dockBtn} ${auto ? '!bg-emerald-500/30 !border-emerald-400/50' : ''}`} onClick={() => {
            setAuto((v) => {
              const next = !v;
              if (next && phase === 'idle') runTurn('Авто-сценарий: шаг плана');
              return next;
            });
          }}>Авто-сценарий</button>
        </div>
      </div>
    </div>
  );
}

ReactDOM.createRoot(document.getElementById('root')!).render(<Demo />);