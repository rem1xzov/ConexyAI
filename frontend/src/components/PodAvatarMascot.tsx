import { ISLAND_CLOUD_VIEWBOX, IslandCloudBody, IslandCloudEyes } from './island/IslandCloudGlyph';
import { type PodAvatarLook } from './PodAvatarModel';

// Keep the persisted finish slots; white takes the old near-white Ice slot.
// Duplicate the color in the legacy swatch positions to keep all fills flat.
export const POD_AVATAR_FINISHES = [
  ['#ad98e7', '#ad98e7', '#ad98e7', '#1d192b'],
  ['#85c5dc', '#85c5dc', '#85c5dc', '#17232c'],
  ['#a7c597', '#a7c597', '#a7c597', '#1a251c'],
  ['#edb7a4', '#edb7a4', '#edb7a4', '#2e2021'],
  ['#838898', '#838898', '#838898', '#14161b'],
  ['#ffffff', '#ffffff', '#ffffff', '#17181d'],
] as const;

export function PodAvatarMascot({
  look,
  size = 56,
  animated = size >= 96,
}: {
  look: PodAvatarLook;
  size?: number;
  animated?: boolean;
}) {
  const [fill, , , ink] = POD_AVATAR_FINISHES[look.finish];
  return (
    <svg
      aria-hidden="true"
      focusable="false"
      width={size}
      height={size}
      viewBox={ISLAND_CLOUD_VIEWBOX}
      className={'pod-mascot' + (animated ? ' pod-mascot--animated' : '')}
      data-idle={look.body}
    >
      <g className="pod-mascot__body">
        {look.finish === 5 && (
          <g className="pod-mascot__outline" fill="none" stroke="#52535b" strokeWidth="1.3">
            <IslandCloudBody />
          </g>
        )}
        <g fill={fill} className="pod-mascot__fill">
          <IslandCloudBody />
        </g>

        {/* Bare faces and clear glasses retain the two original inset eyes. */}
        {(look.eyewear === 0 || look.eyewear === 3) && (
          <g className="pod-mascot__eyes" fill={ink}>
            <IslandCloudEyes />
          </g>
        )}
        {look.eyewear === 1 && (
          <g fill="#1c1d22" stroke="#1c1d22" strokeLinejoin="round">
            <path d="M19.5 26.5H30.5L29.5 34H22.5ZM33.5 26.5H44.5L41.5 34H34.5Z" />
            <path d="M30 28.5Q32 26.4 34 28.5M20.5 28L17.5 26.5M43.5 28L46.5 26.5"
              fill="none" strokeWidth="1.25" strokeLinecap="round" />
          </g>
        )}
        {look.eyewear === 2 && (
          <g>
            <rect x="19.5" y="25.5" width="25" height="11" rx="5.5" fill="#25272d" />
            <path d="M24.5 31h5m5 0h5" fill="none" stroke="#bce2db" strokeWidth="1.4" strokeLinecap="round" />
          </g>
        )}
        {look.eyewear === 3 && (
          <g fill="none" stroke="#393a43" strokeWidth="1.25">
            <circle cx="25.5" cy="31.5" r="6.1" />
            <circle cx="38.5" cy="31.5" r="6.1" />
            <path d="M31.4 31q.6-1.6 1.2 0" />
          </g>
        )}

        {look.headwear === 1 && (
          <g>
            <path d="M32 13V9l3-3.5" fill="none" stroke="#3b3c44" strokeWidth="1.75" strokeLinecap="round" />
            <circle cx="36" cy="5.5" r="2.1" fill="#efd28c" stroke="#3b3c44" strokeWidth=".8" />
          </g>
        )}
        {look.headwear === 2 && (
          <g>
            <path d="M13.5 33v-5a18.5 18.5 0 0 1 37 0v5" fill="none" stroke="#282a30" strokeWidth="2.5" />
            <rect x="11.5" y="29.5" width="5.5" height="8" rx="2.75" fill="#282a30" />
            <rect x="47" y="29.5" width="5.5" height="8" rx="2.75" fill="#282a30" />
          </g>
        )}
        {look.headwear === 3 && (
          <path d="M45 10.5l1.5 4 4.3.2-3.4 2.7 1.1 4.1-3.5-2.4-3.5 2.4 1.1-4.1-3.4-2.7 4.3-.2Z"
            fill="#f3d37e" stroke="#664d2a" strokeWidth=".75" strokeLinejoin="round" />
        )}
      </g>
    </svg>
  );
}
