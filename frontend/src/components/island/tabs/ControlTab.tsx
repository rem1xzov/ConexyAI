// ISLAND_CONTROL: «Пульт» — контроль-центр устройства. Значения локальные (useState) и живут
// только внутри островка: никуда не сохраняются и не ходят в демона.
import { useState, type ReactNode } from 'react';
import { Icon, IC } from '../icons';

function Section({ children }: { children: ReactNode }) {
  return (
    <div style={{ fontSize: 10.5, color: 'var(--island-muted)', padding: '2px 4px 0', letterSpacing: '0.04em' }}>
      {children}
    </div>
  );
}

function ControlTab() {
  const [wifi, setWifi] = useState(true);
  const [bluetooth, setBluetooth] = useState(false);
  const [theme, setTheme] = useState<'Тёмная' | 'Светлая'>('Тёмная');
  const [brightness, setBrightness] = useState(70);
  const [volume, setVolume] = useState(50);

  return (
    <div style={{ display: 'flex', flexDirection: 'column', gap: 10, flex: 1, minHeight: 0 }}>
      <Section>Сеть</Section>
      <div className="island-cardblock">
        <div className="island-row">
          <span className="island-row__icon"><Icon d={IC.wifi} size={15} /></span>
          <span className="island-row__text">
            <span className="island-row__title">Wi-Fi</span>
            <span className="island-row__sub">{wifi ? 'Подключено' : 'Выключено'}</span>
          </span>
          <label className="island-switch">
            <input type="checkbox" checked={wifi} onChange={(e) => setWifi(e.target.checked)} />
            <span className="island-switch__track"><span className="island-switch__thumb" /></span>
          </label>
        </div>
        <div className="island-row">
          <span className="island-row__icon"><Icon d={IC.bluetooth} size={15} /></span>
          <span className="island-row__text">
            <span className="island-row__title">Bluetooth</span>
            <span className="island-row__sub">{bluetooth ? 'Включено' : 'Выключено'}</span>
          </span>
          <label className="island-switch">
            <input type="checkbox" checked={bluetooth} onChange={(e) => setBluetooth(e.target.checked)} />
            <span className="island-switch__track"><span className="island-switch__thumb" /></span>
          </label>
        </div>
      </div>

      <Section>Экран</Section>
      <div className="island-cardblock">
        <div className="island-row">
          <span className="island-row__icon"><Icon d={theme === 'Тёмная' ? IC.moon : IC.sun} size={15} /></span>
          <span className="island-row__text">
            <span className="island-row__title">Тема</span>
            <span className="island-row__sub">{theme}</span>
          </span>
          <span className="island-seg" role="radiogroup" aria-label="Тема">
            {(['Тёмная', 'Светлая'] as const).map((m) => (
              <button
                key={m}
                type="button"
                role="radio"
                aria-checked={theme === m}
                className={`island-seg__btn${theme === m ? ' island-seg__btn--on' : ''}`}
                onClick={() => setTheme(m)}
              >
                {m}
              </button>
            ))}
          </span>
        </div>
      </div>

      <Section>Яркость и громкость</Section>
      <div className="island-cardblock">
        <div className="island-row">
          <span className="island-row__icon"><Icon d={IC.sun} size={15} /></span>
          <span className="island-row__text">
            <span className="island-row__title">Яркость</span>
            <span className="island-row__sub">{brightness}%</span>
          </span>
          <input
            className="island-range"
            type="range"
            min={0}
            max={100}
            value={brightness}
            onChange={(e) => setBrightness(Number(e.target.value))}
          />
        </div>
        <div className="island-row">
          <span className="island-row__icon"><Icon d={IC.volup} size={15} /></span>
          <span className="island-row__text">
            <span className="island-row__title">Громкость</span>
            <span className="island-row__sub">{volume}%</span>
          </span>
          <input
            className="island-range"
            type="range"
            min={0}
            max={100}
            value={volume}
            onChange={(e) => setVolume(Number(e.target.value))}
          />
        </div>
      </div>

      <div className="island-foot">Управление этим устройством · значения живут только в островке</div>
    </div>
  );
}

export { ControlTab };
export default ControlTab;
