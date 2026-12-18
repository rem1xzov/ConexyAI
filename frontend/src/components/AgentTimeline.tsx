import { useEffect, useState, type ReactNode } from 'react';
import { useTranslation } from 'react-i18next';
import type { TeamAgent, TurnBlock, TurnThoughtBlock, TurnToolBlock } from '../types/chat';
import type { CommandDecisionHandler, ToolActionEvent } from '../types/signalr';
import { WebVerifyCard } from './ChatExtras';
import { ActionStepLine, type ActionKind, type ActionState } from './ActionStepLine';
import { ChevronDownIcon, CpuIcon, GlobeIcon, TerminalIcon } from './Icons';
import { CommandConfirmCard } from './CommandConfirmCard';
import { ThinkingStep } from './ThinkingStep';
import { Spinner } from './motion/Spinner';
import { StatusLane } from './motion/StatusLane';
import { TodoPanel } from './TodoPanel';
import { AssistantContent } from './artifacts/AssistantContent';
import { isTerminalToolStatus, toolEventFromBlock } from '../utils/turnBlocks';
import { isPhoneToolName } from '../utils/phoneTool';
import { collectResults } from '../utils/webResults';
import { WebResultsSheet } from './WebResultsSheet';

// INTERLEAVED_STREAM: переписано 2026-09-24
//
// Раньше лента собиралась из двух независимых наборов — размышления (`steps`) и действия
// (`toolActions`) — и склеивала их по счётчику вызовов, а текст ответа рендерился отдельно, одним
// куском внизу сообщения. Из-за этого короткие реплики модели между инструментами оказывались
// приклеены к финальному ответу, а инструменты висели над текстом вне контекста.
//
// Теперь источник правды — хронологический массив `message.blocks` (см. `utils/turnBlocks`), и
// лента просто рендерит его по порядку: размышление → текст → инструмент → текст → команда → ответ.
// Плоские поля (`steps`, `toolActions`, `content`) продолжают заполняться для остальных
// потребителей — выгрузки, карточек файлов, плана в IDE, — но лента на них больше не опирается.

type Translate = (key: string, options?: Record<string, unknown>) => string;

interface AgentTimelineProps {
  /** Chronological feed of the turn (see `utils/turnBlocks`; `MessageBubble` builds it). */
  blocks: TurnBlock[];
  /** Owns this feed — text blocks go through the artifact-aware renderer under this id. */
  messageId: string;
  createdAt: number;
  /** True while the turn is still running — the last thought block shows a live timer. */
  streaming?: boolean;
  /** Inline decision handler for commands that require approval; omit for a read-only view. */
  onCommandDecision?: CommandDecisionHandler;
  /** Live status shown when no block is currently running. */
  statusPill?: { label: string } | null;
  /** Первый токен финального ответа уже пришёл — только тогда reasoning сворачивается. */
  answerStarted?: boolean;
  /** Opens a path from an action row in the workspace editor. */
  onOpenPath?: (path: string) => void;
  // ORCHESTRA: состав команды — когда задан, вызовы субагентов рисуются строками в общей ленте.
  agents?: TeamAgent[];
}

function stateFrom(event: ToolActionEvent): ActionState {
  if (event.status === 'completed') return 'completed';
  if (event.status === 'failed') return 'failed';
  if (event.status === 'rejected') return 'rejected';
  if (event.status === 'unconfirmed') return 'unconfirmed';
  return 'running';
}

/** Host of a URL ("https://www.example.com/a" -> "example.com"); the raw text when it is not a URL. */
function urlHost(value: string): string {
  try {
    const host = new URL(value).host;
    return host.replace(/^www\./, '') || value;
  } catch {
    return value;
  }
}

interface ActionDescriptor {
  action: ActionKind;
  /** The short line itself, e.g. "Читаю" or "Поиск: StudentsMode". */
  label: string;
  /** OPENCODE_MOTION: finished formulation ("Прочитал") for the running→done title crossfade. */
  doneLabel?: string;
  /** File the action touched, when there is one worth linking. */
  path?: string;
}

// DEVICE_FEED_UI: добавлено 2026-12-07 — для ПК-задач бэкенд раньше присылал только плашку
// статуса, и лента выглядела пустой. Теперь он шлёт обычные ToolAction-события (bash, файлы,
// экран, установка ПО и т.д.), но сырые имена инструментов ничего не говорят пользователю:
// ниже — читаемые строки «что именно сделано» с командой или путём в хвосте.
const WriteFileTools = new Set([
  'file_write',
  'file_write_bytes',
  'file_patch',
  'apply_patch',
  'create_document',
]);

