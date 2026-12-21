// The data of the hall views of the new styles (styles phase 1): every view draws the SAME seats and calls the SAME
// actions as the PC map (start, end, +30 min, pause, transfer, check-in through the PC menu). This file only derives:
// the state of a seat, the time left, the player and the zone groups with their price now.
import type { ReactNode } from 'react';
import type { Permissions } from '../api';
import type { Tariff } from '../billing';
import type { PcEvent } from '../events-tab';
import { clock, fmt, t } from '../i18n';
import type { BarOrder } from '../orders-tab';
import type { PcReservation } from '../reservations';

export type HallDevice = {
  id: string; hostname: string; status: string; zoneId: string | null; zoneName: string | null; zoneColor: string | null;
  occupancyStatus: string; activeSessionId: string | null; activeUserId: string | null; sessionEndUtc: string | null;
  enrollment?: string; sessionPausedUtc?: string | null; sessionLabel?: string | null; sessionIsPackage?: boolean;
  currentGame?: string | null; currentGameColor?: string | null; reservation?: PcReservation | null; event?: PcEvent | null;
  /** The place of the seat on the Lanshift hall map: the top left corner in px on the 20 px grid (null: not placed). */
  positionX?: number | null; positionY?: number | null;
};
export type HallZone = { id: string; name: string; color: string; sortOrder: number };
export type HallSession = {
  id: string; deviceId: string; status: string; startUtc: string; endUtc: string | null; username: string | null; userId: string | null;
  tariffName: string | null; packageName?: string | null; paymentMethod?: string | null; isPrepaid: boolean; currentCost?: number | null;
  limitToBalance?: boolean; balanceEndUtc?: string | null; pausedUtc?: string | null;
};
export type HallRevenue = { today: number; week: number; month: number; currency: string };

export type SeatState = 'busy' | 'paused' | 'free' | 'offline' | 'pending';

export type Seat = {
  d: HallDevice;
  id: string;
  host: string;
  /** The number of the seat in its zone: "STD-07" gives "07", "VIP-3" gives "3"; a name without a number gives the name. */
  num: string;
  zoneIndex: number;
  state: SeatState;
  /** A session with an end that ends within 10 minutes (and is not paused). */
  soon: boolean;
  /** A session without an end (paid at the end). */
  open: boolean;
  /** Minutes left (a paused session keeps the minutes it had at the pause); null without an end. */
  left: number | null;
  /** The end of the session (the planned end of a session from the balance). */
  endUtc: string | null;
  startUtc: string | null;
  player: string | null;
  guest: boolean;
  game: string | null;
  gameColor: string | null;
  label: string | null;
  isPackage: boolean;
  session: HallSession | null;
  payment: string | null;
  /** Current cost of an open session. */
  cost: number | null;
  resv: PcReservation | null;
  event: PcEvent | null;
};

export type ZoneGroup = { id: string | null; name: string; color: string; index: number; seats: Seat[]; price: number | null; busy: number; free: number };

export type Hall = {
  seats: Seat[];
  zones: ZoneGroup[];
  /** Busy seats with an end, the nearest end first (also the paused ones, by their time left). */
  byEnd: Seat[];
  timed: Seat[];
  openSeats: Seat[];
  pausedSeats: Seat[];
  free: Seat[];
  counts: { busy: number; free: number; paused: number; offline: number; online: number; total: number };
};

/** What every hall view gets from the admin page. */
export type HallProps = {
  hall: Hall;
  can: Permissions;
  now: number;
  revenue: HallRevenue | null;
  orders: BarOrder[];
  /** The id of the seat whose PC menu is open. */
  menuFor: string | null;
  /** Opens or closes the PC menu of a seat (all commands: lock, power, transfer, check-in...). */
  toggleMenu: (id: string) => void;
  /** The PC menu (a popover) of a seat; render it inside the seat element, which is position: relative. */
  menu: (seat: Seat) => ReactNode;
  start: (seat: Seat) => void;
  extend: (seat: Seat, minutes: number) => void;
  end: (seat: Seat) => void;
  pause: (seat: Seat) => void;
  /**
   * Saves seat positions of the Lanshift hall map (PUT /api/devices/{id}/position) and refreshes the data; resolves to the
   * ids that the server did not take. Only for staff who may manage PCs (Owner, Manager, Tech); else undefined.
   */
  savePositions?: (moves: { id: string; x: number; y: number }[]) => Promise<string[]>;
};

