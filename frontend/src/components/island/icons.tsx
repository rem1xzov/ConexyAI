// ISLAND_ICONS: общие иконки и Icon-компонент островка. Вынесены из ConexyIsland, чтобы
// отдельные вкладки (Text tools / Note / Weather / Control center) переиспользовали один стиль.
import type { JSX } from 'react';

export function Icon({ d, size = 16 }: { d: string; size?: number }): JSX.Element {
  return (
    <svg width={size} height={size} viewBox="0 0 24 24" fill="none"
      stroke="currentColor" strokeWidth={1.7} strokeLinecap="round" strokeLinejoin="round" aria-hidden="true">
      <path d={d} />
    </svg>
  );
}

export const IC: Record<string, string> = {
  home: 'M3 10.5 12 3l9 7.5M5 9.5V21h5v-6h4v6h5V9.5',
  chat: 'M21 12a8 8 0 0 1-8 8H4l2.2-3.3A8 8 0 1 1 21 12Z',
  shelf: 'M3 13h4l2 3h6l2-3h4M5 6h14l2 7v6H3v-6l2-7Z',
  clips: 'M9 3h6v4H9zM9 5H6v16h12V5h-3M9 12h6M9 16h6',
  sliders: 'M4 7h10M18 7h2M4 17h4M12 17h8M14 4v6M8 14v6',
  cmd: 'M4 5h16v14H4zM7 9l3 3-3 3M12 15h5',
  collapse: 'M6 14l6-6 6 6',
  pin: 'M9 4h6v5l3 3v3h-4v6h-4v-6H6v-3l3-3V4Z',
  plus: 'M12 5v14M5 12h14',
  stop: 'M7 7h10v10H7z',
  send: 'M4 12l16-8-6 16-2.5-6.5L4 12Z',
  search: 'M11 4a7 7 0 1 1 0 14 7 7 0 0 1 0-14ZM20 20l-4-4',
  x: 'M6 6l12 12M18 6L6 18',
  check: 'M5 13l4 4L19 7',
  alert: 'M12 4l9 16H3l9-16ZM12 10v4M12 17.5v.5',
  file: 'M6 3h8l4 4v14H6zM14 3v4h4',
  copy: 'M9 9h11v11H9zM5 15H4V4h11v1',
  info: 'M12 3a9 9 0 1 1 0 18 9 9 0 0 1 0-18ZM12 11v5M12 8v.5',
  trash: 'M4 7h16M9 7V4h6v3M6 7l1 14h10l1-14M10 11v6M14 11v6',
  wand: 'M15 4V2M15 10V8M11.5 6.5h-2M20.5 6.5h-2M17.8 3.7l1.4-1.4M17.8 9.3l1.4 1.4M12.2 3.7l-1.4-1.4M3 21l9-9M12.2 9.3l-1.4 1.4',
  timer: 'M12 8v5l3 2M12 3a9 9 0 1 1 0 18 9 9 0 0 1 0-18ZM9 2h6',
  cloud: 'M7 18a4 4 0 0 1 0-8 5 5 0 0 1 9.6-1.3A4.5 4.5 0 0 1 17 18H7Z',
  coin: 'M12 3a9 9 0 1 1 0 18 9 9 0 0 1 0-18ZM12 7v10M15 9.5c0-1.4-1.3-2.5-3-2.5s-3 1.1-3 2.5 1.3 2.5 3 2.5 3 1.1 3 2.5-1.3 2.5-3 2.5-3-1.1-3-2.5',
  list: 'M8 6h13M8 12h13M8 18h13M3.5 6h.5M3.5 12h.5M3.5 18h.5',
  play: 'M7 4l13 8-13 8V4Z',
  refresh: 'M20 11a8 8 0 1 0-2.3 6.3M20 5v6h-6',
  bolt: 'M13 2L4 14h6l-1 8 9-12h-6l1-8Z',
  heart: 'M12 20s-7-4.6-7-9.5A4 4 0 0 1 12 8a4 4 0 0 1 7 2.5C19 15.4 12 20 12 20Z',
  code: 'M8 6l-5 6 5 6M16 6l5 6-5 6M13 4l-2 16',
  // ISLAND_MEDIA: иконки медиа-виджета (Яндекс Музыка и т.п.).
  music: 'M9 18V5l12-2v13M7 18a2 2 0 1 0 4 0a2 2 0 1 0 -4 0M19 16a2 2 0 1 0 4 0a2 2 0 1 0 -4 0',
  prev: 'M6 6v12M18 6l-8 6 8 6V6Z',
  next: 'M18 6v12M6 6l8 6-8 6V6Z',
  pause: 'M7 5h4v14H7zM13 5h4v14h-4z',
  volup: 'M4 9v6h4l5 4V5L8 9H4zM17 9a4 4 0 0 1 0 6M19.5 6.5a8 8 0 0 1 0 11',
  voldown: 'M4 9v6h4l5 4V5L8 9H4z',
  // ISLAND_TABS: новые вкладки (Text tools / Note / Control center).
  text: 'M4 6V4h16v2M12 4v16M8 20h8',
  note: 'M6 3h9l4 4v14H6zM15 3v4h4M9 12h6M9 16h4',
  control: 'M4 7h10M18 7h2M4 17h4M12 17h8M14 4v6M8 14v6',
  wifi: 'M3 9a12 12 0 0 1 18 0M6 12.5a8 8 0 0 1 12 0M9 16a4 4 0 0 1 6 0M12 20h.5',
  bluetooth: 'M7 7l10 10-5 4V3l5 4L7 17',
  sun: 'M12 4V2M12 22v-2M4 12H2M22 12h-2M5.6 5.6 4.2 4.2M19.8 19.8l-1.4-1.4M5.6 18.4l-1.4 1.4M19.8 4.2l-1.4 1.4M12 8a4 4 0 1 1 0 8 4 4 0 0 1 0-8Z',
  moon: 'M20 14.5A8.5 8.5 0 0 1 9.5 4 8.5 8.5 0 1 0 20 14.5Z',
};

export const iconOf = (key?: string) => IC[key ?? ''] ?? IC.bolt;
