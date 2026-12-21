'use client';
// Lanshift (/root/lanshift-design/DESIGN.md): the hall map. The owner arranges it: every seat is a tile on a 20 px snap
// grid, and every zone is a room, a quiet outline around its seats with the zone name and the seat count.
//   Live: the state of every seat; a click opens the PC menu (the same actions as the PC map).
//   Edit layout (staff who may manage PCs: Owner, Manager, Tech, the DeviceAdmin policy of the server): the dot grid,
//   drag a seat (pointer events) or move the selected seat with the arrow keys, 20 px a step; Undo takes back one
//   step; Cancel restores the saved layout; Save layout writes the changed seats (PUT /api/devices/{id}/position).
// A position is the top left corner of the tile in px on the 20 px grid (Device.PositionX / PositionY). A seat without
// a position stands in a default grid by zone, below the placed seats, so the map is never empty; the first Save layout
// writes those seats too, so the layout stays where the staff saw it.
import { Fragment, ReactNode, useEffect, useMemo, useRef, useState } from 'react';
import { fmt, money, t } from '../i18n';
import { Icon } from '../icons';
import { HallProps, Seat, ZoneGroup, zonePrice } from './model';
import { StartButton, seatProps } from './parts';

import './lanshift.css';

export const GRID = 20;
const TILE_W = 80, TILE_H = 96;          // the seat tile
const PITCH_X = 100, PITCH_Y = 120;      // the default grid: one seat every 100 x 120 px
const ROOM_PAD = 20, ROOM_HEAD = 20;     // the room outline: 20 px around the seats, plus a 20 px band for the label
const ENDING = 15;                       // minutes: a session with 15 minutes or less is "ending"
const COLS = 8, SHELF = 1100;            // the default grid: at most 8 seats in a row, rooms side by side up to 1100 px
const EDIT_ROOM = 2 * PITCH_X;           // free space right and below the layout in Edit mode

export type Pos = { x: number; y: number };
export type SeatMove = { id: string; x: number; y: number };
type Kind = 'free' | 'busy' | 'end' | 'open' | 'paused' | 'book' | 'off';

const snap = (v: number) => Math.round(v / GRID) * GRID;
const ceilGrid = (v: number) => Math.ceil(v / GRID) * GRID;
const clampPos = (p: Pos): Pos => ({ x: Math.max(ROOM_PAD, snap(p.x)), y: Math.max(ROOM_PAD + ROOM_HEAD, snap(p.y)) });
const same = (a: Pos | null | undefined, b: Pos | null | undefined) => !!a && !!b && a.x === b.x && a.y === b.y;
const L = () => t.styles.lanshift;

/** The stored position of a seat, or null when the server has none. */
export const storedPos = (s: Seat): Pos | null =>
  typeof s.d.positionX === 'number' && typeof s.d.positionY === 'number' ? { x: s.d.positionX, y: s.d.positionY } : null;

/**
 * The position of every seat: the stored one, else a default grid by zone. The default rooms stand side by side (a new
 * shelf when the row would pass 1100 px) below the placed seats, so they never cover a placed seat.
 */
export function basePositions(zones: ZoneGroup[]): Map<string, Pos> {
  const out = new Map<string, Pos>();
  let bottom = -1;
  for (const z of zones) for (const s of z.seats) {
    const p = storedPos(s);
    if (p) { out.set(s.id, p); bottom = Math.max(bottom, p.y + TILE_H); }
  }
  let top = bottom < 0 ? 0 : ceilGrid(bottom) + ROOM_PAD + GRID;
  let left = 0, shelf = 0;
  for (const z of zones) {
    const rest = z.seats.filter(s => !out.has(s.id));
    if (rest.length === 0) continue;
    const cols = Math.min(COLS, rest.length), rows = Math.ceil(rest.length / cols);
    const w = (cols - 1) * PITCH_X + TILE_W + 2 * ROOM_PAD;
    const h = ROOM_HEAD + ROOM_PAD + (rows - 1) * PITCH_Y + ceilGrid(TILE_H) + ROOM_PAD;
    if (left > 0 && left + w > SHELF) { top += shelf + GRID; left = 0; shelf = 0; }
    rest.forEach((s, i) => out.set(s.id, {
      x: left + ROOM_PAD + (i % cols) * PITCH_X,
      y: top + ROOM_HEAD + ROOM_PAD + Math.floor(i / cols) * PITCH_Y,
    }));
    left += w + GRID;
    shelf = Math.max(shelf, h);
  }
  return out;
}