const minutesLeft = (endUtc: string | null, pausedUtc: string | null | undefined, now: number) =>
  endUtc ? Math.max(0, Math.floor((new Date(endUtc).getTime() - (pausedUtc ? new Date(pausedUtc).getTime() : now)) / 60000)) : null;

/** "STD-07" -> "07", "VIP-3" -> "3", "PC12" -> "12". */
export const seatNumber = (host: string) => /(\d+)\s*$/.exec(host)?.[1] ?? host;

/** The tariff of a zone: its default tariff, else its first by name, else the club default (like the server and HappyHourStrip). */
export function zoneTariff(tariffs: Tariff[], zoneId: string | null): Tariff | undefined {
  const own = zoneId ? tariffs.filter(x => x.zoneId === zoneId).sort((a, b) => Number(b.isDefault) - Number(a.isDefault) || a.name.localeCompare(b.name)) : [];
  return own[0] ?? tariffs.find(x => x.isDefault && !x.zoneId) ?? tariffs.find(x => x.isDefault);
}

export function buildHall(devices: HallDevice[], zones: HallZone[], sessions: HallSession[], tariffs: Tariff[], now: number): Hall {
  const zoneList = [...zones].sort((a, b) => a.sortOrder - b.sortOrder || a.name.localeCompare(b.name));
  const zoneIndex = (id: string | null) => { const i = zoneList.findIndex(z => z.id === id); return i < 0 ? zoneList.length : i; };
  const bySession = new Map(sessions.filter(s => s.status === 'active').map(s => [s.deviceId, s]));

  const seats: Seat[] = devices.map(d => {
    const s = bySession.get(d.id) ?? null;
    const paused = !!d.sessionPausedUtc;
    const busy = d.occupancyStatus === 'occupied' || !!d.activeSessionId;
    const state: SeatState = d.enrollment === 'pending' ? 'pending' : busy ? (paused ? 'paused' : 'busy')
      : d.status !== 'online' || d.occupancyStatus === 'offline' ? 'offline' : 'free';
    const endUtc = d.sessionEndUtc ?? s?.endUtc ?? s?.balanceEndUtc ?? null;
    const left = busy ? minutesLeft(endUtc, d.sessionPausedUtc, now) : null;
    const player = busy ? (s?.username ?? null) : null;
    return {
      d, id: d.id, host: d.hostname, num: seatNumber(d.hostname), zoneIndex: zoneIndex(d.zoneId), state,
      soon: state === 'busy' && left !== null && left <= 10, open: busy && !endUtc, left, endUtc, startUtc: s?.startUtc ?? null,
      player, guest: busy && !player && !d.activeUserId, game: busy ? d.currentGame ?? null : null, gameColor: d.currentGameColor ?? null,
      label: d.sessionLabel ?? s?.packageName ?? s?.tariffName ?? null, isPackage: !!d.sessionIsPackage || !!s?.packageName,
      session: s, payment: s?.limitToBalance ? 'balance' : s?.paymentMethod ?? null,
      cost: s && !s.isPrepaid ? s.currentCost ?? null : null, resv: d.reservation ?? null, event: d.event ?? null,
    };
  }).sort((a, b) => a.zoneIndex - b.zoneIndex || a.host.localeCompare(b.host, undefined, { numeric: true }));

  const raw: { id: string | null; name: string; color: string; index: number; seats: Seat[] }[] = zoneList.map((z, i) =>
    ({ id: z.id, name: z.name, color: z.color, index: i, seats: seats.filter(s => s.d.zoneId === z.id) }));
  raw.push({ id: null, name: t.devices.noZone, color: '', index: zoneList.length, seats: seats.filter(s => !zoneList.some(z => z.id === s.d.zoneId)) });
  const groups: ZoneGroup[] = raw
    .filter(g => g.seats.length > 0)
    .map(g => ({
      ...g, price: zoneTariff(tariffs, g.id)?.priceNow ?? null,
      busy: g.seats.filter(s => s.state === 'busy' || s.state === 'paused').length, free: g.seats.filter(s => s.state === 'free').length,
    }));

  const timed = seats.filter(s => s.state === 'busy' && s.left !== null).sort((a, b) => (a.left ?? 0) - (b.left ?? 0) || a.host.localeCompare(b.host));
  const pausedSeats = seats.filter(s => s.state === 'paused');
  return {
    seats, zones: groups, timed, pausedSeats,
    byEnd: [...timed, ...pausedSeats.filter(s => s.left !== null)].sort((a, b) => (a.left ?? 0) - (b.left ?? 0)),
    openSeats: seats.filter(s => s.state === 'busy' && s.left === null),
    free: seats.filter(s => s.state === 'free'),
    counts: {
      busy: seats.filter(s => s.state === 'busy').length, free: seats.filter(s => s.state === 'free').length,
      paused: pausedSeats.length, offline: seats.filter(s => s.state === 'offline').length,
      online: devices.filter(d => d.status === 'online').length, total: devices.length,
    },
  };
}

