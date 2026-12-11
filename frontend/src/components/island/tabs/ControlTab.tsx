// ISLAND_CONTROL: «Пульт» — РЕАЛЬНЫЕ громкость и яркость ПК.
// Канал: страница шлёт {t:'control.get'} / {t:'volume.set', v} / {t:'brightness.set', v}
// демону через window.chrome.webview.postMessage, демон отвечает {t:'control', volume, brightness}.
import { useCallback, useEffect, useRef, useState, type ReactNode } from 'react';
import { Icon, IC } from '../icons';

interface WvHost {
  postMessage: (msg: string) => void;
  addEventListener: (type: 'message', cb: (e: MessageEvent) => void) => void;
  removeEventListener: (type: 'message', cb: (e: MessageEvent) => void) => void;
}

interface ControlState {
  volume: number;
  brightness: number;
}

function host(): WvHost | null {
  const wv = (window as any).chrome?.webview;
  return wv && typeof wv.postMessage === 'function' ? (wv as WvHost) : null;
}

function Section({ children }: { children: ReactNode }) {
  return (
    <div style={{ fontSize: 10.5, color: 'var(--island-muted)', padding: '2px 4px 0', letterSpacing: '0.04em' }}>
      {children}
    </div>
  );
}

function ControlTab() {
  const [state, setState] = useState<ControlState | null>(null);
  const [err, setErr] = useState(false);
  const dragRef = useRef<number>(0);

  const send = useCallback((payload: Record<string, unknown>) => {
    const wv = host();
    if (wv) { try { wv.postMessage(JSON.stringify(payload)); } catch { /* ignore */ } }
  }, []);

  useEffect(() => {
    const wv = host();
    const onMsg = (e: MessageEvent) => {
      try {
        const d = typeof e.data === 'string' ? JSON.parse(e.data) : e.data;
        if (d && d.t === 'control') {
          setState({ volume: Number(d.volume) || 0, brightness: Number(d.brightness) || 0 });
          setErr(Number(d.volume) < 0 && Number(d.brightness) < 0);
        }
      } catch { /* ignore */ }
    };
    if (!wv) {
      setErr(true);
      return;
    }
    wv.addEventListener('message', onMsg);
    send({ t: 'control.get' });
    const id = window.setInterval(() => send({ t: 'control.get' }), 5000);
    return () => {
      window.clearInterval(id);
      wv.removeEventListener('message', onMsg);
    };
  }, [send]);

  const setVolume = (v: number) => {
    setState((s) => (s ? { ...s, volume: v } : s));
    dragRef.current = Date.now();
    send({ t: 'volume.set', v });
  };
  const setBrightness = (v: number) => {
    setState((s) => (s ? { ...s, brightness: v } : s));
    dragRef.current = Date.now();
    send({ t: 'brightness.set', v });
  };

  const volume = state?.volume ?? 0;
  const brightness = state?.brightness ?? 0;
  const ready = state !== null;

  return (
    <div style={{ display: 'flex', flexDirection: 'column', gap: 10, flex: 1, minHeight: 0 }}>
      <Section>Яркость и громкость</Section>
      <div className="island-cardblock">
        <div className="island-row">
          <span className="island-row__icon"><Icon d={IC.sun} size={15} /></span>
          <span className="island-row__text">
            <span className="island-row__title">Яркость</span>
            <span className="island-row__sub">
              {!ready ? 'Читаю…' : brightness < 0 ? 'недоступно на этом мониторе' : brightness + '%'}
            </span>
          </span>
          <input
            className="island-range"
            type="range"
            min={0}
            max={100}
            value={brightness < 0 ? 0 : brightness}
            disabled={!ready || brightness < 0}
            onChange={(e) => setBrightness(Number(e.target.value))}
          />
        </div>
        <div className="island-row">
          <span className="island-row__icon"><Icon d={volume === 0 ? IC.voldown : IC.volup} size={15} /></span>
          <span className="island-row__text">
            <span className="island-row__title">Громкость</span>
            <span className="island-row__sub">{!ready ? 'Читаю…' : volume < 0 ? 'недоступно' : volume + '%'}</span>
          </span>
          <input
            className="island-range"
            type="range"
            min={0}
            max={100}
            value={volume < 0 ? 0 : volume}
            disabled={!ready || volume < 0}
            onChange={(e) => setVolume(Number(e.target.value))}
          />
        </div>
      </div>

      <div className="island-foot">
        {err ? 'Нет доступа к системе управления — только островок' : 'Меняет реальную яркость и громкость этого ПК'}
      </div>
    </div>
  );
}

export { ControlTab };
export default ControlTab;
