import { memo } from 'react';
import { TextShimmer } from './TextShimmer';
import { Spinner } from './Spinner';
import './motion.css';

// OPENCODE_MOTION: порт StatusLane из opencode (packages/session-ui/src/timeline-next/status-line.tsx, MIT).
// Полоса статуса под работающим ходом держит свою высоту и когда пуста: появление и исчезновение
// подписи не двигает соседние строки. collapsed — высота в ноль (место занимает живое размышление).
export interface StatusLaneProps {
  label?: string | null;
  collapsed?: boolean;
  className?: string;
}

export const StatusLane = memo(function StatusLane({ label, collapsed = false, className }: StatusLaneProps) {
  return (
    <div
      data-component="timeline-status-lane"
      data-collapsed={collapsed ? 'true' : undefined}
      className={className}
      role="status"
      aria-label={label ?? undefined}
    >
      {label && (
        <span data-slot="timeline-status-label">
          <Spinner width={14} className="oc-lane__spinner" />
          <TextShimmer text={label} active />
        </span>
      )}
    </div>
  );
});