const ReadFileTools = new Set(['file_read', 'file_read_bytes', 'pc_read_file', 'read_document_file']);

/** «Глагол: аргумент», когда аргумент есть; иначе только глагол — без висящего двоеточия. */
function withArg(verb: string, value: string): string {
  return value ? `${verb}: ${value}` : verb;
}

/**
 * Turns a raw tool invocation into the short description the reference feed uses
 * ("Read ConexyAgentRunner.cs" instead of the whole shell line where that is obvious).
 */
function describeAction(event: ToolActionEvent, t: Translate): ActionDescriptor {
  const command = (event.command ?? '').trim();

  if (event.toolName === 'str_replace_editor') {
    const read = command === 'view';
    return {
      action: read ? 'read_file' : 'edit_file',
      label: read ? t('toolPill.readFile') : t('toolPill.editFile'),
      doneLabel: read ? t('toolPill.doneReadFile') : t('toolPill.doneEditFile'),
      path: event.path,
    };
  }

  if (event.toolName === 'search_documents') {
    return { action: 'search', label: `${t('toolPill.searchDocs')}: ${command}` };
  }

  if (event.toolName === 'web_search') {
    return { action: 'web', label: `${t('toolPill.searchWeb')}: ${command}` };
  }

  // DEEP_RESEARCH: добавлено 2026-09-24 — агент читает страницу из выдачи (command = URL);
  // в строке показываем только хост, полный адрес длинный и ничего не добавляет.
  if (event.toolName === 'fetch_web_page') {
    return { action: 'web', label: t('render.toolFetchPage', { host: urlHost(command) }) };
  }

  // CHAT_SEARCH: добавлено 2026-09-24 — поиск по прошлым диалогам пользователя (command = запрос).
  if (event.toolName === 'search_user_chats') {
    return { action: 'search', label: t('render.toolSearchChats', { query: command }) };
  }

  // PHONE_AGENT: инструменты телефона — понятная подпись вместо «phone_xxx …»; аргумент (пакет, путь) — хвостом.
  if (isPhoneToolName(event.toolName)) {
    const base = t(`phoneTool.${event.toolName}`, { defaultValue: event.summary || event.toolName });
    const kind: ActionKind = /^phone_file_(list|mkdir)/.test(event.toolName)
      ? 'list'
      : /^phone_(file_read|image_view|screen_read|screenshot)/.test(event.toolName)
        ? 'read_file'
        : /^phone_(file_(write|copy|move|delete)|set_wallpaper)/.test(event.toolName)
          ? 'edit_file'
          : /^phone_(file_search|gallery|apps_list)/.test(event.toolName)
            ? 'search'
            : 'command';
    return { action: kind, label: command ? `${base}: ${command}` : base };
  }

  if (event.toolName === 'download_file') {
    return {
      action: 'download',
      label: withArg(t('toolPill.download'), command || event.summary || ''),
      doneLabel: withArg(t('toolPill.doneDownload'), command || event.summary || ''),
      path: event.path || undefined,
    };
  }

  if (event.toolName === 'install_software') {
    // command здесь — имя пакета, поэтому в строке видно, что именно ставится.
    return {
      action: 'install',
      label: withArg(t('toolPill.install'), command || event.summary || ''),
      doneLabel: withArg(t('toolPill.doneInstall'), command || event.summary || ''),
    };
  }

  if (event.toolName === 'run_tests') {
    // command у run_tests может быть пустым (тесты гоняются по умолчанию) — тогда подпись из summary.
    return {
      action: 'command',
      label: withArg(t('toolPill.runTests'), command || event.summary || ''),
      doneLabel: withArg(t('toolPill.doneRunTests'), command || event.summary || ''),
    };
  }

  if (event.toolName === 'get_diagnostics') {
    return {
      action: 'command',
      label: withArg(t('toolPill.checkProject'), command || event.summary || ''),
      doneLabel: withArg(t('toolPill.doneCheckProject'), command || event.summary || ''),
    };
  }

  if (WriteFileTools.has(event.toolName)) {
    return {
      action: 'edit_file',
      label: t('toolPill.writeFile'),
      doneLabel: t('toolPill.doneWriteFile'),
      path: event.path || undefined,
    };
  }

  if (ReadFileTools.has(event.toolName)) {
    return {
      action: 'read_file',
      label: t('toolPill.readFile'),
      doneLabel: t('toolPill.doneReadFile'),
      path: event.path || undefined,
    };
  }

  if (event.toolName === 'grep' || event.toolName === 'glob') {
    return { action: 'search', label: withArg(t('toolPill.search'), command) };
  }

  if (event.toolName === 'workspace_list_files' || event.toolName === 'pc_list_dir') {
    return { action: 'list', label: withArg(t('toolPill.listFiles'), command || event.path) };
  }

  if (event.toolName === 'pc_copy_to_project') {
    return { action: 'edit_file', label: withArg(t('toolPill.editFile'), command) };
  }

  // Экран и ПК-манипуляции: сервер уже присылает человеческую подпись в summary
  // («Работаю мышью на ПК…»), команда — только короткий хвост-уточнение. Полный текст
  // computer_type в строку не тянем: сервер его и так обрезает до читаемого вида.
  if (
    event.toolName === 'screen_capture' ||
    event.toolName === 'page_screenshot' ||
    event.toolName.startsWith('window_') ||
    event.toolName.startsWith('computer_')
  ) {
    const base = event.summary || command || event.toolName;
    const short = command && command.length <= 60 ? command : '';
    return { action: 'screen', label: short ? `${base} · ${short}` : base };
  }

  if (event.toolName === 'http_request') {
    return { action: 'web', label: withArg(t('toolPill.request'), command) };
  }

  if (event.toolName === 'bg_start' || event.toolName === 'bg_logs' || event.toolName === 'bg_stop') {
    return { action: 'command', label: withArg(t('toolPill.background'), command) };
  }

  // Локальные MCP-инструменты: осмысленное имя приходит в summary, сырое `local__…` не показываем.
  if (event.toolName.startsWith('local__')) {
    return { action: 'command', label: event.summary || event.toolName };
  }

  // DEVICE_FEED_UI: к bash/terminal_exec добавляем cmd_exec — на ПК команды идут через него,
  // а разбор строки тот же: чтение файла, список, поиск, обычная команда.
  if (event.toolName === 'bash' || event.toolName === 'terminal_exec' || event.toolName === 'cmd_exec') {
    const read = /^(?:cat|head|tail|bat)\s+(?:-[^\s]+\s+)*(\S+)\s*$/.exec(command);
    if (read)
      return {
        action: 'read_file',
        label: t('toolPill.readFile'),
        doneLabel: t('toolPill.doneReadFile'),
        path: read[1],
      };
    if (/^(?:ls|dir|tree)\b/.test(command))
      return { action: 'list', label: `${t('toolPill.listFiles')}: ${command}` };
    if (/^(?:grep|rg|ag|find|fd)\b/.test(command))
      return { action: 'search', label: `${t('toolPill.search')}: ${command}` };
    return { action: 'command', label: command };
  }

  return { action: 'command', label: event.summary || `${event.toolName} ${command}`.trim() };
}