/** The outline of a room: the bounding box of its seats, 20 px around them and the label band on top. */
export function roomRect(points: Pos[]) {
  const x0 = Math.min(...points.map(p => p.x)) - ROOM_PAD;
  const y0 = Math.min(...points.map(p => p.y)) - ROOM_PAD - ROOM_HEAD;
  const x1 = ceilGrid(Math.max(...points.map(p => p.x)) + TILE_W) + ROOM_PAD;
  const y1 = ceilGrid(Math.max(...points.map(p => p.y)) + TILE_H) + ROOM_PAD;
  return { x: x0, y: y0, w: x1 - x0, h: y1 - y0 };
}

/** The state of a seat on the map. "Over time" is not here: the server ends a prepaid session at its end. */
function kindOf(s: Seat): Kind {
  if (s.state === 'offline' || s.state === 'pending') return 'off';
  if (s.state === 'paused') return 'paused';
  if (s.state === 'busy') return s.left === null ? 'open' : s.left <= ENDING ? 'end' : 'busy';
  return s.resv?.held || s.event?.held ? 'book' : 'free';
}

const hh = (m: number) => `${String(Math.floor(m / 60)).padStart(2, '0')}:${String(m % 60).padStart(2, '0')}`;
/** Whole money as "80" (the Lanshift format), else the two decimals of the product. */
const whole = (n: number) => (Number.isInteger(n) ? String(n).replace(/\B(?=(\d{3})+(?!\d))/g, ' ') : money(n));

/** How much of the paid time is left, 0-100: the time line of the tile. */
function linePct(s: Seat): number {
  if (s.left === null) return 0;
  const start = s.startUtc ? new Date(s.startUtc).getTime() : NaN;
  const end = s.endUtc ? new Date(s.endUtc).getTime() : NaN;
  const total = end > start ? (end - start) / 60000 : 180;
  return Math.max(0, Math.min(100, Math.round((s.left / total) * 100)));
}

/** The big figure and the small line of a tile. */
function tileText(s: Seat, k: Kind, price: number | null, now: number): { big: string; small: string; mono: boolean } {
  const perHour = price !== null ? fmt(t.styles.perHour, { price: whole(price) }) : '';
  switch (k) {
    case 'free': return { big: L().free, small: perHour, mono: true };
    case 'busy': case 'end': return { big: hh(s.left ?? 0), small: perHour, mono: true };
    case 'paused': return { big: s.left === null ? '—' : hh(s.left), small: L().paused, mono: false };
    case 'open': {
      const start = s.startUtc ? new Date(s.startUtc).getTime() : NaN;
      // The time played: a session without an end has no time left (the word "open" says so; a + does not fit the tile)
      return { big: start <= now ? hh(Math.floor((now - start) / 60000)) : '—', small: L().open, mono: false };
    }
    case 'book': return { big: s.resv?.held ? s.resv.startLocal : s.event?.startLocal ?? '—', small: L().booked, mono: false };
    default: return { big: '—', small: s.state === 'pending' ? L().pending : L().offline, mono: false };
  }
}

