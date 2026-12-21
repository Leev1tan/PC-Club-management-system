'use client';
// Lanshift (/root/lanshift-design/DESIGN.md): the hall map. Every seat is a tile on a 20 px snap grid, and every zone
// is a room, a quiet outline around its seats with the zone name and the seat count. Live shows the state of every seat;
// a click opens the PC menu (the same actions as the PC map).
// A position is the top left corner of the tile in px on the 20 px grid (Device.PositionX / PositionY). A seat without
// a position stands in a default grid by zone, below the placed seats, so the map is never empty.
import { ReactNode, useMemo } from 'react';
import { fmt, money, t } from '../i18n';
import { HallProps, Seat, ZoneGroup, zonePrice } from './model';
import { StartButton, seatProps } from './parts';

import './lanshift.css';

export const GRID = 20;
const TILE_W = 80, TILE_H = 96;          // the seat tile
const PITCH_X = 100, PITCH_Y = 120;      // the default grid: one seat every 100 x 120 px
const ROOM_PAD = 20, ROOM_HEAD = 20;     // the room outline: 20 px around the seats, plus a 20 px band for the label
const ENDING = 15;                       // minutes: a session with 15 minutes or less is "ending"
const COLS = 8, SHELF = 1100;            // the default grid: at most 8 seats in a row, rooms side by side up to 1100 px

export type Pos = { x: number; y: number };
type Kind = 'free' | 'busy' | 'end' | 'open' | 'paused' | 'book' | 'off';

const ceilGrid = (v: number) => Math.ceil(v / GRID) * GRID;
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
      return { big: start <= now ? `+${hh(Math.floor((now - start) / 60000))}` : '—', small: L().open, mono: false };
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
      <span className={`ls-t ${k === 'free' ? 'word' : ''}`}>{text.big}</span>
      <span className={`ls-p ${text.mono ? 'mono' : ''}`}>{text.small}</span>
      <span className="ls-line" aria-hidden="true">{(k === 'busy' || k === 'end' || k === 'paused') && <i style={{ width: `${linePct(s)}%` }} />}</span>
      {children}
    </div>
  );
}

export function LanshiftHall({ p, banner }: { p: HallProps; banner?: ReactNode }) {
  const zones = p.hall.zones;
  const base = useMemo(() => basePositions(zones), [zones]);
  const posOf = (id: string): Pos => base.get(id) ?? { x: ROOM_PAD, y: ROOM_PAD + ROOM_HEAD };
  const seats = p.hall.seats;

  // Rooms: one outline per zone around its seats
  const rooms = zones.map(z => ({ z, r: roomRect(z.seats.map(s => posOf(s.id))) }));
  const minX = Math.min(0, ...rooms.map(x => x.r.x)), minY = Math.min(0, ...rooms.map(x => x.r.y));
  const off = { x: -minX, y: -minY };   // stored positions near the corner would put a room label outside the canvas
  const width = Math.max(TILE_W, ...rooms.map(x => x.r.x + x.r.w)) + off.x;
  const height = Math.max(TILE_H, ...rooms.map(x => x.r.y + x.r.h)) + off.y;
  const at = (q: Pos): Pos => ({ x: q.x + off.x, y: q.y + off.y });

  const kinds = seats.map(s => kindOf(s));
  const count = (k: Kind | Kind[]) => kinds.filter(x => (Array.isArray(k) ? k.includes(x) : x === k)).length;
  return (
    <div className="hv hv-lanshift live">
      <div className="ls-head">
        <h1 className="page-title">{L().map}</h1>
        <span className="ls-grow" />
        <StartButton p={p} />
      </div>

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

      {banner}

      <div className="ls-viewport">
        <div className="ls-canvas" style={{ width, height }} aria-label={L().map}>
          {rooms.map(({ z, r }) => (
            <div key={z.id ?? 'none'} className="ls-room" style={{ left: r.x + off.x, top: r.y + off.y, width: r.w, height: r.h }}>
              <span className="ls-room-label">{z.name}<em>{z.seats.length}</em></span>
            </div>
          ))}
          {seats.map((s, i) => (
            <Tile key={s.id} s={s} k={kinds[i]} pos={at(posOf(s.id))} price={zonePrice(p, s)} now={p.now}
              className={p.menuFor === s.id ? 'sel' : ''} extra={seatProps(p, s)}>{p.menu(s)}</Tile>
          ))}
        </div>
      </div>
    </div>
  );
}
