'use client';
// A. Креслення залу / the hall drawing: the floor plan of the hall. Each zone is a room with its own floor, the desks
// stand in rows with their chairs, a busy desk has a dimension line for the time left, and the red revision cloud marks
// a desk with 10 minutes or less. The rail has the legend, the next ends, the free PCs, the orders and the title block.
import type { ReactNode } from 'react';
import { cash, fmt, money, t } from '../i18n';
import { HallProps, Seat, freeNote, gameShort, hm, leftText, who, zonePrice } from './model';
import { FreeList, NextList, OrderList, RevisionCloud, StartButton, seatProps } from './parts';

// A room with more than 8 desks spans the sheet with 6 desks a row; a smaller room takes half of it with 4 a row
const wideRoom = (n: number) => n > 8;
const chunk = <T,>(list: T[], n: number) => Array.from({ length: Math.ceil(list.length / n) }, (_, i) => list.slice(i * n, i * n + n));

function Desk({ p, s }: { p: HallProps; s: Seat }) {
  const note = freeNote(s);
  const price = zonePrice(p, s);
  // The dimension line: the time left on a scale of 2 hours (a full desk width)
  const dim = s.left !== null ? Math.max(6, Math.min(100, (s.left / 120) * 100)) : null;
  return (
    <div className={`plan-desk st-${s.state} ${s.soon ? 'soon' : ''} ${s.open ? 'open' : ''}`} {...seatProps(p, s)}
      aria-label={`${s.host}: ${who(s) ?? t.styles.free}`}>
      <span className="pd-top"><span className="pd-host">{s.host}</span><span className="pd-num">{s.num}</span>
        {s.isPackage && <span className="pd-tag">{t.session.packageBadge.toLowerCase()}</span>}
        {s.open && s.cost !== null && <span className="pd-tag">{cash(s.cost)}</span>}
      </span>
      {s.state === 'busy' || s.state === 'paused' ? <>
        <b className="pd-who">{who(s)}</b>
        <span className="pd-game">{s.game ?? s.label ?? ''}<span className="pd-short">{gameShort(s.game)}</span></span>
        <span className="pd-left">{s.state === 'paused' ? `${t.styles.paused}, ${hm(s.left)}` : s.open ? t.styles.open : leftText(s.left)}</span>
        <span className="pd-clock">{s.state === 'paused' ? t.styles.paused : s.open ? t.styles.open : hm(s.left)}</span>
        {dim !== null && s.state === 'busy' && <span className="pd-dim" style={{ width: `${dim}%` }} aria-hidden="true" />}
        {s.open && <span className="pd-dim open" aria-hidden="true" />}
      </> : s.state === 'free' ? <>
        <b className="pd-free">{t.styles.free}</b>
        <span className="pd-game">{note ?? ''}</span>
        {price !== null && <span className="pd-left">{fmt(t.styles.perHour, { price: money(price) })}</span>}
        <span className="pd-clock">{note ? (s.resv?.startLocal ?? s.event?.startLocal ?? '') : t.styles.free}</span>
      </> : <>
        <b className="pd-off">{s.state === 'pending' ? t.styles.pending : t.styles.offline}</b>
        <span className="pd-clock">{t.styles.offline}</span>
      </>}
      <span className="pd-chair" aria-hidden="true" />
      {s.soon && <RevisionCloud />}
      {p.menu(s)}
    </div>
  );
}

export function PlanHall({ p, banner }: { p: HallProps; banner?: ReactNode }) {
  const c = p.hall.counts;
  // The half rooms stand in pairs; an odd last one takes the whole width (no empty wall area beside it)
  const halves = p.hall.zones.filter(z => !wideRoom(z.seats.length));
  const lastHalf = halves.length % 2 === 1 ? halves[halves.length - 1] : null;
  return (
    <div className="hv hv-plan">
      <div className="plan-sheet">
        {banner}
        <div className="plan-walls">
          {p.hall.zones.map((z, i) => (
            <section key={z.id ?? 'none'} className={`plan-room room-${(i % 4) + 1} ${wideRoom(z.seats.length) || z === lastHalf ? 'wide' : 'half'}`} aria-label={z.name}>
              <div className="plan-rows">
                {chunk(z.seats, wideRoom(z.seats.length) ? 6 : 4).map((row, r) => (
                  <div key={r} className={`plan-row ${r % 2 === 0 ? 'chairs-up' : 'chairs-down'}`}>
                    {row.map(s => <Desk key={s.id} p={p} s={s} />)}
                  </div>
                ))}
              </div>
              <div className="plan-room-label">
                <span className="plan-room-name">{z.name}</span>
                <span className="plan-room-line">{z.price !== null ? fmt(t.styles.zoneLine, { pcs: z.seats.length, price: money(z.price) }) : fmt(t.styles.zonePcs, { pcs: z.seats.length })}</span>
              </div>
              {i === 0 && <>
                <div className="plan-counter" aria-hidden="true"><span>{t.styles.plan.desk}</span></div>
                <div className="plan-door" aria-hidden="true"><span>{t.styles.plan.door}</span></div>
              </>}
            </section>
          ))}
        </div>
      </div>

      <aside className="hv-rail plan-rail">
        <div className="plan-actions"><StartButton p={p} /></div>
        <section className="hv-panel plan-legend" aria-label={t.styles.plan.legend}>
          <header className="hv-panel-head"><span>{t.styles.plan.legend}</span><span className="hv-muted">{fmt(t.styles.online, { online: c.online, total: c.total })}</span></header>
          <ul className="plan-keys">
            <li><i className="lk busy" />{t.styles.legend.busy}<b>{c.busy}</b></li>
            <li><i className="lk free" />{t.styles.legend.free}<b>{c.free}</b></li>
            <li><i className="lk paused" />{t.styles.legend.paused}<b>{c.paused}</b></li>
            <li><i className="lk offline" />{t.styles.legend.offline}<b>{c.offline}</b></li>
            <li className="wide"><i className="lk soon" />{t.styles.legend.soon}<b>{p.hall.seats.filter(s => s.soon).length}</b></li>
          </ul>
        </section>
        <NextList p={p} style="plan" actions={false} />
        <FreeList p={p} priceOf={s => zonePrice(p, s)} />
        <OrderList orders={p.orders} now={p.now} />
        {p.revenue && (
          <div className="plan-titleblock">
            <div className="tb-cell big"><span>{t.styles.revenueToday}</span><b>{cash(p.revenue.today)}</b></div>
            <div className="tb-cell"><span>{t.styles.week}</span><b>{money(p.revenue.week)}</b></div>
            <div className="tb-cell"><span>{t.styles.counts.busy}</span><b>{c.busy} / {c.total}</b></div>
          </div>
        )}
      </aside>
      <StartButton p={p} className="hv-fab" />
    </div>
  );
}
