'use client';
// E. Зал на клавішах / the keycap hall: the hall as a keyboard with one key cluster per zone. A graphite cap is a PC in
// play, a white cap is free, a yellow cap has 10 minutes or less, a pressed cap is on pause, a pulled cap that shows its
// switch is offline, and a green LED marks a reservation. The space bar is the main action: a new session on the first
// free PC (the Space key does the same while no field or dialog has the focus).
import { ReactNode, useEffect, useRef, useState } from 'react';
import { cash, fmt, money, t } from '../i18n';
import { HallProps, Seat, endClock, freeNote, gameShort, who, zonePrice } from './model';
import { OrderList, clockText, seatProps } from './parts';

type Filter = string | null;
const SOON_MINUTES = 40;

function Cap({ p, s }: { p: HallProps; s: Seat }) {
  const price = zonePrice(p, s);
  const note = freeNote(s);
  return (
    <div className={`kc-cap st-${s.state} ${s.soon ? 'soon' : ''}`} {...seatProps(p, s)} aria-label={`${s.host}: ${who(s) ?? t.styles.free}`}>
      <span className="kc-legend">
        <span className="kc-num">{s.num}</span>
        <span className="kc-game">{s.state === 'paused' ? t.styles.paused : s.state === 'offline' ? t.styles.offline : gameShort(s.game)}</span>
        {(s.resv || s.event) && <i className="kc-led" aria-label={t.styles.legend.reserved} />}
      </span>
      {s.state === 'offline' || s.state === 'pending' ? (
        <span className="kc-switch" aria-hidden="true"><i /></span>
      ) : s.state === 'free' ? <>
        <span className="kc-who">{note ?? t.styles.free}</span>
        <span className="kc-time small">{price !== null ? fmt(t.styles.perHour, { price: money(price) }) : ''}</span>
      </> : <>
        <span className="kc-who">{who(s)}</span>
        <span className="kc-time">{s.open ? t.styles.open : clockText(s)}</span>
      </>}
      {p.menu(s)}
    </div>
  );
}

