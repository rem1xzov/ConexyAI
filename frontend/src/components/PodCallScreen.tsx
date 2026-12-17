import { useTranslation } from 'react-i18next';
import { callTime, type usePodCall } from '../hooks/usePodCall';
import type { ReleasePod } from '../types/pods';
import { PodAvatar } from './PodAvatar';

type Props = { pod: ReleasePod; call: ReturnType<typeof usePodCall>; minimize: () => void };

function CallIcon({ icon, off = false }: { icon: 'mic' | 'speaker' | 'end' | 'collapse'; off?: boolean }) {
  return (
    <svg
      aria-hidden="true"
      viewBox="0 0 24 24"
      width="28"
      height="28"
      fill="none"
      stroke="currentColor"
      strokeWidth="1.9"
      strokeLinecap="round"
      strokeLinejoin="round"
    >
      {icon === 'collapse' && <path d="M4 20l6-6m-6 0h6v6M20 4l-6 6m6 0h-6V4" />}
      {icon === 'end' && (
        <path
          fill="currentColor"
          stroke="none"
          d="M1 14.6C1 11 5.4 8 12 8s11 3 11 6.6c0 1.2-.8 2-1.9 2l-3.8-.9a1.7 1.7 0 0 1-1.3-1.6v-1.7a12 12 0 0 0-8 0v1.7c0 .8-.5 1.4-1.3 1.6l-3.8.9C1.8 16.6 1 15.8 1 14.6Z"
        />
      )}
      {icon === 'speaker' && (
        <>
          <path
            fill="currentColor"
            stroke="none"
            d="M2 9a1 1 0 0 1 1-1h3l4.8-4A1.35 1.35 0 0 1 13 5v14a1.35 1.35 0 0 1-2.2 1L6 16H3a1 1 0 0 1-1-1Z"
          />
          {!off && <path d="M16 8a6 6 0 0 1 0 8m3-11a10 10 0 0 1 0 14" />}
        </>
      )}
      {icon === 'mic' && (
        <>
          <rect x="9" y="2" width="6" height="12" rx="3" fill="currentColor" stroke="none" />
          <path d="M5 10v1a7 7 0 0 0 14 0v-1m-7 8v4" />
        </>
      )}
      {off && <path d="m3 3 18 18" />}
    </svg>
  );
}

export function PodCallScreen({ pod, call, minimize }: Props) {
  const { t } = useTranslation();
  const l = (key: string) => t('pods.' + key);
  const failed = call.status === 'micError';
  return (
    <div className="pod-dial" data-status={call.status}>
      <button
        className="pod-collapse"
        onClick={minimize}
        aria-label={l('minimizeCall')}
        title={l('minimizeCall')}
        autoFocus
      >
        <CallIcon icon="collapse" />
      </button>
      <div className="pod-caller">
        <PodAvatar value={pod.avatar} size={88} />
        <h2 id="pod-title">{pod.name}</h2>
        <time>{callTime(call.duration).padStart(5, '0')}</time>
        <div role="status">{l(call.muted && call.status === 'listening' ? 'micOff' : call.status)}</div>
        {call.status === 'speaking' && <button onClick={call.interrupt}>{l('interrupt')}</button>}
      </div>
      <div className="pod-dial-controls">
        <button
          onClick={call.toggleAudio}
          aria-pressed={!call.silent}
          aria-label={l(call.silent ? 'soundOn' : 'soundOff')}
        >
          <span>
            <CallIcon icon="speaker" off={call.silent} />
          </span>
          {l('audio')}
        </button>
        <button className="pod-end" onClick={call.end} aria-label={l('hangup')}>
          <span>
            <CallIcon icon="end" />
          </span>
          {l('end')}
        </button>
        <button
          onClick={call.mute}
          disabled={failed || call.status === 'connecting'}
          aria-pressed={call.muted}
          aria-label={l(call.muted ? 'unmute' : 'mute')}
        >
          <span>
            <CallIcon icon="mic" off={call.muted} />
          </span>
          {l('microphone')}
        </button>
      </div>
    </div>
  );
}
