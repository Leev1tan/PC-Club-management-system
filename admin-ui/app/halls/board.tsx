'use client';
// B. Табло відправлень / the departure board: the busy PCs as departures, sorted by the end time, the time left in
// split-flap tiles; then the open sessions (paid at the end) and the paused ones. The rail has the seat mini-map, the
// free PCs and the orders. A row opens the PC menu; the front desk has +30, pause and end on the row.
import type { ReactNode } from 'react';
import { cash, fmt, money, t } from '../i18n';
import { Icon } from '../icons';
import { HallProps, Seat, endClock, hm, paymentText, who, zonePrice } from './model';
import { Flaps, FreeList, OrderList, StartButton, clockText, seatProps } from './parts';

const elapsed = (s: Seat, now: number) => s.startUtc ? Math.max(0, Math.floor((now - new Date(s.startUtc).getTime()) / 60000)) : null;

function Row({ p, s }: { p: HallProps; s: Seat }) {
  const flaps = s.open ? hm(elapsed(s, p.now)) : clockText(s);
  return (
    <tr className={`bd-row st-${s.state} ${s.soon ? 'soon' : ''}`} {...seatProps(p, s)}>
      <td className="bd-end">{s.open ? '—' : endClock(s)}</td>
      <td className="bd-flaps"><Flaps text={flaps} className={s.soon ? 'soon' : ''} /></td>
      <td className="bd-pc">{s.host}{p.menu(s)}</td>
      <td className="bd-who">{who(s)}</td>
      <td className="bd-game">{s.game ?? ''}</td>
      <td className="bd-tariff">{s.state === 'paused' ? `${t.styles.paused}, ${s.label ?? ''}` : s.open ? t.styles.openLong : s.label ?? ''}</td>
      <td className="bd-pay">{s.open && s.cost !== null ? `${cash(s.cost)} ${t.session.current.toLowerCase()}` : paymentText(s)}
        {p.can.frontDesk && (
          <span className="bd-acts" onClick={e => e.stopPropagation()}>
            {s.state === 'busy' && !s.open && <button type="button" className="btn btn-sm" onClick={() => p.extend(s, 30)}>+30</button>}
            <button type="button" className="btn btn-sm" aria-label={s.state === 'paused' ? t.session.resume : t.session.pause} title={s.state === 'paused' ? t.session.resume : t.session.pause}
              onClick={() => p.pause(s)}><Icon name={s.state === 'paused' ? 'play' : 'pause'} /></button>
            <button type="button" className="btn btn-sm" aria-label={t.styles.end} title={t.styles.end} onClick={() => p.end(s)}><Icon name="stop" /></button>
          </span>
        )}
      </td>
    </tr>
  );
}

function Section({ p, title, hint, seats }: { p: HallProps; title: string; hint: string; seats: Seat[] }) {
  if (seats.length === 0) return null;
  return (
    <tbody className="bd-section">
      <tr className="bd-section-head"><th colSpan={7} scope="rowgroup"><b>{title}</b><span>{hint}</span></th></tr>
      {seats.map(s => <Row key={s.id} p={p} s={s} />)}
    </tbody>
  );
}

/** The seat mini-map of the rail: each zone a grid of small tiles with the number and the time left. */
function MiniMap({ p }: { p: HallProps }) {
  const c = p.hall.counts;
  return (
    <section className="hv-panel bd-map" aria-label={t.styles.board.map}>
      <header className="hv-panel-head"><span>{t.styles.board.map}</span><span className="hv-muted">{fmt(t.styles.online, { online: c.online, total: c.total })}</span></header>
      {p.hall.zones.map(z => (
        <div key={z.id ?? 'none'} className="bd-zone">
          <div className="bd-zone-head"><span>{z.name}</span>{z.price !== null && <span>{fmt(t.styles.perHour, { price: money(z.price) })}</span>}</div>
          <div className="bd-tiles">
            {z.seats.map(s => (
              <div key={s.id} className={`bd-tile st-${s.state} ${s.soon ? 'soon' : ''} ${s.resv || s.event ? 'resv' : ''}`} {...seatProps(p, s)} aria-label={s.host}>
                <span className="bd-tile-num">{s.num}</span>
                <span className="bd-tile-t">{s.state === 'free' ? (s.resv?.startLocal ?? t.styles.free) : s.state === 'paused' ? t.styles.paused
                  : s.state === 'busy' ? (s.open ? `+${hm(elapsed(s, p.now))}` : clockText(s)) : t.styles.offline}</span>
                {p.menu(s)}
              </div>
            ))}
          </div>
        </div>
      ))}
      <div className="bd-legend">
        <span><i className="lk busy" />{t.styles.board.mapLegend}</span>
        <span><i className="lk soon" />{t.styles.legend.soon}</span>
        <span><i className="lk free" />{t.styles.legend.free}</span>
        <span><i className="lk resv" />{t.styles.legend.reserved}</span>
      </div>
    </section>
  );
}

export function BoardHall({ p, banner }: { p: HallProps; banner?: ReactNode }) {
  const c = p.hall.counts;
  return (
    <div className="hv hv-board">
      <div className="bd-main">
        <div className="bd-head">
          <h1 className="page-title">{t.styles.hallTab}</h1>
          <StartButton p={p} />
        </div>
        {banner}
        <div className="bd-kpis">
          <div className="bd-kpi"><span>{t.styles.counts.busy}</span><b>{c.busy}</b></div>
          <div className="bd-kpi ok"><span>{t.styles.counts.free}</span><b>{c.free}</b></div>
          <div className="bd-kpi"><span>{t.styles.counts.paused}</span><b>{c.paused}</b></div>
          <div className={`bd-kpi ${c.offline > 0 ? 'danger' : ''}`}><span>{t.styles.counts.offline}</span><b>{c.offline}</b></div>
          {p.revenue && <div className="bd-kpi money"><span>{t.styles.revenueToday}</span><b>{cash(p.revenue.today)}</b><small>{t.styles.week} {money(p.revenue.week)}</small></div>}
        </div>
        <div className="bd-mapwrap-phone"><MiniMap p={p} /></div>
        <div className="table-wrapper bd-wrap">
          <table className="bd-board">
            <thead><tr>
              <th>{t.styles.board.cols.end}</th><th>{t.styles.board.cols.left}</th><th>{t.styles.board.cols.pc}</th><th>{t.styles.board.cols.player}</th>
              <th>{t.styles.board.cols.game}</th><th>{t.styles.board.cols.tariff}</th><th>{t.styles.board.cols.pay}</th>
            </tr></thead>
            <Section p={p} title={t.styles.board.timed} hint={fmt(t.styles.board.timedHint, { n: p.hall.timed.length })} seats={p.hall.timed} />
            <Section p={p} title={t.styles.board.open} hint={t.styles.board.openHint} seats={p.hall.openSeats} />
            <Section p={p} title={t.styles.board.paused} hint={t.styles.board.pausedHint} seats={p.hall.pausedSeats} />
          </table>
          {p.hall.timed.length + p.hall.openSeats.length + p.hall.pausedSeats.length === 0 && <p className="hv-empty">{t.dashboard.noActive}</p>}
        </div>
      </div>
      <aside className="hv-rail bd-rail">
        <div className="bd-mapwrap-desk"><MiniMap p={p} /></div>
        <FreeList p={p} priceOf={s => zonePrice(p, s)} />
        <OrderList orders={p.orders} now={p.now} />
      </aside>
      <StartButton p={p} className="hv-fab" />
    </div>
  );
}
