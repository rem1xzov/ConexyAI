import { useState, type CSSProperties } from 'react';
import { Icon, IC } from '../icons';

const area: CSSProperties = {
  width: '100%',
  display: 'block',
  resize: 'none',
  padding: 0,
  lineHeight: 1.5,
};

function toTitleCase(s: string): string {
  return s.replace(/[\p{L}\p{N}]+/gu, (w) => w.charAt(0).toUpperCase() + w.slice(1).toLowerCase());
}

function plural(n: number, one: string, few: string, many: string): string {
  const n10 = n % 10;
  const n100 = n % 100;
  if (n10 === 1 && n100 !== 11) return one;
  if (n10 >= 2 && n10 <= 4 && (n100 < 12 || n100 > 14)) return few;
  return many;
}

export function TextToolsTab() {
  const [text, setText] = useState('');
  const [out, setOut] = useState('');

  const apply = (fn: (s: string) => string) => setOut(fn(text));

  const copy = async () => {
    try {
      await navigator.clipboard.writeText(out || text);
    } catch {
      // Буфер обмена недоступен (нет прав/контекста) — молча пропускаем.
    }
  };

  const clear = () => {
    setText('');
    setOut('');
  };

  const words = text.trim() ? text.trim().split(/\s+/).length : 0;

  const actions: { label: string; icon?: string; run: () => void }[] = [
    { label: 'UPPER', run: () => apply((s) => s.toUpperCase()) },
    { label: 'lower', run: () => apply((s) => s.toLowerCase()) },
    { label: 'Title Case', run: () => apply(toTitleCase) },
    { label: 'Trim', run: () => apply((s) => s.trim()) },
    { label: 'Copy', icon: IC.copy, run: copy },
    { label: 'Clear', icon: IC.x, run: clear },
  ];

  return (
    <div className="island-home">
      <div className="island-cardblock">
        <textarea
          className="island-field__input"
          rows={5}
          value={text}
          onChange={(e) => setText(e.target.value)}
          placeholder="Вставьте текст…"
          spellCheck={false}
          style={area}
        />
      </div>

      <div className="island-settings__actions">
        {actions.map((a) => (
          <button
            key={a.label}
            type="button"
            className="island-pill-btn"
            onClick={a.run}
            style={{ display: 'inline-flex', alignItems: 'center', gap: 5 }}
          >
            {a.icon && <Icon d={a.icon} size={13} />}
            {a.label}
          </button>
        ))}
      </div>

      <div
        className="island-cardblock"
        style={{ minHeight: 52, whiteSpace: 'pre-wrap', wordBreak: 'break-word', fontSize: 12.5, lineHeight: 1.5 }}
      >
        {out || <span style={{ color: 'var(--island-muted)' }}>Результат</span>}
      </div>

      <div style={{ fontSize: 11, color: 'var(--island-muted)' }}>
        {words} {plural(words, 'слово', 'слова', 'слов')} · {text.length}{' '}
        {plural(text.length, 'символ', 'символа', 'символов')}
      </div>

      <div className="island-foot">Вставьте текст и примените операцию · копия — в буфер</div>
    </div>
  );
}

export default TextToolsTab;