// WEB_GROUP: добавлено 2026-10-21 — поиск и чтение страниц идут пачками по 10–15 шагов подряд, и
// лента превращалась в полотно из «Поиск в интернете: … / Читаю страницу …». Теперь подряд идущие
// веб-шаги собираются в одну строку «Найдено N страниц», которую можно развернуть и увидеть
// каждый запрос и каждую страницу по отдельности.
const WebTools = new Set(['web_search', 'fetch_web_page']);

// OPENCODE_SUBAGENT: блок принадлежит субагенту (не ведущему). Такие блоки не попадают в общие
// группы ленты — они рисуются внутри вызова своего агента.
function isSubagentBlock(block: TurnBlock): boolean {
  return block.type === 'tool' && !!block.agentId && block.agentId !== 'lead';
}

function isWebBlock(block: TurnBlock): block is TurnToolBlock {
  return block.type === 'tool' && !block.actionId && !isSubagentBlock(block) && WebTools.has(block.name);
}

interface WebResearchGroupProps {
  blocks: TurnToolBlock[];
  renderRow: (block: TurnToolBlock) => ReactNode;
}

function WebResearchGroup({ blocks, renderRow }: WebResearchGroupProps) {
  const { t } = useTranslation();
  const [open, setOpen] = useState(false);
  const [sheetOpen, setSheetOpen] = useState(false);
  const events = blocks.map(toolEventFromBlock);
  const pages = events.filter((event) => event.toolName === 'fetch_web_page');
  const searches = events.filter((event) => event.toolName === 'web_search');
  const running = blocks.some((block) => !isTerminalToolStatus(block.status));
  const failed = !running && blocks.some((block) => block.status === 'error' || block.status === 'rejected');
  const hosts = [...new Set(pages.map((event) => urlHost((event.command ?? '').trim())).filter(Boolean))];

  // DEEPSEEK_SEARCH_UI: как в DeepSeek — пока идёт поиск, строка «Поиск <запрос>…» с бегущим бликом и
  // точки под ней; потом «Найдено N веб-страниц ›», которая открывает шторку с источниками.
  const results = collectResults(
    blocks.filter((block) => block.name === 'web_search').map((block) => block.output),
  );
  // STABLE_WEB_FOUND: как только источники появились, строка найденного не должна исчезать
  // на время перехода к ответу и появляться заново в конце.
  if (running && results.length === 0) {
    const lastQuery = [...searches].reverse().find((event) => (event.command ?? '').trim())?.command?.trim();
    const lastPage = [...pages].reverse().find((event) => (event.command ?? '').trim())?.command?.trim();
    const label = lastPage && pages.length >= searches.length
      ? t('webSheet.reading', { host: urlHost(lastPage) })
      : t('webSheet.searching', { query: lastQuery ?? '' });
    return (
      <div className="web-search-live" role="status">
        <span key={label} className="web-search-live__text search-shimmer-text">{label}</span>
        <span className="web-search-live__dots" aria-hidden="true">
          <i /><i /><i />
        </span>
      </div>
    );
  }
  if (results.length > 0) {
    const sourceHosts = [...new Set(results.map((result) => result.host).filter(Boolean))];
    return (
      <>
        <button type="button" className="web-found" onClick={() => setSheetOpen(true)}>
          <span>{t('webSheet.found', { count: results.length })}</span>
          <span className="web-found__favicons" aria-hidden="true">
            {sourceHosts.slice(0, 4).map((host) => (
              <img
                key={host}
                src={`https://www.google.com/s2/favicons?domain=${encodeURIComponent(host)}&sz=32`}
                alt=""
                loading="lazy"
              />
            ))}
          </span>
          <span className="web-found__chevron" aria-hidden="true">›</span>
        </button>
        {sheetOpen && <WebResultsSheet results={results} onClose={() => setSheetOpen(false)} />}
      </>
    );
  }

  const title = pages.length > 0
    ? t('timeline.webPages', { count: pages.length })
    : `${t('toolPill.searchWeb')}: ${searches.length}`;
  const details = [
    searches.length > 0 && pages.length > 0 ? t('timeline.webQueries', { count: searches.length }) : '',
    hosts.length > 0 ? hosts.slice(0, 3).join(', ') + (hosts.length > 3 ? ' …' : '') : '',
  ]
    .filter(Boolean)
    .join(' · ');

  return (
    <div className="web-group">
      <button
        type="button"
        className="web-group__head"
        onClick={() => setOpen((value) => !value)}
        aria-expanded={open}
        title={t('timeline.webExpand')}
      >
        <span className="action-line__icon action-line__icon--web" aria-hidden="true">
          <GlobeIcon size={13} />
        </span>
        <span className="web-group__title">{title}</span>
        {details && <span className="web-group__meta">{details}</span>}
        {running ? (
          <Spinner width={14} />
        ) : failed ? (
          <span className="oc-row__tag">{t('toolAction.failed')}</span>
        ) : null}
        <ChevronDownIcon
          size={12}
          className={`action-line__chevron ${open ? 'action-line__chevron--open' : ''}`}
        />
      </button>
      {open && <div className="web-group__body">{blocks.map(renderRow)}</div>}
    </div>
  );
}