export function KeycapsHall({ p, banner }: { p: HallProps; banner?: ReactNode }) {
  const [zone, setZone] = useState<Filter>(null);
  const first = p.hall.free[0];
  const c = p.hall.counts;
  const soon = p.hall.byEnd.filter(s => s.state === 'busy' && (s.left ?? 0) <= SOON_MINUTES).slice(0, 4);
  const startRef = useRef(p.start);
  startRef.current = p.start;

  // Space starts a session on the first free PC, like the space bar of the hall
  useEffect(() => {
    const onKey = (e: KeyboardEvent) => {
      if (e.key !== ' ' || e.defaultPrevented || e.ctrlKey || e.altKey || e.metaKey) return;
      const el = document.activeElement as HTMLElement | null;
      if (el && el !== document.body && !el.classList.contains('kc-case')) return;
      if (document.querySelector('.app-layout .modal-overlay') || !first || !p.can.frontDesk) return;
      e.preventDefault();
      startRef.current(first);
    };
    window.addEventListener('keydown', onKey);
    return () => window.removeEventListener('keydown', onKey);
  }, [first, p.can.frontDesk]);

  const zones = p.hall.zones.filter(z => zone === null || (z.id ?? '') === zone);
  return (
    <div className="hv hv-keycaps">
      <div className="kc-head">
        <h1 className="page-title">{t.styles.hallTab}</h1>
        <span className="page-sub">{fmt(t.styles.summary, { busy: c.busy, free: c.free, paused: c.paused, offline: c.offline })}</span>
        <span className="kc-keys" aria-hidden="true">
          <span><i className="kc-mini st-free" />{t.styles.legend.free}</span>
          <span><i className="kc-mini st-busy" />{t.styles.legend.busy}</span>
          <span><i className="kc-mini soon" />{t.styles.legend.soon}</span>
          <span><i className="kc-mini st-offline" />{t.styles.legend.offline}</span>
        </span>
      </div>
      {banner}
      <section className="kc-panel kc-soon kc-soon-phone" aria-label={t.styles.keycaps.soonTitle}>
        <SoonList p={p} list={soon.slice(0, 2)} />
      </section>
      <div className="kc-filters" role="group">
        <button type="button" className={`kc-filter ${zone === null ? 'active' : ''}`} aria-pressed={zone === null} onClick={() => setZone(null)}>{fmt(t.styles.keycaps.all, { n: c.total })}</button>
        {p.hall.zones.map(z => (
          <button key={z.id ?? 'none'} type="button" className={`kc-filter ${zone === (z.id ?? '') ? 'active' : ''}`} aria-pressed={zone === (z.id ?? '')}
            onClick={() => setZone(zone === (z.id ?? '') ? null : z.id ?? '')}>{z.name}</button>
        ))}
      </div>
      <div className="kc-case" tabIndex={-1}>
        {zones.map(z => (
          <section key={z.id ?? 'none'} className={`kc-cluster ${z.seats.length > 8 ? 'wide' : ''}`} aria-label={z.name}>
            <header className="kc-cluster-head">
              <span><b>{z.name}</b>{z.price !== null && <> {fmt(t.styles.perHour, { price: money(z.price) })}</>}</span>
              <span className="kc-count">{z.busy}/{z.seats.length}</span>
            </header>
            <div className="kc-caps">{z.seats.map(s => <Cap key={s.id} p={p} s={s} />)}</div>
          </section>
        ))}
        {p.can.frontDesk && (
          <button type="button" className="kc-space" disabled={!first} onClick={() => first && p.start(first)}>
            <span className="kc-space-legend">{t.styles.keycaps.space}</span>
            <span className="kc-space-text">+ {first ? fmt(t.styles.keycaps.newOn, { host: first.host }) : t.styles.noFree}</span>
          </button>
        )}
      </div>
      <div className="kc-panels">
        <section className="kc-panel kc-soon kc-soon-desk" aria-label={t.styles.keycaps.soonTitle}>
          <SoonList p={p} list={soon} />
        </section>
        <OrderList orders={p.orders} now={p.now} />
        {p.revenue && (
          <section className="hv-panel kc-money" aria-label={t.styles.revenueToday}>
            <header className="hv-panel-head"><span>{t.styles.revenueToday}</span></header>
            <b className="kc-big">{cash(p.revenue.today)}</b>
            <div className="kc-money-row"><span>{t.styles.week}</span><span>{cash(p.revenue.week)}</span></div>
          </section>
        )}
      </div>
    </div>
  );
}

function SoonList({ p, list }: { p: HallProps; list: Seat[] }) {
  return <>
    <header className="hv-panel-head"><span>{t.styles.keycaps.soonTitle}</span><span className="hv-muted">{fmt(t.styles.keycaps.soonHint, { min: SOON_MINUTES })}</span></header>
    {list.length === 0 ? <p className="hv-empty">{t.styles.noneSoon}</p> : list.map(s => (
      <div key={s.id} className="kc-soon-row">
        <span className={`kc-mini-cap ${s.soon ? 'soon' : ''}`}>{s.num}</span>
        <span className="kc-soon-who"><b>{who(s)}</b><span>{s.host}{s.game ? ` · ${s.game}` : ''}</span></span>
        <span className="kc-soon-time"><b>{clockText(s)}</b><span>{fmt(t.styles.until, { time: endClock(s) })}</span></span>
        {p.can.frontDesk && (
          <span className="kc-soon-acts">
            <button type="button" className="btn btn-sm btn-primary" onClick={() => p.extend(s, 30)}>{t.styles.plus30}</button>
            <button type="button" className="btn btn-sm" onClick={() => p.extend(s, 60)}>{t.styles.plus60}</button>
            <button type="button" className="btn btn-sm" onClick={() => p.end(s)}>{t.styles.end}</button>
          </span>
        )}
      </div>
    ))}
  </>;
}
