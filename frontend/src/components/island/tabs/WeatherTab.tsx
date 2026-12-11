// ISLAND_WEATHER: погода островка — статические демо-данные, согласованные с виджетом «Погода»
// из Мастерской (Москва, +17°, дождь ~через 40 мин). Никакого фетча: только презентация.
import { Icon, IC } from '../icons';

interface Hour {
  label: string;
  icon: string;
  temp: string;
}

interface Day {
  day: string;
  icon: string;
  title: string;
  range: string;
}

const HOURS: Hour[] = [
  { label: 'Сейчас', icon: IC.cloud, temp: '+17°' },
  { label: '14:00', icon: IC.cloud, temp: '+16°' },
  { label: '15:00', icon: IC.sun, temp: '+15°' },
  { label: '16:00', icon: IC.sun, temp: '+14°' },
  { label: '17:00', icon: IC.sun, temp: '+13°' },
  { label: '18:00', icon: IC.moon, temp: '+12°' },
];

const DAYS: Day[] = [
  { day: 'Ср', icon: IC.cloud, title: 'Дождь', range: '+9° … +17°' },
  { day: 'Чт', icon: IC.cloud, title: 'Облачно', range: '+8° … +15°' },
  { day: 'Пт', icon: IC.sun, title: 'Ясно', range: '+7° … +14°' },
  { day: 'Сб', icon: IC.sun, title: 'Ясно', range: '+6° … +16°' },
  { day: 'Вс', icon: IC.cloud, title: 'Облачно', range: '+8° … +13°' },
];

function WeatherTab() {
  return (
    <div style={{ display: 'flex', flexDirection: 'column', gap: 10, flex: 1, minHeight: 0 }}>
      <div
        className="island-cardblock"
        style={{ display: 'flex', flexDirection: 'column', gap: 2, padding: '14px 12px' }}
      >
        <div style={{ display: 'flex', alignItems: 'center', gap: 8 }}>
          <span style={{ fontSize: 32, fontWeight: 600, letterSpacing: '-0.02em' }}>+17°</span>
          <Icon d={IC.cloud} size={18} />
          <span style={{ fontSize: 12.5 }}>Дождь</span>
        </div>
        <div style={{ fontSize: 11, color: 'var(--island-muted)' }}>Москва · ощущается как +15°</div>
      </div>

      <div style={{ display: 'flex', gap: 6 }}>
        {HOURS.map((h) => (
          <button
            key={h.label}
            type="button"
            className="island-tile"
            style={{
              flex: '1 1 0',
              minHeight: 0,
              flexDirection: 'column',
              alignItems: 'center',
              gap: 4,
              padding: '8px 4px',
            }}
          >
            <span style={{ fontSize: 10.5, color: 'var(--island-muted)' }}>{h.label}</span>
            <Icon d={h.icon} size={16} />
            <span style={{ fontSize: 11.5 }}>{h.temp}</span>
          </button>
        ))}
      </div>

      <div className="island-list">
        {DAYS.map((d) => (
          <div key={d.day} className="island-row">
            <span className="island-row__icon"><Icon d={d.icon} size={15} /></span>
            <span className="island-row__text">
              <span className="island-row__title">{d.title}</span>
              <span className="island-row__sub">{d.range}</span>
            </span>
            <span style={{ fontSize: 11, color: 'var(--island-muted)', flex: '0 0 auto' }}>{d.day}</span>
          </div>
        ))}
      </div>

      <div className="island-foot">Прогноз обновляется из виджета погоды островка</div>
    </div>
  );
}

export { WeatherTab };
export default WeatherTab;