// TOOL_RUN_GROUP: добавлено 2026-12-07 — как в DeepSeek Harness: подряд идущие служебные шаги
// (команды, правки файлов, вызовы инструментов) сворачиваются в одну строку «Выполнение команд…».
// Пока прогон идёт, группа раскрыта — видно, чем агент занят; когда прогон завершился, она
// авто-сворачивается, и лента становится читаемой. Решения по командам (approval) и карточка
// web_verify в группу не попадают никогда: пользователь должен их видеть.
const RunGroupExcluded = new Set(['web_verify']);

function isToolRunBlock(block: TurnBlock): block is TurnToolBlock {
  return (
    block.type === 'tool' &&
    !block.actionId &&
    !isSubagentBlock(block) &&
    !RunGroupExcluded.has(block.name) &&
    !WebTools.has(block.name)
  );
}

interface ToolRunGroupProps {
  blocks: TurnToolBlock[];
  renderRow: (block: TurnToolBlock) => ReactNode;
  /**
   * Прогон — последний элемент ещё идущего хода: ход стримится, и после него появятся новые
   * шаги. Пока это так, группа раскрыта, даже если все её блоки уже завершились (между двумя
   * инструментами статус на мгновение «терминальный», и без этой метки группа схлопывалась бы
   * посреди работы).
   */
  live: boolean;
}

