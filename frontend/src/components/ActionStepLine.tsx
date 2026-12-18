import { memo, useState } from 'react';
import { useTranslation } from 'react-i18next';
import {
  ChevronDownIcon,
  CpuIcon,
  DownloadIcon,
  EditIcon,
  FileIcon,
  FolderIcon,
  MonitorIcon,
  SearchIcon,
  TerminalIcon,
  GlobeIcon,
} from './Icons';
import { Spinner } from './motion/Spinner';
import { ToolStatusTitle } from './motion/ToolStatusTitle';

// OPENCODE_MOTION: переписано 2026-12-07 — строка действия как в ленте opencode:
// слева радар пока работает / приглушённая иконка инструмента после, заголовок живёт
// кроссфейдом глагола («Читаю …» → «Прочитал …») с пружиной ширины, справа приглушённый
// итог. Зелёных галочек и розовых кружков нет: завершение видно по статичному тексту и иконке,
// ошибка — тегом «Ошибка», как failed-строка opencode. Раскрытие вывода — шевроном в конце.
// Голова строки — div с onClick (внутри живут кнопки пути и шеврона: button в button недопустим).
export type ActionKind =
  | 'search'
  | 'read_file'
  | 'edit_file'
  | 'list'
  | 'web'
  | 'command'
  | 'download'
  | 'install'
  | 'screen';

export type ActionState = 'running' | 'completed' | 'failed' | 'rejected' | 'unconfirmed';

interface ActionStepLineProps {
  kind: ActionKind;
  /** Verb/description shown while running, e.g. "Читаю". */
  label: string;
  /** Finished formulation of the same line, e.g. "Прочитал"; falls back to `label`. */
  doneLabel?: string;
  /** File the action touched — rendered as a link when `onOpenPath` can open it. */
  path?: string;
  /** Opens the path in the workspace editor; without it the path stays plain (but still visible). */
  onOpenPath?: (path: string) => void;
  state: ActionState;
  /** Muted result summary shown at the right (exit code, "готово" etc.). */
  meta?: string;
  /** Error text shown at the right instead of `meta`. */
  errorLine?: string;
  /** Output body — when present the line gains a chevron that reveals it in place. */
  detail?: string;
}

const ICON_SIZE = 13;

function iconFor(kind: ActionKind) {
  switch (kind) {
    case 'search':
      return <SearchIcon size={ICON_SIZE} />;
    case 'read_file':
      return <FileIcon size={ICON_SIZE} />;
    case 'edit_file':
      return <EditIcon size={ICON_SIZE} />;
    case 'list':
      return <FolderIcon size={ICON_SIZE} />;
    case 'web':
      return <GlobeIcon size={ICON_SIZE} />;
    case 'download':
      return <DownloadIcon size={ICON_SIZE} />;
    case 'install':
      return <CpuIcon size={ICON_SIZE} />;
    case 'screen':
      return <MonitorIcon size={ICON_SIZE} />;
    case 'command':
    default:
      return <TerminalIcon size={ICON_SIZE} />;
  }
}

// MOBILE_PAINT: строка инструмента перерисовывается на каждый кадр стрима только потому, что её
// пересоздаёт родитель. Пропсы здесь — примитивы (блок не менялся), поэтому memo убирает
// десятки лишних перерисовок в ленте из сотни шагов.
export const ActionStepLine = memo(function ActionStepLine({
  kind,
  label,
  doneLabel,
  path,
  onOpenPath,
  state,
  meta,
  errorLine,
  detail,
}: ActionStepLineProps) {
  const { t } = useTranslation();
  const [open, setOpen] = useState(false);
  const expandable = Boolean(detail);
  const running = state === 'running';

  const head = (
    <>
      <span className="oc-row__icon" aria-hidden="true">
        {running ? <Spinner width={14} /> : iconFor(kind)}
      </span>

      <span className="oc-row__title">
        <ToolStatusTitle active={running} activeText={label} doneText={state === 'unconfirmed' ? label : doneLabel ?? label} />
        {path &&
          (onOpenPath ? (
            <button
              type="button"
              className="oc-row__path"
              onClick={(e) => {
                e.stopPropagation();
                onOpenPath(path);
              }}
              title={path}
            >
              {path}
            </button>
          ) : (
            <span className="oc-row__path" title={path}>
              {path}
            </span>
          ))}
      </span>

      {(state === 'failed' || state === 'rejected') && (
        <span className="oc-row__tag">
          {t(state === 'failed' ? 'toolAction.failed' : 'toolAction.rejected')}
        </span>
      )}

      {state === 'unconfirmed' && (
        <span className="oc-row__tag chat-warn">{t('toolAction.unconfirmed')}</span>
      )}

      {errorLine ? (
        <span className="oc-row__meta oc-row__meta--error" title={errorLine}>
          {errorLine}
        </span>
      ) : (
        meta && <span className="oc-row__meta">{meta}</span>
      )}

      {expandable && (
        <button
          type="button"
          className="oc-row__toggle"
          onClick={(e) => {
            e.stopPropagation();
            setOpen((v) => !v);
          }}
          aria-expanded={open}
          aria-label={t('timeline.toggleOutput')}
        >
          <ChevronDownIcon
            size={12}
            className={`oc-row__chevron ${open ? 'oc-row__chevron--open' : ''}`}
          />
        </button>
      )}
    </>
  );

  return (
    <div className={`oc-row oc-row--${state}`}>
      <div
        className={`oc-row__head${expandable ? ' oc-row__head--clickable' : ''}`}
        onClick={expandable ? () => setOpen((v) => !v) : undefined}
      >
        {head}
      </div>

      {expandable && open && <pre className="oc-row__body">{detail}</pre>}
    </div>
  );
});