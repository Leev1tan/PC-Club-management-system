'use client';
// D. Зал в ефірі / the hall on air: the hall as a grid of player name plates (lower-thirds). Each zone has its team
// colour (the zone tokens of the style), a time bar runs under each plate, a red tag marks 10 minutes or less. The
// "Далі" rail lists the next sessions to end with +30 min, +1 h and End.
import { ReactNode, useState } from 'react';
import { cash, fmt, money, t } from '../i18n';
import { HallProps, Seat, endClock, freeNote, hm, who, zonePrice, zoneVar } from './model';
import { OrderList, StartButton, clockText, seatProps } from './parts';

type Filter = 'all' | 'busy' | 'free' | 'soon';
const NEXT_MINUTES = 40;

function Plate({ p, s }: { p: HallProps; s: Seat }) {
  const price = zonePrice(p, s);
  const busy = s.state === 'busy' || s.state === 'paused';
  // The bar under the plate: the time left on a scale of 3 hours
  const bar = s.left !== null ? Math.min(100, (s.left / 180) * 100) : s.open ? 100 : 0;
  return (
    <div className={`oa-plate st-${s.state} ${s.soon ? 'soon' : ''}`} style={{ ['--z' as string]: zoneVar(s.zoneIndex) }} {...seatProps(p, s)}
      aria-label={`${s.host}: ${who(s) ?? t.styles.free}`}>
      <span className="oa-tab">{s.num}</span>
      <span className="oa-body">
        {busy ? <>
          <b className="oa-nick">{who(s)}</b>
          <span className="oa-game">{s.state === 'paused' ? t.styles.paused : s.game ?? s.label ?? ''}</span>
          <span className="oa-foot">
            <span className="oa-t">{s.open ? `+${hm(s.startUtc ? Math.floor((p.now - new Date(s.startUtc).getTime()) / 60000) : 0)}` : clockText(s)}</span>
            <small>{s.open ? (s.cost !== null ? cash(s.cost) : t.styles.openLong) : fmt(t.styles.until, { time: endClock(s) })}</small>
          </span>
        </> : s.state === 'free' ? <>
          <b className="oa-nick">{t.styles.onair.freeName}</b>
          <span className="oa-game">{freeNote(s) ?? s.host}</span>
          <span className="oa-foot"><span className="oa-t small">{price !== null ? fmt(t.styles.perHour, { price: money(price) }) : ''}</span></span>
        </> : <>
          <b className="oa-nick">{t.styles.onair.offlineName}</b>
          <span className="oa-game">{s.state === 'pending' ? t.styles.pending : s.host}</span>
        </>}
      </span>
      {busy && <span className="oa-bar" style={{ width: `${bar}%` }} aria-hidden="true" />}
      {p.menu(s)}
    </div>
  );
}

function NextCard({ p, s }: { p: HallProps; s: Seat }) {
  return (
    <div className={`oa-next ${s.soon ? 'soon' : ''}`} style={{ ['--z' as string]: zoneVar(s.zoneIndex) }}>
      <div className="oa-next-top">
        <span className="oa-next-who"><b>{who(s)}</b><span>{s.host}{s.game ? ` · ${s.game}` : ''}</span></span>
        <span className="oa-next-time"><b>{clockText(s)}</b><span>{fmt(t.styles.until, { time: endClock(s) })}</span></span>
      </div>
      {p.can.frontDesk && s.state === 'busy' && (
        <div className="oa-next-acts">
          <button type="button" className="btn btn-sm btn-primary" onClick={() => p.extend(s, 30)}>{t.styles.plus30}</button>
          <button type="button" className="btn btn-sm" onClick={() => p.extend(s, 60)}>{t.styles.plus60}</button>
          <button type="button" className="btn btn-sm" onClick={() => p.end(s)}>{t.styles.end}</button>
        </div>
      )}
    </div>
  );
}

