import { useId, useRef, useState } from 'react';
import { PodAvatarMascot, POD_AVATAR_FINISHES } from './PodAvatarMascot';
import {
  DEFAULT_POD_AVATAR,
  POD_AVATAR_AXES,
  packPodAvatar,
  unpackPodAvatar,
  type AvatarAxis,
} from './PodAvatarModel';
import './PodAvatar.css';
import './PodAvatarPicker.css';
import { useTranslation } from 'react-i18next';

// Reuse the silhouette and inset eyes of the desktop island at every size.
const colors = ['var(--text)', '#8cc8da', '#f4b599', '#9ec8a6', '#e3b65e', '#acabd9'];
const bodies = [
  'M12 35C6 29 11 19 20 20C24 4 44 6 46 21C59 21 59 39 48 41Q32 47 16 41Q13 40 12 35Z',
  'M7 40Q15 7 28 17Q35 0 42 17Q52 10 57 40Q43 48 32 41Q19 49 7 40Z',
  'M8 31Q9 18 22 17L31 5L35 15C60 13 61 43 41 43H21Q8 43 8 31Z',
  'M9 29Q3 13 21 18Q31 3 43 18Q61 13 55 29Q62 44 43 41Q32 54 21 41Q2 44 9 29Z',
];
export function PodAvatar({ value, size = 56, animated = true, idle = false }: { value: number; size?: number; animated?: boolean; idle?: boolean }) {
  const look = value === 0 ? { body: 0, finish: 5, eyewear: 0, headwear: 0 } : unpackPodAvatar(value);
  const avatar = look ? <PodAvatarMascot look={look} size={size} animated={animated} />
    : <LegacyPodAvatar value={value} size={size} animated={animated} />;
  return animated && idle ? <span className="pod-avatar-idle" style={{ '--pod-idle-delay': `${(value % 4) * .32}s` } as React.CSSProperties}>{avatar}</span> : avatar;
}

function LegacyPodAvatar({ value, size, animated }: { value: number; size: number; animated: boolean }) {
  value = Number.isInteger(value) && value >= 0 && value < 144 ? value : 0;
  const shape = value % 4;
  const variant = Math.floor(value / 24);
  return (
    <svg
      aria-hidden="true"
      className={animated ? "pod-classic-avatar pod-classic-avatar--animated" : "pod-classic-avatar"}
      data-motion={shape}
      width={size}
      height={size}
      viewBox="0 0 64 54"
      fill={colors[Math.floor(value / 4) % 6]}
    >
      <path d={bodies[shape]} />
      <g fill="var(--surface-solid)">
        <g className="pod-classic-avatar__eyes">
        {[24, 35].map((x) => (
          <rect
            key={x}
            x={x}
            y={variant % 2 && x === 35 ? 30 : 25}
            width="6"
            height={variant % 2 && x === 35 ? 3 : 11}
            rx="3"
          />
        ))}
        </g>
        {variant >= 2 && variant < 4 && <path d="M25 14L32 10L39 14L32 18Z" />}
        {variant >= 4 && <path d="M30 37L34 37L32 40Z" />}
      </g>
    </svg>
  );
}

export function AvatarPicker({
  value, change, name,
}: {
  value: number;
  change: (n: number) => void;
  name?: string;
}) {
  const { t } = useTranslation();
  const previous = useRef({ legacy: 0, modern: DEFAULT_POD_AVATAR });
  const look = unpackPodAvatar(value);
  const selectStyle = (modern: boolean) => {
    previous.current[look ? 'modern' : 'legacy'] = value;
    change(previous.current[modern ? 'modern' : 'legacy']);
  };
  const label = (key: string) => t('pods.avatars.' + key);
  const groupedAxes = ['eyewear', 'headwear', 'finish'] as const satisfies readonly AvatarAxis[];
  const [axis, setAxis] = useState<(typeof groupedAxes)[number]>('eyewear');
  const choicesId = useId();
  return (
    <div className="pod-picker pod-avatar-studio">
      <div className="pod-avatar-studio__stage">
        <PodAvatar key={value} value={value} size={90} idle />
        <div className="pod-avatar-studio__summary">
          <span className="pod-avatar-studio__name">{name || label('customize')}</span>
          <div className="pod-avatar-studio__styles" role="group" aria-label={label('style')}>
            <button type="button" onClick={() => selectStyle(true)} aria-pressed={!!look}>
              {label('modern')}
            </button>
            <button type="button" onClick={() => selectStyle(false)} aria-pressed={!look}>
              {label('classic')}
            </button>
          </div>
        </div>
      </div>
      {look ? (
        <div className="pod-avatar-studio__controls">
          <div className="pod-avatar-studio__styles pod-avatar-studio__categories" role="group" aria-label={label('customize')}>
            {groupedAxes.map((key) => (
              <button
                key={key}
                type="button"
                aria-pressed={axis === key}
                aria-controls={choicesId}
                onClick={() => setAxis(key)}
              >
                {label(key)}
              </button>
            ))}
          </div>
          <div id={choicesId} className="pod-avatar-studio__choices" role="group" aria-label={label(axis)}>
            {(axis === 'finish' ? [5, 0, 1, 2, 3, 4] : POD_AVATAR_AXES[axis].map((_, index) => index)).map((index) => {
              const choice = POD_AVATAR_AXES[axis][index];
              const preview = packPodAvatar({ ...look, [axis]: index });
              const optionName = label(choice);
              return (
                <button
                  type="button"
                  className={'pod-avatar-studio__choice pod-avatar-studio__choice--' + axis}
                  key={choice}
                  title={optionName}
                  aria-label={optionName}
                  aria-pressed={look[axis] === index}
                  onClick={() => change(preview)}
                >
                  {axis === 'finish' ? (
                    <span className="pod-avatar-studio__choice-color" style={{
                      background: POD_AVATAR_FINISHES[index][0],
                    }} />
                  ) : (
                    <PodAvatar value={preview} size={36} idle />
                  )}
                  {axis !== 'finish' && <span className="pod-avatar-studio__choice-text">{optionName}</span>}
                </button>
              );
            })}
          </div>
        </div>
      ) : (
        <div className="pod-swatches-wrap">
          {['shape', 'color', 'eyes'].map((key, i) => {
            const unit = [1, 4, 24][i];
            const count = i === 0 ? 4 : 6;
            return (
              <div className="pod-swatch-group" key={key}>
                <span className="pod-swatch-label">{t('pods.' + key)}</span>
                <div className="pod-swatches" role="group" aria-label={t('pods.' + key)}>
                  {Array.from({ length: count }, (_, j) => {
                    const n = value + (j - (Math.floor(value / unit) % count)) * unit;
                    return (
                      <button
                        type="button"
                        key={j}
                        aria-label={t('pods.' + key) + ' ' + (j + 1)}
                        aria-pressed={value === n}
                        onClick={() => change(n)}
                      >
                        {i === 1 ? <span className="pod-color" style={{ background: colors[j] }} />
                          : <PodAvatar value={n} size={i === 0 ? 44 : 34} idle />}
                      </button>
                    );
                  })}
                </div>
              </div>
            );
          })}
        </div>
      )}
    </div>
  );
}
