import { useId, useState } from 'react';
import { useTranslation } from 'react-i18next';

const colors = ['#a16aff', '#f3f5ff', '#fa779e', '#53c8ad', '#ffc350', '#64afff'];
const shapes = [
  'M27 37C15 9 44 14 47 28C47 5 72 6 65 29C82 9 99 30 81 41C119 73 91 103 55 103S-5 70 27 37Z',
  'M32 29C37 5 68 6 73 27C99 21 112 46 99 61C115 85 89 105 73 96C59 115 34 106 31 94C6 100 -2 72 12 60C-3 40 14 21 32 29Z',
  'M10 60C10 1 102 1 102 60C102 120 10 120 10 60Z',
  'M36 28Q55 0 76 28L101 72Q113 101 81 101H30Q-2 101 11 72Z',
];

// Stable profile encoding shared with the desktop client. Shape + 4 × hue + 24 × eyes + 48 × frames.
export function PodAvatar({ value, size = 56 }: { value: number; size?: number }) {
  const id = useId().replace(/:/g, '');
  const color = colors[Math.floor(value / 4) % 6];
  const frames = Math.floor(value / 48);
  const happy = Math.floor(value / 24) % 2;
  return <svg aria-hidden="true" width={size} height={size} viewBox="0 0 112 112">
    <defs>
      <radialGradient id={id} cx=".35" cy=".23" r=".82">
        <stop stopColor="white" stopOpacity=".56" /><stop offset=".48" stopColor={color} />
        <stop offset=".84" stopColor="#351754" stopOpacity=".12" /><stop offset="1" stopColor="#230644" stopOpacity=".45" />
      </radialGradient>
      <linearGradient id={id+'lens'} x2="0" y2="1">
        <stop stopColor="#473f53" /><stop offset=".32" stopColor="#221f2d" /><stop offset="1" stopColor="#100f18" />
      </linearGradient>
    </defs>
    <path d={shapes[value%4]} fill={color}/><path d={shapes[value%4]} fill={`url(#${id})`}/>
    {frames === 0 ? <g fill={`url(#${id}lens)`}>
      <path d="M19 48H47Q54 48 52 56L47 70Q46 74 40 74H25Q20 74 19 69L15 55Q13 48 19 48M93 48H65Q58 48 60 56L65 70Q66 74 72 74H87Q92 74 93 69L97 55Q99 48 93 48"/>
      <path d="M51 56Q56 52 61 56" stroke="#262230" strokeWidth="4"/>
      <path d="M22 52H38L25 63ZM68 52H86L73 63Z" fill="white" opacity=".12"/>
    </g> : <>
      {[40,72].map(x => <g key={x} transform={`translate(${x},59)`}>
        {happy ? <path d="M-6 2Q0 -10 6 2" stroke="#211626" strokeWidth="4" fill="none" strokeLinecap="round"/> :
          <><ellipse rx="5.6" ry="8.5" fill="#211626"/><circle cx="-1" cy="-4" r="1.7" fill="white"/></>}
        {frames===2 && <circle r="15" fill="none" stroke="#2b2132" strokeWidth="3"/>}
      </g>)}
    </>}
    {happy ? <path d="M49 78Q56 89 63 78Z" fill="#362039"/> :
      <path d="M51 79Q56 84 61 79" fill="none" stroke="#362039" strokeWidth="2.6" strokeLinecap="round"/>}
  </svg>;
}

export function AvatarPicker({ value, change }: { value: number; change: (n:number) => void }) {
  const { t } = useTranslation();
  const [tab, setTab] = useState(0);
  const options = ['characters', 'shape', 'eyes', 'frames', 'color'];
  const unit = [1,1,24,48,4][tab];
  const count = [6,4,2,3,6][tab];
  const presets = [0,53,58,87,113,70];
  return <div className="pod-picker">
    <PodAvatar value={value} size={132}/>
    <div className="pod-tabs">{options.map((key,i) =>
      <button type="button" key={key} aria-pressed={tab===i} onClick={() => setTab(i)}>{t('pods.'+key)}</button>)}</div>
    <div className="pod-swatches">{Array.from({ length:count }, (_,i) => {
      const n = tab ? value + (i - Math.floor(value/unit)%count)*unit : presets[i];
      return <button key={i} type="button" aria-label={t('pods.'+options[tab])+' '+(i+1)}
        aria-pressed={value===n} onClick={() => change(n)}>
        {tab===4 ? <span style={{background:colors[i]}}/> : <PodAvatar value={n} size={50}/>}
      </button>;
    })}</div>
  </div>;
}