function ToolRunGroup({ blocks, renderRow, live }: ToolRunGroupProps) {
  const { t } = useTranslation();
  // Первый запуск группы: если она уже завершена (например, лента восстановлена из истории),
  // она свёрнута — «по умолчанию всё свёрнуто», как в Harness.
  const running = blocks.some((block) => !isTerminalToolStatus(block.status));
  const [open, setOpen] = useState(live || running);

  // Автосворачивание: прогон завершился и перестал быть хвостом живого хода — группа убирает
  // подробности, и лента успокаивается. Вручную её можно переключить в любой момент.
  useEffect(() => {
    if (!live && !running) setOpen(false);
  }, [live, running]);

  const failed = !running && blocks.some((block) => block.status === 'error' || block.status === 'rejected');
  const unconfirmed = blocks.some((block) => block.status === 'unconfirmed');
  const last = blocks[blocks.length - 1];
  // Пока идёт работа — последняя строка действия как живой статус; после — количество шагов.
  const meta = running
    ? (last ? describeAction(toolEventFromBlock(last), t).label : '')
    : t('timeline.actionsSteps', { count: blocks.length });

  return (
    <div className="tool-run">
      <button
        type="button"
        className="tool-run__head"
        onClick={() => setOpen((value) => !value)}
        aria-expanded={open}
        title={t('timeline.actionsGroup')}
      >
        <span className="tool-run__icon" aria-hidden="true">
          <TerminalIcon size={13} />
        </span>
        <span className="tool-run__title">{t('timeline.actionsGroup')}</span>
        {meta && <span className="tool-run__meta">{meta}</span>}
        {running ? (
          <Spinner width={14} />
        ) : unconfirmed ? (
          <span className="oc-row__tag chat-warn">{t('toolAction.unconfirmed')}</span>
        ) : failed ? (
          <span className="oc-row__tag">{t('toolAction.failed')}</span>
        ) : null}
        <ChevronDownIcon
          size={12}
          className={`action-line__chevron ${open ? 'action-line__chevron--open' : ''}`}
        />
      </button>
      {open && <div className="tool-run__body">{blocks.map(renderRow)}</div>}
    </div>
  );
}

// OPENCODE_SUBAGENT: добавлено 2026-12-08 — вызов субагента рисуется КАК В OPENCODE: компактная
// строка инструмента прямо в общей ленте, на месте первого шага агента (иконка + имя агента +
// задание, спиннер пока идёт, счётчик шагов после). Тело агента скрыто за раскрытием, поэтому
// работа помощников не раздувает ленту и не тянет прокрутку вниз, пока ведущий пишет наверху.
// Пока у агента ещё нет шагов — плашка «Вызываю субагента…» (delegating в opencode).
interface SubagentCallProps {
  agent: TeamAgent;
  blocks: TurnToolBlock[];
  renderBlocks: (list: TurnBlock[]) => ReactNode[];
}