function Tile({ s, k, pos, price, now, className, extra, children }: {
  s: Seat; k: Kind; pos: Pos; price: number | null; now: number; className?: string;
  extra?: React.HTMLAttributes<HTMLDivElement> & { 'data-pc'?: string }; children?: ReactNode;
}) {
  const text = tileText(s, k, price, now);
  return (
    <div className={`ls-seat ${k} ${className ?? ''}`} style={{ left: pos.x, top: pos.y }} {...extra}>
      <span className="ls-id">{s.host}</span>
      <span className={`ls-t ${k === 'free' ? 'word' : ''} ${k === 'free' && text.big.length > 5 ? 'long' : ''}`}>{text.big}</span>
      <span className={`ls-p ${text.mono ? 'mono' : ''}`}>{text.small}</span>
      <span className="ls-line" aria-hidden="true">{(k === 'busy' || k === 'end' || k === 'paused') && <i style={{ width: `${linePct(s)}%` }} />}</span>
      {children}
    </div>
  );
}

export function LanshiftHall({ p, banner }: { p: HallProps; banner?: ReactNode }) {
  const canEdit = !!p.savePositions;
  const [mode, setMode] = useState<'live' | 'edit'>('live');
  const [edit, setEdit] = useState<{ draft: Record<string, Pos>; history: Record<string, Pos>[] }>({ draft: {}, history: [] });
  const [sel, setSel] = useState<string | null>(null);
  const [drag, setDrag] = useState<{ id: string; pos: Pos; from: Pos } | null>(null);
  const [saving, setSaving] = useState(false);
  const grab = useRef<{ id: string; px: number; py: number; from: Pos; moved: boolean } | null>(null);

  const zones = p.hall.zones;
  const base = useMemo(() => basePositions(zones), [zones]);
  const baseRef = useRef(base);
  baseRef.current = base;
  const posOf = (id: string): Pos => edit.draft[id] ?? base.get(id) ?? { x: ROOM_PAD, y: ROOM_PAD + ROOM_HEAD };
  const shown = (id: string): Pos => (drag?.id === id ? drag.pos : posOf(id));

  // A staff member who lost the right to edit (another role after a refresh) goes back to Live
  useEffect(() => { if (!canEdit && mode === 'edit') setMode('live'); }, [canEdit, mode]);

  const move = (id: string, to: Pos) => setEdit(e => {
    const from = e.draft[id] ?? baseRef.current.get(id);
    const next = clampPos(to);
    return same(from, next) ? e : { draft: { ...e.draft, [id]: next }, history: [...e.history, e.draft] };
  });
  const undo = () => setEdit(e => (e.history.length ? { draft: e.history[e.history.length - 1], history: e.history.slice(0, -1) } : e));
  const reset = () => { setEdit({ draft: {}, history: [] }); setSel(null); setDrag(null); grab.current = null; };

  // The seats whose shown position is not the stored one (a seat without a stored position counts: the first save fixes it)
  const seats = p.hall.seats;
  const changes: SeatMove[] = mode === 'edit' ? seats.filter(s => !same(storedPos(s), posOf(s.id))).map(s => ({ id: s.id, ...posOf(s.id) })) : [];
  const unplaced = seats.some(s => !storedPos(s));
  const dirty = edit.history.length > 0;

  const toEdit = () => { if (p.menuFor) p.toggleMenu(p.menuFor); reset(); setMode('edit'); };
  const toLive = () => { if (dirty && !window.confirm(L().discard)) return; reset(); setMode('live'); };
  const save = async () => {
    if (!p.savePositions || changes.length === 0) return;
    setSaving(true);
    const failed = await p.savePositions(changes);
    setSaving(false);
    if (failed.length === 0) { reset(); setMode('live'); return; }
    // Keep the seats that the server did not take, so a second Save layout can try them again
    setEdit({ draft: Object.fromEntries(changes.filter(c => failed.includes(c.id)).map(c => [c.id, { x: c.x, y: c.y }])), history: [] });
  };

  // Ctrl+Z (Cmd+Z) is Undo while the layout is edited
  useEffect(() => {
    if (mode !== 'edit') return;
    const onKey = (e: KeyboardEvent) => {
      if ((e.ctrlKey || e.metaKey) && !e.shiftKey && e.key.toLowerCase() === 'z' && !document.querySelector('.app-layout .modal-overlay')) {
        e.preventDefault();
        undo();
      }
    };
    window.addEventListener('keydown', onKey);
    return () => window.removeEventListener('keydown', onKey);
  }, [mode]);

  // Rooms: one outline per zone around its seats; a lifted seat changes its room only when it is put down
  const rooms = zones.map(z => ({ z, r: roomRect(z.seats.map(s => posOf(s.id))) }));
  const minX = Math.min(0, ...rooms.map(x => x.r.x)), minY = Math.min(0, ...rooms.map(x => x.r.y));
  const off = { x: -minX, y: -minY };   // stored positions near the corner would put a room label outside the canvas
  const width = Math.max(TILE_W, ...rooms.map(x => x.r.x + x.r.w)) + off.x + (mode === 'edit' ? EDIT_ROOM : 0);
  const height = Math.max(TILE_H, ...rooms.map(x => x.r.y + x.r.h)) + off.y + (mode === 'edit' ? EDIT_ROOM : 0);
  const at = (q: Pos): Pos => ({ x: q.x + off.x, y: q.y + off.y });

  const kinds = seats.map(s => kindOf(s));
  const count = (k: Kind | Kind[]) => kinds.filter(x => (Array.isArray(k) ? k.includes(x) : x === k)).length;
  const selSeat = sel ? seats.find(s => s.id === sel) ?? null : null;

  // Edit mode: pointer events on the seat (mouse, pen and touch), the arrow keys on the focused seat
  const editProps = (s: Seat) => ({
    role: 'button' as const,
    tabIndex: 0,
    'aria-pressed': sel === s.id,
    'aria-label': `${s.host}, ${posOf(s.id).x}, ${posOf(s.id).y}`,
    'data-pc': s.id,
    onFocus: () => setSel(s.id),
    onPointerDown: (e: React.PointerEvent<HTMLDivElement>) => {
      if (e.button !== 0) return;
      e.preventDefault();
      e.currentTarget.setPointerCapture(e.pointerId);
      e.currentTarget.focus();
      setSel(s.id);
      grab.current = { id: s.id, px: e.clientX, py: e.clientY, from: posOf(s.id), moved: false };
    },
    onPointerMove: (e: React.PointerEvent<HTMLDivElement>) => {
      const g = grab.current;
      if (!g || g.id !== s.id) return;
      const dx = e.clientX - g.px, dy = e.clientY - g.py;
      if (!g.moved && Math.abs(dx) + Math.abs(dy) < 4) return;
      g.moved = true;
      setDrag({ id: s.id, from: g.from, pos: clampPos({ x: g.from.x + dx, y: g.from.y + dy }) });
    },
    onPointerUp: (e: React.PointerEvent<HTMLDivElement>) => {
      const g = grab.current;
      grab.current = null;
      setDrag(null);
      if (g && g.id === s.id && g.moved) move(s.id, { x: g.from.x + e.clientX - g.px, y: g.from.y + e.clientY - g.py });
    },
    onPointerCancel: () => { grab.current = null; setDrag(null); },
    onKeyDown: (e: React.KeyboardEvent<HTMLDivElement>) => {
      const step = ({ ArrowLeft: [-1, 0], ArrowRight: [1, 0], ArrowUp: [0, -1], ArrowDown: [0, 1] } as Record<string, number[]>)[e.key];
      if (!step) return;
      e.preventDefault();
      const q = posOf(s.id);
      move(s.id, { x: q.x + step[0] * GRID, y: q.y + step[1] * GRID });
    },
  });

  const selPos = selSeat ? posOf(selSeat.id) : null;
  const selWas = selSeat ? storedPos(selSeat) : null;
  return (
    <div className={`hv hv-lanshift ${mode}`}>
      <div className="ls-head">
        <h1 className="page-title">{L().map}</h1>
        {canEdit && (
          <div className="ls-seg" role="group" aria-label={L().modes}>
            <button type="button" aria-pressed={mode === 'live'} className={mode === 'live' ? 'on' : ''} onClick={() => mode === 'edit' && toLive()}>{L().live}</button>
            <button type="button" aria-pressed={mode === 'edit'} className={mode === 'edit' ? 'on' : ''} onClick={() => mode === 'live' && toEdit()}>{L().edit}</button>
          </div>
        )}
        <span className="ls-grow" />
        {mode === 'live' ? <StartButton p={p} /> : <>
          <button type="button" className="btn" onClick={undo} disabled={!dirty || saving}><Icon name="undo" /> {L().undo}</button>
          <button type="button" className="btn" onClick={() => { reset(); setMode('live'); }} disabled={saving}>{L().cancel}</button>
          <button type="button" className="btn btn-primary" onClick={save} disabled={changes.length === 0 || saving}>{L().save}</button>
        </>}
      </div>

      {mode === 'live' ? (
        <div className="ls-legend" aria-label={L().map}>
          <span><b>{seats.length}</b> {L().seats}</span>
          <span><i className="ls-sw busy" /><b>{count(['busy', 'open'])}</b> {L().busy}</span>
          <span className="e"><i className="ls-sw end" /><b>{count('end')}</b> {L().ending}</span>
          <span className="f"><i className="ls-sw free" /><b>{count('free')}</b> {L().freeN}</span>
          <span><i className="ls-sw book" /><b>{count('book')}</b> {L().bookedN}</span>
          {count('paused') > 0 && <span><i className="ls-sw paused" /><b>{count('paused')}</b> {L().pausedN}</span>}
          <span className="o"><i className="ls-sw off" /><b>{count('off')}</b> {L().offlineN}</span>
          <span className="ls-legend-note">{L().legendEnding}</span>
        </div>
      ) : (
        <div className="ls-editbar">
          <span className="ls-selected">
            {selSeat && selPos ? <>
              <b>{fmt(L().selected, { host: selSeat.host, zone: selSeat.d.zoneName ?? t.devices.noZone, x: selPos.x, y: selPos.y })}</b>
              {selWas && !same(selWas, selPos) && <span className="ls-was">{fmt(L().was, { x: selWas.x, y: selWas.y })}</span>}
            </> : L().none}
          </span>
          <span className="ls-changed">{fmt(L().changed, { n: changes.length })}</span>
          <p className="ls-hint">{L().editHint}{unplaced ? ` ${L().firstSave}` : ''}</p>
        </div>
      )}

      {mode === 'live' && banner}

      <div className="ls-viewport">
        <div className={`ls-canvas ${mode === 'edit' ? 'grid' : ''}`} style={{ width, height }} aria-label={L().map}>
          {rooms.map(({ z, r }) => (
            <div key={z.id ?? 'none'} className="ls-room" style={{ left: r.x + off.x, top: r.y + off.y, width: r.w, height: r.h }}>
              <span className="ls-room-label">{z.name}<em>{z.seats.length}</em></span>
            </div>
          ))}
          {seats.map((s, i) => {
            const k = kinds[i];
            const price = zonePrice(p, s);
            if (mode === 'live') {
              return (
                <Tile key={s.id} s={s} k={k} pos={at(posOf(s.id))} price={price} now={p.now}
                  className={p.menuFor === s.id ? 'sel' : ''} extra={seatProps(p, s)}>{p.menu(s)}</Tile>
              );
            }
            const lifted = drag && drag.id === s.id ? drag : null;
            return (
              <Fragment key={s.id}>
                {lifted && <div className="ls-slot" style={{ left: at(lifted.from).x, top: at(lifted.from).y }} aria-hidden="true" />}
                <Tile s={s} k={k} pos={at(shown(s.id))} price={price} now={p.now}
                  className={`${sel === s.id ? 'sel' : ''} ${lifted ? 'drag' : ''}`} extra={editProps(s)} />
              </Fragment>
            );
          })}
        </div>
      </div>
    </div>
  );
}
