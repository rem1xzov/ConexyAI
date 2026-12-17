import { useTranslation } from 'react-i18next';

// Reuse the silhouette and inset eyes of the desktop island at every size.
const colors = ['var(--text)', '#8cc8da', '#f4b599', '#9ec8a6', '#e3b65e', '#acabd9'];
const bodies = [
  'M12 35C6 29 11 19 20 20C24 4 44 6 46 21C59 21 59 39 48 41Q32 47 16 41Q13 40 12 35Z',
  'M7 40Q15 7 28 17Q35 0 42 17Q52 10 57 40Q43 48 32 41Q19 49 7 40Z',
  'M8 31Q9 18 22 17L31 5L35 15C60 13 61 43 41 43H21Q8 43 8 31Z',
  'M9 29Q3 13 21 18Q31 3 43 18Q61 13 55 29Q62 44 43 41Q32 54 21 41Q2 44 9 29Z',
];
export function PodAvatar({ value, size = 56 }: { value: number; size?: number }) {
  const shape = value % 4;
  const variant = Math.floor(value / 24);
  return (
    <svg
      aria-hidden="true"
      width={size}
      height={size}
      viewBox="0 0 64 54"
      fill={colors[Math.floor(value / 4) % 6]}
    >
      <path d={bodies[shape]} />
      <g fill="var(--surface-solid)">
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
        {variant >= 2 && variant < 4 && <path d="M25 14L32 10L39 14L32 18Z" />}
        {variant >= 4 && <path d="M30 37L34 37L32 40Z" />}
      </g>
    </svg>
  );
}

export function AvatarPicker({ value, change }: { value: number; change: (n: number) => void }) {
  const { t } = useTranslation();
  return (
    <div className="pod-picker">
      <div className="pod-avatar-stage" aria-hidden="true">
        <PodAvatar value={value} size={128} />
      </div>
      <div className="pod-swatches-wrap">
        {['shape', 'color', 'eyes'].map((key, i) => {
          const unit = [1, 4, 24][i],
            count = i === 0 ? 4 : 6;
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
                      {i === 1 ? (
                        <span className="pod-color" style={{ background: colors[j] }} />
                      ) : (
                        <PodAvatar value={n} size={i === 0 ? 44 : 34} />
                      )}
                    </button>
                  );
                })}
              </div>
            </div>
          );
        })}
      </div>
    </div>
  );
}