function SubagentCall({ agent, blocks, renderBlocks }: SubagentCallProps) {
  const { t } = useTranslation();
  const [open, setOpen] = useState(false);

  // Команда субагента ждёт решения пользователя — карточку подтверждения нельзя прятать
  // за свёрнутой строкой: вызов раскрывается сам, пока решение не принято.
  const needsDecision = blocks.some((block) => block.status === 'pending_approval');
  useEffect(() => {
    if (needsDecision) setOpen(true);
  }, [needsDecision]);

  const running = blocks.some((block) => !isTerminalToolStatus(block.status));
  const failed = !running && blocks.some((block) => block.status === 'error' || block.status === 'rejected');
  const unconfirmed = blocks.some((block) => block.status === 'unconfirmed');
  const last = blocks[blocks.length - 1];
  // Пока агент работает — его текущее действие видно прямо в строке (как живой статус в opencode).
  const liveLabel = running && last ? describeAction(toolEventFromBlock(last), t).label : '';
  const subtitle = agent.brief || liveLabel || agent.scope.join(', ');

  if (blocks.length === 0) return null;

  return (
    <div className="subagent-call">
      <button
        type="button"
        className="subagent-call__head"
        onClick={() => setOpen((value) => !value)}
        aria-expanded={open}
      >
        <span className="subagent-call__icon" aria-hidden="true">
          <CpuIcon size={13} />
        </span>
        <span className="subagent-call__title">{agent.role}</span>
        {subtitle && <span className="subagent-call__brief">{subtitle}</span>}
        {running ? (
          <Spinner width={14} />
        ) : unconfirmed ? (
          <span className="oc-row__tag chat-warn">{t('toolAction.unconfirmed')}</span>
        ) : failed ? (
          <span className="oc-row__tag">{t('toolAction.failed')}</span>
        ) : (
          <span className="subagent-call__count">{t('timeline.actionsSteps', { count: blocks.length })}</span>
        )}
        <ChevronDownIcon
          size={12}
          className={`action-line__chevron ${open ? 'action-line__chevron--open' : ''}`}
        />
      </button>
      {open && (
        <div className="subagent-call__body">
          {agent.scope.length > 0 && (
            <div className="subagent-call__scope">
              <span className="subagent-call__scope-label">{t('orchestra.scope')}</span>
              {agent.scope.join(', ')}
            </div>
          )}
          {renderBlocks(blocks)}
        </div>
      )}
    </div>
  );
}

// THINKING_ONCE: Claude-style — one "thinking" plate per answer. Agent runs produce a reasoning
// block per phase; left as-is they stack into a column of identical rows. All reasoning is merged
// into the first plate (keeping its place in the chronology), the rest are dropped.
function collapseThoughts(blocks: TurnBlock[]): TurnBlock[] {
  const thoughts = blocks.filter((block): block is TurnThoughtBlock => block.type === 'thought');
  if (thoughts.length <= 1) return blocks;

  const content = thoughts.map((thought) => thought.content.trim()).filter(Boolean).join('\n\n');
  const allClosed = thoughts.every((thought) => thought.durationMs !== undefined);
  // THINKING_TIMER: считаем от первого шага до конца последнего, включая паузы на инструменты
  // (например, веб-поиск) — иначе счётчик «сбрасывался» при каждом новом thought-блоке.
  const firstStartedAt = thoughts[0].startedAt;
  const lastEndedAt = Math.max(
    ...thoughts.map((thought) => thought.startedAt + (thought.durationMs ?? 0)),
  );
  const merged: TurnThoughtBlock = {
    ...thoughts[0],
    content,
    durationMs: allClosed
      ? Math.max(0, lastEndedAt - firstStartedAt)
      : undefined,
  };

  const result: TurnBlock[] = [];
  let placed = false;
  for (const block of blocks) {
    if (block.type !== 'thought') {
      result.push(block);
      continue;
    }
    if (!placed) {
      result.push(merged);
      placed = true;
    }
  }
  return result;
}