/** "1:12" (hours and minutes) for the clocks of the styles. */
export const hm = (minutes: number | null) => minutes === null ? '—' : `${Math.floor(minutes / 60)}:${String(minutes % 60).padStart(2, '0')}`;

/** "28 хв", "1 год 03 хв" (the words of the PC map). */
export const leftText = (minutes: number | null) => minutes === null ? t.styles.openLong
  : minutes >= 60 ? fmt(t.ago.hm, { h: Math.floor(minutes / 60), m: String(minutes % 60).padStart(2, '0') }) : fmt(t.ago.m, { m: minutes });

/** The end time in the club zone, "20:54". */
export const endClock = (s: Seat) => (s.endUtc ? clock(s.endUtc) : '—');

/** The player, or "Гість" for a guest session, or null for a free seat. */
export const who = (s: Seat) => s.player ?? (s.state === 'busy' || s.state === 'paused' ? t.guest : null);

/** A short note for a free seat: its reservation, event or approval. */
export function freeNote(s: Seat): string | null {
  if (s.state === 'pending') return t.styles.pending;
  if (s.event) return fmt(t.styles.eventAt, { start: s.event.startLocal, end: s.event.endLocal });
  if (s.resv) return s.resv.held ? fmt(t.styles.heldFor, { name: s.resv.name }) : fmt(t.styles.reservedAt, { time: s.resv.startLocal });
  return null;
}

/** The payment of a session in a few words (from the balance, cash, card). */
export const paymentText = (s: Seat) => s.payment ? (t.msgPaid[s.payment] ?? s.payment) : s.open ? t.styles.openLong : '';

/** A short game label for small tiles: "Counter-Strike 2" -> "CS2", "Dota 2" -> "D2", "Valorant" -> "VAL". */
export function gameShort(game: string | null): string {
  if (!game) return '';
  const words = game.replace(/[:.]/g, ' ').split(/\s+/).filter(Boolean);
  if (words.length === 1) return words[0].slice(0, 4).toUpperCase();
  return words.map(w => (/^\d+$/.test(w) ? w : w[0])).join('').slice(0, 4).toUpperCase();
}

/** The price per hour now of the zone of a seat (its zone tariff), or null. */
export const zonePrice = (p: HallProps, s: Seat) => p.hall.zones.find(z => z.id === (s.d.zoneId ?? null))?.price ?? null;

/** The zone colour of a style by the order of the zone (the style's team colours), as a CSS value. */
export const zoneVar = (index: number) => `var(--zone-${(index % 4) + 1})`;
