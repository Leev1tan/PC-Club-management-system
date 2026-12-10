'use client';
// C. Зошит адміністратора / the admin's notebook: the hour chart on squared paper, one square = 15 minutes. Time already
// played is solid blue, paid time still to come is an outlined bar, earlier sessions of today are hatched, bookings are
// dashed. The red margin line marks the current time. The rail adds the cash of the day in column sums.
import { ReactNode, useEffect, useState } from 'react';
import { getJson } from '../api';
import { cash, clock, clubToday, fmt, money, t } from '../i18n';
import { HallProps, Seat, hm, leftText, who, zonePrice } from './model';
import { FreeList, NextList, OrderList, StartButton, seatProps } from './parts';

type Past = { id: string; deviceId: string; startUtc: string; endUtc: string | null };

function useNarrow() {
  const [narrow, setNarrow] = useState(false);
  useEffect(() => {
    const q = window.matchMedia('(max-width: 768px)');
    const on = () => setNarrow(q.matches);
    on();
    q.addEventListener('change', on);
    return () => q.removeEventListener('change', on);
  }, []);
  return narrow;
}

/** The sessions of today that already ended (hatched bars); the sessions search of the server, once a minute. */
function useEarlier(enabled: boolean) {
  const [list, setList] = useState<Past[]>([]);
  useEffect(() => {
    if (!enabled) return;
    let live = true;
    const load = () => {
      const day = clubToday();
      getJson<{ items: Past[] }>(`/api/sessions/search?status=ended&from=${day}&to=${day}&pageSize=100`).then(r => { if (live && r) setList(r.items); });
    };
    load();
    const id = window.setInterval(load, 60_000);
    return () => { live = false; window.clearInterval(id); };
  }, [enabled]);
  return list;
}

const ms = (iso: string) => new Date(iso).getTime();
/** The end of a reservation from its start (UTC) and its club times "HH:mm" (the API sends no end in UTC on the map). */
function resvEnd(start: string, startLocal: string, endLocal: string) {
  const m = (x: string) => Number(x.slice(0, 2)) * 60 + Number(x.slice(3, 5));
  let minutes = m(endLocal) - m(startLocal);
  if (minutes <= 0) minutes += 24 * 60;
  return ms(start) + minutes * 60000;
}