export function AgentTimeline({
  blocks,
  messageId,
  createdAt,
  streaming = false,
  onCommandDecision,
  statusPill,
  answerStarted = false,
  onOpenPath,
  agents,
}: AgentTimelineProps) {
  const { t } = useTranslation();

  const feed = collapseThoughts(blocks);

  // ORCHESTRA: состав берём из события AgentTeam, но НЕ зависим от него: если оно не дошло
  // (мобильное переподключение, поздний JoinTask, обрыв сокета), помощников выводим из их же
  // шагов — у каждого tool-блока есть agentId/agentRole. Иначе действия субагентов пропадали бы.
  // ВАЖНО: это НЕ хук — компонент имеет ранний return, и хуки после него ломали бы React (#310).
  const team: TeamAgent[] = (() => {
    const byId = new Map<string, TeamAgent>();
    for (const agent of agents ?? []) byId.set(agent.id, agent);
    for (const block of feed) {
      if (block.type !== 'tool' || !block.agentId || block.agentId === 'lead') continue;
      if (!byId.has(block.agentId)) {
        byId.set(block.agentId, {
          id: block.agentId,
          role: block.agentRole || block.agentId,
          brief: '',
          scope: [],
        });
      }
    }
    return [...byId.values()];
  })();

  if (feed.length === 0 && !statusPill && team.length === 0) return null;

  const lastIndex = feed.length - 1;
  // One "working" indicator at a time: the live status row waits until nothing else is running.
  const somethingRunning = feed.some((block, index) => {
    if (block.type === 'tool') return !isTerminalToolStatus(block.status);
    // A thought counts as running only while it is live; a block left open by a finished
    // turn must not keep the status row hidden forever.
    if (block.type === 'thought') return streaming && block.durationMs === undefined;
    return false;
  });
  const hasThoughtBlock = feed.some((block) => block.type === 'thought');
  // Дублирующую строку статуса под уже показанным «Размышление» не выводим.
  const showStatusRow = Boolean(statusPill) && !somethingRunning && !hasThoughtBlock;

  const renderBlock = (block: TurnBlock, index: number) => {
    switch (block.type) {
      case 'thought':
        return (
          <ThinkingStep
            key={block.id}
            text={block.content}
            startedAt={block.startedAt}
            durationMs={block.durationMs}
            // THINKING_ONCE: the merged plate may sit above later text, so liveness comes from the
            // block itself rather than from being the last item in the feed.
            running={streaming && !answerStarted}
          />
        );

      case 'text':
        return (
          // ARTIFACTS: text goes through the artifact-aware renderer, so a `<conexy_artifact>` tag
          // in an agent's own line becomes a card instead of leaking into the feed as raw markup.
          // The block id scopes this block's artifacts, so two text blocks of one message do not
          // overwrite each other in the panel.
          <div key={block.id} className="agent-feed__text chat-text">
            <AssistantContent
              messageId={`${messageId}#${block.id}`}
              createdAt={createdAt}
              content={block.content}
              // Only the newest text block of a running turn is still being written into.
              streaming={index === lastIndex && streaming}
            />
          </div>
        );

      case 'plan':
        return <TodoPanel key={block.id} todos={block.items} />;

      case 'tool': {
        // A command that went through approval keeps the full terminal card for its whole life —
        // request, decision and output all belong together, and switching it to a compact row the
        // moment it finishes would both lose the card's output panel and jump the feed.
        if (block.actionId) {
          return (
            <CommandConfirmCard
              key={block.id}
              events={[toolEventFromBlock(block)]}
              onDecision={onCommandDecision}
            />
          );
        }

        const event = toolEventFromBlock(block);
        const { action, label, doneLabel, path } = describeAction(event, t);
        const state = stateFrom(event);
        // WEB_VERIFY_UI: проверка сайта в реальном браузере — отдельная карточка с PASS/FAIL,
        // шагами и ошибками JS (как browser verification в Antigravity).
        if (block.name === 'web_verify') {
          return (
            <WebVerifyCard
              key={block.id}
              command={block.command}
              output={block.output}
              summary={block.summary}
              failed={block.status === 'error' || block.status === 'rejected'}
            />
          );
        }
        return (
          <ActionStepLine
            key={block.id}
            kind={action}
            label={label}
            doneLabel={doneLabel}
            path={path}
            onOpenPath={onOpenPath}
            state={state}
            meta={state === 'completed' ? block.summary : undefined}
            errorLine={state === 'failed' ? block.summary : undefined}
            detail={block.output}
          />
        );
      }

      default:
        return null;
    }
  };

  const renderBlocks = (list: TurnBlock[]) => {
    const nodes: ReactNode[] = [];
    // OPENCODE_SUBAGENT: вызов агента рисуется один раз — на месте его первого шага; остальные
    // шаги того же агента живут внутри раскрытия этого вызова.
    const placedAgents = new Set<string>();
    for (let index = 0; index < list.length; index++) {
      const block = list[index];
      if (block.type === 'tool' && isSubagentBlock(block)) {
        const agentId = block.agentId!;
        if (!placedAgents.has(agentId)) {
          placedAgents.add(agentId);
          const agent = team.find((a) => a.id === agentId) ?? {
            id: agentId,
            role: block.agentRole || agentId,
            brief: '',
            scope: [],
          };
          const agentBlocks = list.filter(
            (b): b is TurnToolBlock => b.type === 'tool' && isSubagentBlock(b) && b.agentId === agentId,
          );
          nodes.push(
            <SubagentCall
              key={`subagent-${agentId}`}
              agent={agent}
              blocks={agentBlocks}
              // Внутри вызова шаги рисуются обычными строками/группами: agentId снят, чтобы
              // вложенный проход не строил вызовы заново.
              renderBlocks={(rows) =>
                renderBlocks(rows.map((row) => (row.type === 'tool' ? { ...row, agentId: undefined } : row)))
              }
            />,
          );
        }
        continue;
      }
      if (isWebBlock(block)) {
        let end = index;
        while (end < list.length && isWebBlock(list[end])) end++;
        const run = list.slice(index, end) as TurnToolBlock[];
        // STABLE_WEB_BLOCK: один и тот же компонент и стабильный key на весь run поиска.
        // Раньше при первом web-блоке рисовалась обычная строка, потом подменялась группой —
        // из-за этого плашка «Найдено N» монтировалась заново и мигала.
        nodes.push(
          <WebResearchGroup
            key={`search-sources-${run[0].id}`}
            blocks={run}
            renderRow={(row) => renderBlock(row, index)}
          />,
        );
        index = end - 1;
        continue;
      }
      // TOOL_RUN_GROUP: максимальный прогон подряд идущих служебных шагов — в одну группу.
      // Текст, размышления, план и подтверждения остаются на своих местах в хронологии и
      // разрывают прогон, поэтому группы не «переезжают» через реплики модели.
      if (isToolRunBlock(block)) {
        let end = index;
        while (end < list.length && isToolRunBlock(list[end])) end++;
        const run = list.slice(index, end) as TurnToolBlock[];
        // Одиночное действие не прячем за заголовком: один лишний клик ради одной строки.
        if (run.length === 1) {
          nodes.push(renderBlock(run[0], index));
        } else {
          // live: прогон — хвост ещё идущего хода, поэтому он раскрыт до конца работы.
          nodes.push(
            <ToolRunGroup
              key={`tool-run-${run[0].id}`}
              blocks={run}
              live={streaming && end === list.length}
              renderRow={(row) => renderBlock(row, index)}
            />,
          );
        }
        index = end - 1;
        continue;
      }
      nodes.push(renderBlock(block, index));
    }
    return nodes;
  };

  // OPENCODE_MOTION: полоса статуса держит высоту и мерцает световым окном, а не крутит кружок.
  const statusRow = showStatusRow && statusPill ? <StatusLane label={statusPill.label} /> : null;

  // OPENCODE_SUBAGENT: агенты из состава, ещё не давшие ни одного шага, — плашка «Вызываю
  // субагента…» в конце ленты (delegating в opencode). Как только шаг пришёл, плашку заменяет
  // строка вызова на своём месте в хронологии.
  const startedIds = new Set(
    feed.flatMap((block) => (block.type === 'tool' && isSubagentBlock(block) ? [block.agentId!] : [])),
  );
  const delegating = streaming ? team.filter((agent) => !startedIds.has(agent.id)) : [];

  return (
    <div className="agent-timeline">
      {renderBlocks(feed)}
      {delegating.map((agent) => (
        <div key={`delegating-${agent.id}`} className="subagent-delegating" role="status">
          <Spinner width={14} />
          <span className="subagent-delegating__text">{t('orchestra.delegating', { role: agent.role })}</span>
        </div>
      ))}
      {statusRow}
    </div>
  );
}

/**
 * What the feed already renders, so `MessageBubble` does not repeat it: the reasoning accordion, the
 * top-of-message plan and the standalone answer bubble all step aside once their block is present.
 */
export function feedSummary(blocks: TurnBlock[] | undefined): {
  thoughts: boolean;
  plan: boolean;
  text: boolean;
} {
  const list = blocks ?? [];
  return {
    thoughts: list.some((b) => b.type === 'thought'),
    plan: list.some((b) => b.type === 'plan'),
    text: list.some((b) => b.type === 'text'),
  };
}
