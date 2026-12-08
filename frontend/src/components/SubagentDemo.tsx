// SUBAGENT_DEMO: временная витрина нового вида вызовов субагентов (harness.html?view=subagents).
// Не входит в production-сборку: рендерит настоящий AgentTimeline с настоящими стилями на мок-блоках,
// повторяющих сценарий «Xray-мод + Embeddium»: ведущий пишет наверху, помощники работают строками.
import type { ReactNode } from 'react';
import { ChatLayout } from './ChatLayout';
import { AgentTimeline } from './AgentTimeline';
import type { TeamAgent, TurnBlock, TurnToolBlock, TurnToolStatus } from '../types/chat';

const now = Date.now();

function tool(
  id: string,
  agentId: string,
  agentRole: string,
  name: string,
  status: TurnToolStatus,
  extra: Partial<TurnToolBlock> = {},
): TurnToolBlock {
  return {
    id,
    type: 'tool',
    toolCallId: `${name}|${extra.path ?? ''}|${extra.command ?? ''}`,
    name,
    command: '',
    path: '',
    status,
    agentId,
    agentRole,
    ...extra,
  };
}

const TEAM: TeamAgent[] = [
  {
    id: 'agent-2',
    role: 'backend',
    brief: 'Добавить поддержку Embeddium (Sodium-форк) в xray-1.20.1',
    scope: ['xray-1.20.1/src/main/java/com/conexy/xray/compat', 'xray-1.20.1/src/main/java/com/conexy/xray/mixin'],
  },
  {
    id: 'agent-3',
    role: 'qa',
    brief: 'Проверить результат работы backend-агента: только чтение и проверки',
    scope: ['_tmp/qa'],
  },
  { id: 'agent-4', role: 'frontend', brief: 'Обновить конфиг и ресурсы мода', scope: [] },
];

const leadThought: TurnBlock = {
  id: 'thought-1',
  type: 'thought',
  content:
    'Задача делится на независимые части: совместимость с Embeddium в коде мода и проверка сборки. ' +
    'Отдам backend-агенту правки compat/mixin, qa-агенту — прогон проверок, себе оставлю координацию и итоговый отчёт.',
  startedAt: now - 90_000,
  durationMs: 7_000,
};

const leadText: TurnBlock = {
  id: 'text-1',
  type: 'text',
  content: 'Разделю работу между помощниками: **backend** добавит совместимость с Embeddium, **qa** проверит результат сборки.',
};

// Живой ход: backend ещё собирает проект, qa уже закончил, frontend только вызывается.
const liveBlocks: TurnBlock[] = [
  leadThought,
  leadText,
  tool('b1', 'agent-2', 'backend', 'file_read', 'success', { path: 'xray-1.20.1/build.gradle', summary: 'build.gradle' }),
  tool('b2', 'agent-2', 'backend', 'grep', 'success', { command: 'renderModel', summary: '3 совпадения' }),
  tool('b3', 'agent-2', 'backend', 'file_write', 'success', { path: 'xray-1.20.1/src/main/java/com/conexy/xray/compat/EmbeddiumCompat.java', summary: '+228 строк' }),
  tool('b4', 'agent-2', 'backend', 'file_patch', 'success', { path: 'xray-1.20.1/src/main/resources/xray.mixins.json', summary: '+2 −1' }),
  tool('b5', 'agent-2', 'backend', 'bash', 'running', { command: 'gradlew build --no-daemon', description: 'Собрать мод с новой совместимостью' }),
  tool('q1', 'agent-3', 'qa', 'file_read', 'success', { path: 'xray-1.20.1/src/main/java/com/conexy/xray/compat/EmbeddiumCompat.java', summary: 'EmbeddiumCompat.java' }),
  tool('q2', 'agent-3', 'qa', 'bash', 'success', { command: 'gradlew test', summary: 'exit 0', output: 'BUILD SUCCESSFUL in 41s\n12 actionable tasks: 12 executed' }),
  tool('q3', 'agent-3', 'qa', 'run_tests', 'success', { summary: '42 passed' }),
];

// Завершённый ход: строки свернуты со счётчиком шагов; у qa один шаг упал — тег «Ошибка».
const doneBlocks: TurnBlock[] = [
  leadThought,
  leadText,
  ...liveBlocks.slice(2, 6).map((b) => ({ ...(b as TurnToolBlock), status: 'success' as const })),
  tool('b5', 'agent-2', 'backend', 'bash', 'success', { command: 'gradlew build --no-daemon', summary: 'BUILD SUCCESSFUL in 1m 12s' }),
  tool('q1', 'agent-3', 'qa', 'file_read', 'success', { path: 'xray-1.20.1/src/main/java/com/conexy/xray/compat/EmbeddiumCompat.java', summary: 'EmbeddiumCompat.java' }),
  tool('q2', 'agent-3', 'qa', 'bash', 'success', { command: 'gradlew test', summary: 'exit 0' }),
  tool('q3', 'agent-3', 'qa', 'run_tests', 'error', { summary: 'Mixin apply failed: EmbeddiumBlockRendererMixin' }),
  {
    id: 'text-final',
    type: 'text',
    content:
      'Готово. Совместимость с Embeddium добавлена: `EmbeddiumCompat.java` и миксин рендера блоков. Сборка проходит; qa нашёл одну ошибку применения миксина — подробности в его шагах.',
  },
];

function Section({ title, children }: { title: string; children: ReactNode }) {
  return (
    <div className="w-full max-w-3xl mx-auto my-6 px-2">
      <div className="mb-2 text-[12px] font-semibold text-[color:var(--muted)]">{title}</div>
      {children}
    </div>
  );
}

export function SubagentDemo({ composer }: { composer: ReactNode }) {
  return (
    <ChatLayout
      empty={false}
      feed={
        <div className="feed">
          <div className="w-full max-w-3xl mx-auto my-4 flex flex-col items-end px-2">
            <div className="user-bubble chat-surface rounded-2xl px-4 py-2.5 shadow-sm w-fit max-w-[85%]">
              <div className="whitespace-pre-wrap text-base leading-relaxed break-words">
                Сделай xray-мод для Minecraft 1.20.1 с поддержкой Embeddium
              </div>
            </div>
          </div>

          <Section title="Пока идёт работа — помощники свёрнуты в строки, лента не тянет вниз">
            <AgentTimeline
              blocks={liveBlocks}
              messageId="demo-live"
              createdAt={now - 90_000}
              streaming
              agents={TEAM}
              answerStarted
            />
          </Section>

          <Section title="Ход завершён — счётчики шагов, ошибка видна тегом">
            <AgentTimeline
              blocks={doneBlocks}
              messageId="demo-done"
              createdAt={now - 90_000}
              agents={TEAM}
            />
          </Section>
        </div>
      }
      composer={composer}
    />
  );
}