export function NotebookHall({ p, banner }: { p: HallProps; banner?: ReactNode }) {
  const narrow = useNarrow();
  const earlier = useEarlier(p.can.frontDesk);
  const hours = narrow ? 5 : 10;
  // The chart window: whole club hours around now (more past than future, like the page of the notebook)
  const minuteOfHour = Number(clock(new Date(p.now).toISOString()).slice(3, 5));
  const hourStart = p.now - minuteOfHour * 60000 - (p.now % 60000);
  const from = hourStart - (narrow ? 3 : 5) * 3600000;
  const to = from + hours * 3600000;
  const pct = (time: number) => Math.max(0, Math.min(100, ((time - from) / (to - from)) * 100));
  const span = (a: number, b: number) => ({ left: `${pct(a)}%`, width: `${Math.max(0, pct(b) - pct(a))}%` });
  // Hour labels; the one under the label of the current time is left out
  const ticks = Array.from({ length: hours }, (_, i) => from + i * 3600000).filter(x => Math.abs(x - p.now) > 25 * 60000);

  const bars = (s: Seat) => {
    const out: ReactNode[] = [];
    earlier.filter(x => x.deviceId === s.id && x.endUtc && ms(x.endUtc) > from).forEach(x =>
      out.push(<span key={x.id} className="nb-bar earlier" style={span(ms(x.startUtc), ms(x.endUtc!))} />));
    if (s.resv || s.event) {
      const r = s.resv ?? s.event!;
      const start = ms(r.startUtc);
      out.push(<span key="resv" className="nb-bar resv" style={span(start, resvEnd(r.startUtc, r.startLocal, r.endLocal))}>
        <em>{s.resv ? `${t.styles.notebook.booking} ${s.resv.name}` : s.event!.name}</em></span>);
    }
    if ((s.state === 'busy' || s.state === 'paused') && s.startUtc) {
      const pausedAt = s.d.sessionPausedUtc ? ms(s.d.sessionPausedUtc) : p.now;
      out.push(<span key="played" className="nb-bar played" style={span(ms(s.startUtc), pausedAt)} />);
      if (s.open) out.push(<span key="tail" className="nb-bar tail" style={span(p.now, p.now + 45 * 60000)}>
        {s.cost !== null && <em>{cash(s.cost)} {t.session.current.toLowerCase()}</em>}</span>);
      else if (s.left !== null) out.push(<span key="ahead" className={`nb-bar ahead ${s.soon ? 'soon' : ''}`} style={span(pausedAt, pausedAt + s.left * 60000)} />);
    }
    return out;
  };

  const leftCell = (s: Seat) => s.state === 'free' ? <span className="nb-free">{s.resv ? fmt(t.styles.reservedAt, { time: s.resv.startLocal }) : t.styles.free}</span>
    : s.state === 'paused' ? <span className="nb-muted">{t.styles.paused}</span>
    : s.state === 'busy' ? <span className={s.soon ? 'nb-soon' : ''}>{s.open ? t.styles.open : narrow ? hm(s.left) : leftText(s.left)}</span>
    : <span className="nb-muted">{s.state === 'pending' ? t.styles.pending : t.styles.offline}</span>;

  return (
    <div className="hv hv-notebook">
      <div className="nb-main">
        <div className="nb-head">
          <h1 className="page-title">{t.styles.hallTab}</h1>
          <span className="page-sub">{fmt(t.styles.summary, { busy: p.hall.counts.busy, free: p.hall.counts.free, paused: p.hall.counts.paused, offline: p.hall.counts.offline })}</span>
          <StartButton p={p} />
        </div>
        {banner}
        <div className="nb-chips" aria-label={t.styles.nextTitle}>
          {p.hall.byEnd.slice(0, 4).map(s => (
            <span key={s.id} className={`nb-chip ${s.soon ? 'soon' : ''}`}><b>{s.host}</b>{s.left !== null ? leftText(s.left) : ''}</span>
          ))}
        </div>
        <div className="nb-sheet" style={{ ['--sq' as string]: `${100 / (hours * 4)}%`, ['--now' as string]: `${pct(p.now)}%` }}>
          <div className="nb-row nb-axis">
            <span className="nb-labels">{t.styles.notebook.head}</span>
            <span className="nb-chart">
              {ticks.map(x => <span key={x} className="nb-tick" style={{ left: `${pct(x)}%` }}>{clock(new Date(x).toISOString())}</span>)}
              <span className="nb-now-label" style={{ left: `${pct(p.now)}%` }}>{clock(new Date(p.now).toISOString())}</span>
            </span>
          </div>
          {p.hall.zones.map(z => (
            <div key={z.id ?? 'none'} className="nb-zone">
              <div className="nb-row nb-zone-head">
                <span className="nb-labels"><b>{z.name}</b> {z.price !== null ? fmt(t.styles.zoneLine, { pcs: z.seats.length, price: money(z.price) }) : ''}</span>
                <span className="nb-chart" />
              </div>
              {z.seats.map(s => (
                <div key={s.id} className={`nb-row nb-seat st-${s.state}`} {...seatProps(p, s)} aria-label={`${s.host} ${who(s) ?? ''}`}>
                  <span className="nb-labels">
                    <span className="nb-host">{s.host}</span>
                    <span className="nb-who">{who(s) ?? ''}</span>
                    <span className="nb-game">{s.game ?? ''}</span>
                    <span className="nb-left">{leftCell(s)}</span>
                  </span>
                  <span className="nb-chart">{bars(s)}</span>
                  {p.menu(s)}
                </div>
              ))}
            </div>
          ))}
          <div className="nb-legend">
            <span><i className="nb-key played" />{t.styles.notebook.played}</span>
            <span><i className="nb-key ahead" />{t.styles.notebook.paid}</span>
            <span><i className="nb-key earlier" />{t.styles.notebook.earlier}</span>
            <span><i className="nb-key resv" />{t.styles.notebook.booking}</span>
            <span className="nb-cell">{t.styles.notebook.cell}</span>
          </div>
        </div>
      </div>
      <aside className="hv-rail nb-rail">
        {p.revenue && (
          <section className="hv-panel nb-cash" aria-label={t.styles.notebook.cashToday}>
            <header className="hv-panel-head"><span>{t.styles.notebook.cashToday}</span><span className="hv-muted">{endClockNow(p.now)}</span></header>
            <div className="nb-sum"><span>{t.styles.week}</span><span>{money(p.revenue.week)}</span></div>
            <div className="nb-sum total"><span>{t.styles.revenueToday}</span><span>{cash(p.revenue.today)}</span></div>
          </section>
        )}
        <NextList p={p} style="notebook" actions={false} />
        <FreeList p={p} priceOf={s => zonePrice(p, s)} />
        <OrderList orders={p.orders} now={p.now} />
      </aside>
      <StartButton p={p} className="hv-fab" />
    </div>
  );
}

const endClockNow = (now: number) => clock(new Date(now).toISOString());