export function OnAirHall({ p, banner }: { p: HallProps; banner?: ReactNode }) {
  const [filter, setFilter] = useState<Filter>('all');
  const c = p.hall.counts;
  const keep = (s: Seat) => filter === 'all' || (filter === 'busy' ? s.state === 'busy' || s.state === 'paused' : filter === 'free' ? s.state === 'free' : s.left !== null && s.left <= NEXT_MINUTES && s.state === 'busy');
  const next = p.hall.byEnd.filter(s => s.state === 'busy' && (s.left ?? 0) <= NEXT_MINUTES).slice(0, 5);
  const filters: [Filter, string][] = [['all', t.styles.onair.all], ['busy', t.styles.onair.busy], ['free', t.styles.onair.freeF], ['soon', t.styles.onair.soon]];
  return (
    <div className="hv hv-onair">
      <div className="oa-main">
        <div className="oa-strip" aria-label={t.styles.overview}>
          {p.hall.zones.map(z => (
            <span key={z.id ?? 'none'} className="oa-count" style={{ ['--z' as string]: zoneVar(z.index) }}>
              <span className="oa-count-name">{z.name}</span> <b>{z.busy}</b><small>/ {z.seats.length}</small>
            </span>
          ))}
          {p.revenue && <span className="oa-money">{t.styles.revenueToday} <b>{cash(p.revenue.today)}</b></span>}
        </div>
        <div className="oa-head">
          <h1 className="page-title">{t.styles.hallTab}</h1>
          <span className="page-sub">{fmt(t.styles.summary, { busy: c.busy, free: c.free, paused: c.paused, offline: c.offline })}</span>
          <div className="oa-filters" role="group">
            {filters.map(([id, label]) => (
              <button key={id} type="button" className={`oa-filter ${filter === id ? 'active' : ''}`} aria-pressed={filter === id} onClick={() => setFilter(id)}>{label}</button>
            ))}
          </div>
          <StartButton p={p} />
        </div>
        {banner}
        <section className="oa-next-list oa-next-phone" aria-label={t.styles.onair.next}>
          <h2 className="oa-h2">{t.styles.onair.next} <span>{fmt(t.styles.onair.nextHint, { min: NEXT_MINUTES })}</span></h2>
          {next.length === 0 ? <p className="hv-empty">{t.styles.noneSoon}</p> : next.slice(0, 3).map(s => <NextCard key={s.id} p={p} s={s} />)}
        </section>
        {p.hall.zones.map(z => {
          const seats = z.seats.filter(keep);
          if (seats.length === 0) return null;
          return (
            <section key={z.id ?? 'none'} className="oa-zone" style={{ ['--z' as string]: zoneVar(z.index) }} aria-label={z.name}>
              <header className="oa-zone-head">
                <b>{z.name}</b>{z.price !== null && <span>{fmt(t.styles.perHour, { price: money(z.price) })}</span>}
                <span className="oa-zone-count">{fmt(t.styles.zoneBusy, { busy: z.busy, total: z.seats.length })}</span>
              </header>
              <div className="oa-plates">{seats.map(s => <Plate key={s.id} p={p} s={s} />)}</div>
            </section>
          );
        })}
      </div>
      <aside className="hv-rail oa-rail">
        <section className="oa-next-list" aria-label={t.styles.onair.next}>
          <h2 className="oa-h2">{t.styles.onair.next} <span>{fmt(t.styles.onair.nextHint, { min: NEXT_MINUTES })}</span></h2>
          {next.length === 0 ? <p className="hv-empty">{t.styles.noneSoon}</p> : next.map(s => <NextCard key={s.id} p={p} s={s} />)}
        </section>
        <OrderList orders={p.orders} now={p.now} />
        {p.revenue && (
          <section className="hv-panel oa-cash" aria-label={t.styles.onair.cash}>
            <header className="hv-panel-head"><span>{t.styles.onair.cash}</span></header>
            <div className="oa-cash-row"><span>{t.styles.revenueToday}</span><b>{cash(p.revenue.today)}</b></div>
            <div className="oa-cash-row"><span>{t.styles.week}</span><b>{cash(p.revenue.week)}</b></div>
          </section>
        )}
      </aside>
      <StartButton p={p} className="hv-fab" />
    </div>
  );
}
