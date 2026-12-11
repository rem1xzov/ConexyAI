import { useEffect, useState, type CSSProperties } from 'react';
import { Icon, IC } from '../icons';

const KEY = 'conexy-island-notes';

interface Note {
  id: string;
  title: string;
  body: string;
  at: number;
}

const area: CSSProperties = { width: '100%', display: 'block', resize: 'none', padding: 0, lineHeight: 1.5 };

function loadNotes(): Note[] {
  try {
    const raw = localStorage.getItem(KEY);
    if (!raw) return [];
    const parsed: unknown = JSON.parse(raw);
    if (!Array.isArray(parsed)) return [];
    return parsed.filter(
      (n): n is Note =>
        !!n && typeof n.id === 'string' && typeof n.title === 'string' &&
        typeof n.body === 'string' && typeof n.at === 'number',
    );
  } catch {
    return [];
  }
}

const newId = () => `${Date.now().toString(36)}-${Math.random().toString(36).slice(2, 8)}`;

export function NoteTab() {
  const [notes, setNotes] = useState<Note[]>(loadNotes);
  const [selectedId, setSelectedId] = useState<string | null>(null);

  useEffect(() => {
    try { localStorage.setItem(KEY, JSON.stringify(notes)); } catch { /* нет localStorage */ }
  }, [notes]);

  const selected = notes.find((n) => n.id === selectedId) ?? null;

  const addNote = () => {
    const note: Note = { id: newId(), title: '', body: '', at: Date.now() };
    setNotes((prev) => [note, ...prev]);
    setSelectedId(note.id);
  };

  const updateNote = (patch: { title?: string; body?: string }) => {
    if (!selectedId) return;
    setNotes((prev) => prev.map((n) => (n.id === selectedId ? { ...n, ...patch } : n)));
  };

  const deleteNote = (id: string) => {
    setNotes((prev) => prev.filter((n) => n.id !== id));
    if (selectedId === id) setSelectedId(null);
  };

  if (selected) {
    return (
      <div className="island-home">
        <div className="island-field">
          <input
            className="island-field__input"
            value={selected.title}
            onChange={(e) => updateNote({ title: e.target.value })}
            placeholder="Заголовок"
          />
        </div>
        <div className="island-cardblock">
          <textarea
            className="island-field__input"
            rows={6}
            value={selected.body}
            onChange={(e) => updateNote({ body: e.target.value })}
            placeholder="Текст заметки…"
            spellCheck={false}
            style={area}
          />
        </div>
        <div className="island-settings__actions">
          <button type="button" className="island-pill-btn island-pill-btn--primary" onClick={() => setSelectedId(null)}>
            Готово
          </button>
          <button type="button" className="island-pill-btn island-pill-btn--danger" onClick={() => deleteNote(selected.id)}>
            Удалить
          </button>
        </div>
        <div className="island-foot">Заметки хранятся локально на этом устройстве</div>
      </div>
    );
  }

  return (
    <div className="island-list">
      <div className="island-panel__head" style={{ justifyContent: 'flex-end' }}>
        <button type="button" className="island-round-btn" onClick={addNote} title="Новая заметка">
          <Icon d={IC.plus} size={15} />
        </button>
      </div>
      {notes.length === 0 ? (
        <div className="island-empty">Заметок нет — нажмите +, чтобы создать</div>
      ) : (
        notes.map((n) => (
          <div key={n.id} className="island-row island-row--btn" onClick={() => setSelectedId(n.id)}>
            <span className="island-row__icon"><Icon d={IC.note} size={15} /></span>
            <span className="island-row__text">
              <span className="island-row__title">{n.title.trim() || 'Без заголовка'}</span>
              <span className="island-row__sub">{n.body.replace(/\s+/g, ' ').trim() || 'Пусто'}</span>
            </span>
            <button
              type="button"
              className="island-row__action"
              title="Удалить"
              onClick={(e) => { e.stopPropagation(); deleteNote(n.id); }}
            >
              <Icon d={IC.trash} size={14} />
            </button>
          </div>
        ))
      )}
      <div className="island-foot">Заметки хранятся локально на этом устройстве</div>
    </div>
  );
}

export default NoteTab;
