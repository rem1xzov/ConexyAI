import { useEffect, useState } from 'react';
import { useTranslation } from 'react-i18next';
import { signalrService, type ConnectionStatus } from '../services/signalrService';

interface CursorInfo {
  line: number;
  column: number;
  language: string;
}

// STATUS_BAR: изменено 2026-09-24 (L8) — статус теперь строго одно из известных значений. Раньше
// сюда попадала подпись фазы агента («Анализирую…»), которая не совпадала ни с одним ключом и
// показывалась как «Готово» прямо во время работы агента.
export type AgentStatus = 'Ready' | 'Working…' | 'Completed' | 'Failed' | 'Stopped';

interface StatusBarProps {
  agentStatus: AgentStatus;
  /** What the running turn is doing right now (the agent's phase label), shown next to "Working…". */
  activity?: string | null;
  cursor: CursorInfo | null;
}

export function StatusBar({ agentStatus, activity, cursor }: StatusBarProps) {
  const { t } = useTranslation();
  const [status, setStatus] = useState<ConnectionStatus>('disconnected');

  useEffect(() => signalrService.onStateChange(setStatus), []);

  const connectionLabel: Record<ConnectionStatus, string> = {
    connected: t('statusbar.connected'),
    connecting: t('statusbar.connecting'),
    reconnecting: t('statusbar.reconnecting'),
    'reconnect-failed': t('statusbar.reconnectFailed'),
    disconnecting: t('statusbar.disconnecting'),
    disconnected: t('statusbar.disconnected'),
  };

  const agentStatusLabel =
    agentStatus === 'Working…'
      ? t('statusbar.agentWorking')
      : agentStatus === 'Completed'
        ? t('statusbar.agentCompleted')
        : agentStatus === 'Failed'
          ? t('statusbar.agentFailed')
          : agentStatus === 'Stopped'
            ? t('statusbar.agentStopped')
            : t('statusbar.agentReady');

  const detail = agentStatus === 'Working…' && activity ? activity : null;
  const label = detail ? `${agentStatusLabel} · ${detail}` : agentStatusLabel;

  return (
    <footer className="statusbar">
      <div className="statusbar__left">
        <span className={`statusbar__conn statusbar__conn--${status}`} />
        {(agentStatus !== 'Ready' || status === 'connected') && (
          <span className="statusbar__agent" title={label}>{label}</span>
        )}
      </div>
      <div className="statusbar__right">
        {cursor && (
          <>
            <span className="statusbar__item">{t('statusbar.lineCol', { line: cursor.line, column: cursor.column })}</span>
            <span className="statusbar__item">UTF-8</span>
            <span className="statusbar__item">{cursor.language}</span>
          </>
        )}
        <span className={`statusbar__conn-label statusbar__conn-label--${status}`}>
          {connectionLabel[status]}
        </span>
      </div>
    </footer>
  );
}
