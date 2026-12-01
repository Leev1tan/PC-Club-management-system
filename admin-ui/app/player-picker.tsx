'use client';
import { useEffect, useId, useState } from 'react';
import { getJson } from './api';
import { cash, t } from './i18n';

/** A player as the search of the server returns it (GET /api/users/search). */
export type PickedPlayer = { id: string; username: string; displayName: string; balance: number; bonusPoints: number; debt?: number };

/**
 * The player field of the dialogs (UX review open 4): a search box. The server searches the nickname and the name (at
 * least 2 letters, at most 20 players), so the page never loads every player. Arrow keys and Enter choose a player;
 * Esc closes the list first (the dialog stays open). value null = no player (a guest where the dialog allows one).
 */
export function PlayerPicker({ value, onChange, label = t.pickPlayer.label, guest = true }: {
  value: PickedPlayer | null; onChange: (player: PickedPlayer | null) => void; label?: string; guest?: boolean;
}) {
  const id = useId();
  const [text, setText] = useState('');
  const [results, setResults] = useState<PickedPlayer[] | null>(null);
  const [busy, setBusy] = useState(false);
  const [active, setActive] = useState(0);
  const [open, setOpen] = useState(false);

  useEffect(() => {
    const q = text.trim();
    if (q.length < 2) { setResults(null); setBusy(false); return; }
    let live = true;
    setBusy(true);
    // The search starts 250 ms after the last key, not on every key
    const timer = setTimeout(async () => {
      const list = await getJson<PickedPlayer[]>(`/api/users/search?q=${encodeURIComponent(q)}`);
      if (!live) return;
      setResults(list ?? []);
      setActive(0);
      setOpen(true);
      setBusy(false);
    }, 250);
    return () => { live = false; clearTimeout(timer); };
  }, [text]);

  const pick = (p: PickedPlayer) => { onChange(p); setText(''); setResults(null); setOpen(false); };

  if (value) {
    return (
      <div className="form-group">
        <span className="form-label">{label}</span>
        <div className="picker-chosen">
          <span className="picker-chosen-text">
            <strong>{value.displayName}</strong> @{value.username} · {cash(value.balance)} + {cash(value.bonusPoints)} {t.player.bonus.toLowerCase()}
            {(value.debt ?? 0) > 0 && <> · <span className="money-minus">{t.player.debtShort} {cash(value.debt)}</span></>}
          </span>
          <button type="button" className="btn btn-sm" onClick={() => onChange(null)}>{t.pickPlayer.clear}</button>
        </div>
      </div>
    );
  }

  const list = open && results && results.length > 0 ? results : null;
  const onKey = (e: React.KeyboardEvent<HTMLInputElement>) => {
    if (e.key === 'Escape' && list) { e.preventDefault(); setOpen(false); return; } // the dialog handles the next Esc
    if (!list) return;
    if (e.key === 'ArrowDown') { e.preventDefault(); setActive(i => Math.min(list.length - 1, i + 1)); }
    else if (e.key === 'ArrowUp') { e.preventDefault(); setActive(i => Math.max(0, i - 1)); }
    else if (e.key === 'Enter') { e.preventDefault(); pick(list[active]); }
  };
  const q = text.trim();
  return (
    <div className="form-group picker">
      <label className="form-label" htmlFor={id}>{label}</label>
      <input id={id} className="form-input" type="search" autoComplete="off" role="combobox" aria-autocomplete="list"
        aria-expanded={!!list} aria-controls={`${id}-list`} aria-activedescendant={list ? `${id}-o${active}` : undefined}
        placeholder={t.pickPlayer.placeholder} value={text}
        onChange={e => { setText(e.target.value); setOpen(true); }} onKeyDown={onKey} onFocus={() => setOpen(true)} onBlur={() => setOpen(false)} />
      {list && (
        <ul id={`${id}-list`} role="listbox" className="picker-list">
          {list.map((p, i) => (
            <li key={p.id} id={`${id}-o${i}`} role="option" aria-selected={i === active} className={`picker-option ${i === active ? 'active' : ''}`}
              onMouseDown={e => { e.preventDefault(); pick(p); }} onMouseEnter={() => setActive(i)}>
              <span><strong>{p.displayName}</strong> @{p.username}</span>
              <span className="picker-option-sub">{cash(p.balance)}{(p.debt ?? 0) > 0 ? ` · ${t.player.debtShort} ${cash(p.debt)}` : ''}</span>
            </li>
          ))}
        </ul>
      )}
      <div className="form-hint" aria-live="polite">
        {q.length > 0 && q.length < 2 ? t.pickPlayer.tooShort
          : busy ? t.pickPlayer.searching
          : results && results.length === 0 ? t.pickPlayer.none
          : results && results.length >= 20 ? t.pickPlayer.hint
          : guest ? t.pickPlayer.guest : ''}
      </div>
    </div>
  );
}
