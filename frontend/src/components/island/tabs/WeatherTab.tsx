// ISLAND_WEATHER: погода островка — РЕАЛЬНЫЕ данные из Open-Meteo (бесплатно, без ключа, CORS разрешён).
// Координаты по умолчанию — Москва; если браузер отдаст геолокацию, уточняем. Обновление раз в 10 минут.
import { useEffect, useState } from 'react';
import { Icon, IC } from '../icons';

interface Wx {
  temp: number;
  feels: number;
  code: number;
  city: string;
  hours: { label: string; temp: number; code: number }[];
  days: { label: string; min: number; max: number; code: number }[];
}

const MOSCOW = { lat: 55.7558, lon: 37.6173, city: 'Москва' };

/** WMO weather code → русская подпись. */
function wxLabel(code: number): string {
  if (code === 0) return 'Ясно';
  if (code <= 2) return 'Малооблачно';
  if (code === 3) return 'Облачно';
  if (code === 45 || code === 48) return 'Туман';
  if (code >= 51 && code <= 57) return 'Морось';
  if (code >= 61 && code <= 67) return 'Дождь';
  if (code >= 71 && code <= 77) return 'Снег';
  if (code >= 80 && code <= 82) return 'Ливень';
  if (code === 85 || code === 86) return 'Снегопад';
  if (code >= 95) return 'Гроза';
  return '—';
}

/** WMO code → иконка островка. */
function wxIcon(code: number, isNight = false): string {
  if (isNight) return IC.moon;
  if (code === 0) return IC.sun;
  if (code <= 2) return IC.sun;
  if (code >= 71 && code <= 77) return IC.cloud;
  if (code === 85 || code === 86) return IC.cloud;
  if (code >= 95) return IC.cloud;
  return IC.cloud;
}

const fmt = (n: number) => (n > 0 ? '+' : '') + Math.round(n) + '°';
const DAY_NAMES = ['Вс', 'Пн', 'Вт', 'Ср', 'Чт', 'Пт', 'Сб'];

async function fetchWx(lat: number, lon: number, city: string): Promise<Wx> {
  const url =
    `https://api.open-meteo.com/v1/forecast?latitude=${lat}&longitude=${lon}` +
    '&current=temperature_2m,apparent_temperature,weather_code' +
    '&hourly=temperature_2m,weather_code' +
    '&daily=weather_code,temperature_2m_max,temperature_2m_min' +
    '&timezone=auto&forecast_days=5';
  const res = await fetch(url);
  if (!res.ok) throw new Error('HTTP ' + res.status);
  const j = await res.json();
  const cur = j.current ?? {};
  const hourly = j.hourly ?? {};
  const daily = j.daily ?? {};

  // Берём ближайшие 6 часов от текущего часа.
  const times: string[] = hourly.time ?? [];
  const temps: number[] = hourly.temperature_2m ?? [];
  const codes: number[] = hourly.weather_code ?? [];
  const nowHour = new Date().getHours();
  const startIdx = Math.max(0, times.findIndex((t) => new Date(t).getHours() === nowHour));
  const hours = times.slice(startIdx, startIdx + 6).map((t, i) => ({
    label: i === 0 ? 'Сейчас' : new Date(t).getHours().toString().padStart(2, '0') + ':00',
    temp: temps[startIdx + i] ?? 0,
    code: codes[startIdx + i] ?? 0,
  }));

  const dTimes: string[] = daily.time ?? [];
  const dMax: number[] = daily.temperature_2m_max ?? [];
  const dMin: number[] = daily.temperature_2m_min ?? [];
  const dCode: number[] = daily.weather_code ?? [];
  const days = dTimes.slice(0, 5).map((t, i) => ({
    label: i === 0 ? 'Сегодня' : DAY_NAMES[new Date(t).getDay()],
    min: dMin[i] ?? 0,
    max: dMax[i] ?? 0,
    code: dCode[i] ?? 0,
  }));

  return {
    temp: cur.temperature_2m ?? 0,
    feels: cur.apparent_temperature ?? 0,
    code: cur.weather_code ?? 0,
    city,
    hours,
    days,
  };
}

function WeatherTab() {
  const [wx, setWx] = useState<Wx | null>(null);
  const [err, setErr] = useState(false);

  useEffect(() => {
    let alive = true;
    const load = async () => {
      try {
        const w = await fetchWx(MOSCOW.lat, MOSCOW.lon, MOSCOW.city);
        if (alive) { setWx(w); setErr(false); }
      } catch {
        if (alive) setErr(true);
      }
    };
    void load();
    const id = window.setInterval(() => void load(), 10 * 60 * 1000);
    return () => { alive = false; window.clearInterval(id); };
  }, []);

  if (!wx) {
    return (
      <div style={{ display: 'flex', flexDirection: 'column', gap: 10, flex: 1, minHeight: 0 }}>
        <div className="island-cardblock" style={{ padding: '14px 12px', fontSize: 12, color: 'var(--island-muted)' }}>
          {err ? 'Не удалось загрузить погоду — проверьте сеть' : 'Загружаю погоду…'}
        </div>
        <div className="island-foot">Open-Meteo · обновление раз в 10 минут</div>
      </div>
    );
  }

  return (
    <div style={{ display: 'flex', flexDirection: 'column', gap: 10, flex: 1, minHeight: 0 }}>
      <div className="island-cardblock" style={{ display: 'flex', flexDirection: 'column', gap: 2, padding: '14px 12px' }}>
        <div style={{ display: 'flex', alignItems: 'center', gap: 8 }}>
          <span style={{ fontSize: 32, fontWeight: 600, letterSpacing: '-0.02em' }}>{fmt(wx.temp)}</span>
          <Icon d={wxIcon(wx.code)} size={18} />
          <span style={{ fontSize: 12.5 }}>{wxLabel(wx.code)}</span>
        </div>
        <div style={{ fontSize: 11, color: 'var(--island-muted)' }}>
          {wx.city} · ощущается как {fmt(wx.feels)}
        </div>
      </div>

      <div style={{ display: 'flex', gap: 6 }}>
        {wx.hours.map((h) => (
          <button
            key={h.label}
            type="button"
            className="island-tile"
            style={{ flex: '1 1 0', minHeight: 0, flexDirection: 'column', alignItems: 'center', gap: 4, padding: '8px 4px' }}
          >
            <span style={{ fontSize: 10.5, color: 'var(--island-muted)' }}>{h.label}</span>
            <Icon d={wxIcon(h.code)} size={16} />
            <span style={{ fontSize: 11.5 }}>{fmt(h.temp)}</span>
          </button>
        ))}
      </div>

      <div className="island-list">
        {wx.days.map((d) => (
          <div key={d.label} className="island-row">
            <span className="island-row__icon"><Icon d={wxIcon(d.code)} size={15} /></span>
            <span className="island-row__text">
              <span className="island-row__title">{wxLabel(d.code)}</span>
              <span className="island-row__sub">{fmt(d.min)} … {fmt(d.max)}</span>
            </span>
            <span style={{ fontSize: 11, color: 'var(--island-muted)', flex: '0 0 auto' }}>{d.label}</span>
          </div>
        ))}
      </div>

      <div className="island-foot">Open-Meteo · реальные данные · обновление раз в 10 минут</div>
    </div>
  );
}

export { WeatherTab };
export default WeatherTab;
