import { useId } from 'react';
import { type PodAvatarLook } from './PodAvatarModel';

const SILHOUETTES = [
  'M80 34C110 34 134 54 134 83C134 109 116 122 80 122C44 122 26 109 26 83C26 54 50 34 80 34Z',
  'M80 27C111 27 126 43 128 72L130 87C131 110 114 123 80 123C46 123 29 110 30 87L32 72C34 43 49 27 80 27Z',
  'M79 37C104 32 131 44 135 73C140 101 125 121 97 123L65 123C39 123 23 111 25 86C26 59 44 44 79 37Z',
] as const;

export const POD_AVATAR_FINISHES = [
  ['#ddd0ff', '#9564eb', '#47258d', '#262043'],
  ['#b2f3ff', '#48a4d5', '#1d588e', '#142c40'],
  ['#d4efb9', '#77aa5b', '#396d43', '#203629'],
  ['#ffe2d1', '#ec9b86', '#974f66', '#492831'],
  ['#d4d7e3', '#868ca3', '#454c63', '#242731'],
  ['#fff8df', '#c4bbad', '#6b6d84', '#373748'],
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
  const uid = 'pod-avatar-' + useId().replace(/:/g, '');
  const [light, mid, deep, ink] = POD_AVATAR_FINISHES[look.finish];
  const body = SILHOUETTES[look.body];
  const paint = (key: string) => `url(#${uid}-${key})`;
  return (
    <svg
      aria-hidden="true"
      focusable="false"
      width={size}
      height={size}
      viewBox="0 0 160 148"
      className={'pod-mascot' + (animated ? ' pod-mascot--animated' : '')}
    >
      <defs>
        <radialGradient id={uid + '-body'} cx=".34" cy=".2" r=".83">
          <stop offset="0" stopColor={light} />
          <stop offset=".48" stopColor={mid} />
          <stop offset=".83" stopColor={deep} />
          <stop offset="1" stopColor={ink} />
        </radialGradient>
        <radialGradient id={uid + '-ground'}>
          <stop offset="0" stopColor={ink} stopOpacity=".78" />
          <stop offset="1" stopColor={ink} stopOpacity="0" />
        </radialGradient>
        <linearGradient id={uid + '-glass'} x1="0" y1="0" x2=".35" y2="1">
          <stop offset="0" stopColor="#383044" />
          <stop offset=".56" stopColor="#171723" />
          <stop offset="1" stopColor="#0d0e17" />
        </linearGradient>
      </defs>
      <ellipse className="pod-mascot__shadow" cx="80" cy="128" rx="66" ry="15" fill={paint('ground')} />
      <g className="pod-mascot__body">
        {look.headwear === 1 && (
          <g strokeLinecap="round">
            <path d="M81 42V23L89 16" stroke={ink} strokeWidth="6" fill="none" />
            <circle cx="92" cy="14" r="6" fill="#e2d4ff" stroke={ink} strokeWidth="2" />
          </g>
        )}
        <ellipse cx="46" cy="112" rx="22" ry="12" fill={deep} />
        <ellipse cx="114" cy="112" rx="22" ry="12" fill={deep} />
        <path d={body} fill={paint('body')} stroke={ink} strokeWidth="1.25" />
        <path d="M43 69C50 52 66 44 86 43" fill="none" stroke="#fff" strokeWidth="3"
          strokeOpacity=".37" strokeLinecap="round" />
        <path d="M96 112C109 108 115 102 119 95" fill="none" stroke={light} strokeWidth="2"
          strokeOpacity=".25" strokeLinecap="round" />
        {look.eyewear === 0 && (
          <g className="pod-mascot__eyes" fill={ink}>
            <ellipse cx="65" cy="78" rx="5.6" ry="8" /><ellipse cx="95" cy="78" rx="5.6" ry="8" />
            <circle cx="63.5" cy="75" r="1.6" fill="#fff" /><circle cx="93.5" cy="75" r="1.6" fill="#fff" />
          </g>
        )}
        {look.eyewear === 1 && (
          <g>
            <path d="M39 69L48 74M110 74L121 69" stroke="#191823" strokeWidth="4" strokeLinecap="round" />
            <path d="M76 78Q80 74 84 78" stroke="#191823" strokeWidth="5" fill="none" />
            <path d="M46 70Q63 67 76 72C78 76 77 88 71 91Q62 95 54 91C49 89 46 83 46 70ZM84 72Q97 67 114 70C114 83 111 89 106 91Q98 95 89 91C83 88 82 76 84 72Z"
              fill={paint('glass')} stroke="#11101a" strokeWidth="2.5" />
            <path d="M53 74L59 73M91 74L97 73" fill="none" stroke="#e9ddff" strokeWidth="2"
              strokeOpacity=".7" strokeLinecap="round" />
          </g>
        )}
        {look.eyewear === 2 && (
          <g>
            <rect x="41" y="67" width="78" height="24" rx="11" fill={paint('glass')} stroke="#11101a" strokeWidth="2.5" />
            <path d="M54 78H69M91 78H106" fill="none" stroke="#a9f6ec" strokeWidth="3.5" strokeLinecap="round" />
            <path d="M51 71H101" fill="none" stroke="#e9ddff" strokeWidth="1.2" strokeOpacity=".52" />
          </g>
        )}
        {look.eyewear === 3 && (
          <g stroke="#292335" strokeWidth="3.5" fill="#f3edff" fillOpacity=".24">
            <circle cx="60" cy="78" r="13" /><circle cx="100" cy="78" r="13" />
            <path d="M73 77Q80 72 87 77" fill="none" />
            <circle cx="60" cy="78" r="3" fill={ink} /><circle cx="100" cy="78" r="3" fill={ink} />
          </g>
        )}
        <path d="M74 98Q80 103 86 98" fill="none" stroke={ink} strokeWidth="2.5" strokeLinecap="round" />
        {look.headwear === 2 && (
          <g>
            <path d="M27 78V67C27 37 51 24 80 24S133 37 133 67V78"
              fill="none" stroke="#22202d" strokeWidth="7" strokeLinecap="round" />
            <path d="M48 38Q60 28 81 28" fill="none" stroke="#858094" strokeWidth="1.8" strokeLinecap="round" />
            <rect x="22" y="68" width="13" height="26" rx="5" fill="#24212d" stroke="#91899e" strokeWidth="1.5" />
            <rect x="125" y="68" width="13" height="26" rx="5" fill="#24212d" stroke="#91899e" strokeWidth="1.5" />
          </g>
        )}
        {look.headwear === 3 && (
          <path d="M112 39L116 30L121 39L131 40L124 47L125 57L116 52L107 57L108 47L101 40Z"
            fill="#f9d99d" stroke={ink} strokeWidth="2" strokeLinejoin="round" />
        )}
      </g>
    </svg>
  );
}
