'use client';
// F. Локалка 2004 / the LAN club of 2004: the hall as the Tab scoreboard with the zones as team sections, a radar of the
// room from above, and the money of the day big in the HUD corner. A yellow number key stands before each action:
// 1 +30 min, 2 +1 h, 3 pause, 4 end. The arrow keys choose a PC, the number keys act on it, Enter opens its menu.
import { ReactNode, useEffect, useRef, useState } from 'react';
import { cash, fmt, money, t } from '../i18n';
import { HallProps, Seat, endClock, freeNote, paymentText, who, zonePrice, zoneVar } from './model';
import { OrderList, clockText, seatProps } from './parts';

function Keys({ p, s }: { p: HallProps; s: Seat }) {
  if (!p.can.frontDesk || (s.state !== 'busy' && s.state !== 'paused')) return null;
  const busy = s.state === 'busy';
  return (
    <span className="lan-keys" onClick={e => e.stopPropagation()}>
      {busy && !s.open && <button type="button" onClick={() => p.extend(s, 30)}><kbd>1</kbd>{t.styles.plus30}</button>}
      {busy && !s.open && <button type="button" onClick={() => p.extend(s, 60)}><kbd>2</kbd>{t.styles.plus60}</button>}
      <button type="button" onClick={() => p.pause(s)}><kbd>3</kbd>{busy ? t.styles.lan2004.pause : t.styles.lan2004.resume}</button>
      <button type="button" onClick={() => p.end(s)}><kbd>4</kbd>{t.styles.lan2004.end}</button>
    </span>
  );
}

function Row({ p, s, selected, onSelect }: { p: HallProps; s: Seat; selected: boolean; onSelect: () => void }) {
  const price = zonePrice(p, s);
  const busy = s.state === 'busy' || s.state === 'paused';
  const sp = seatProps(p, s);
  return (
    <tr className={`lan-row st-${s.state} ${s.soon ? 'soon' : ''} ${selected ? 'selected' : ''}`} {...sp}
      onClick={() => { onSelect(); sp.onClick(); }}>
      <td className="lan-num">{s.num}{p.menu(s)}</td>
      <td className="lan-who">{busy ? who(s) : s.state === 'free' ? t.styles.free : t.styles.offline}</td>
      <td className="lan-game">{busy ? s.game ?? '' : freeNote(s) ?? ''}</td>
      <td className="lan-left">{busy ? (s.open ? t.styles.open : <span className={s.soon ? 'lan-soon-tag' : ''}>{clockText(s)}</span>) : ''}</td>
      <td className="lan-end">{busy ? (s.state === 'paused' ? t.styles.paused : s.open ? '—' : endClock(s)) : ''}</td>
      <td className="lan-pay">{busy ? (selected ? <Keys p={p} s={s} /> : `${s.label ?? ''}${paymentText(s) ? `, ${paymentText(s)}` : ''}`)
        : s.state === 'free' && price !== null ? fmt(t.styles.perHour, { price: money(price) }) : ''}</td>
    </tr>
  );
}

/** The radar: the room from above, each zone a dashed box, each PC a square (busy filled, free empty, red for 10 min). */
function Radar({ p, selected }: { p: HallProps; selected: string | null }) {
  return (
    <section className="lan-panel lan-radar" aria-label={t.styles.lan2004.radar}>
      <header className="lan-panel-head"><span>{t.styles.lan2004.radar}</span><span>{t.styles.lan2004.radarHint}</span></header>
      <div className="lan-radar-room">
        {p.hall.zones.map(z => (
          <div key={z.id ?? 'none'} className={`lan-radar-zone ${z.seats.length > 8 ? 'wide' : ''}`} style={{ ['--z' as string]: zoneVar(z.index) }}>
            <span className="lan-radar-name">{z.name}</span>
            <span className="lan-radar-dots">
              {z.seats.map(s => <i key={s.id} className={`st-${s.state} ${s.soon ? 'soon' : ''} ${selected === s.id ? 'selected' : ''}`} title={s.host} />)}
            </span>
          </div>
        ))}
      </div>
    </section>
  );
}

export function LanHall({ p, banner }: { p: HallProps; banner?: ReactNode }) {
  const c = p.hall.counts;
  const [zone, setZone] = useState<string | null>(null);
  const [selected, setSelected] = useState<string | null>(null);
  const seats = p.hall.seats;
  const ref = useRef({ p, selected, seats });
  ref.current = { p, selected, seats };

  // The keys of the scoreboard: arrows choose a PC, 1-4 act on it, Enter opens its menu
  useEffect(() => {
    const onKey = (e: KeyboardEvent) => {
      if (e.defaultPrevented || e.ctrlKey || e.altKey || e.metaKey) return;
      const el = document.activeElement as HTMLElement | null;
      if (el && /^(INPUT|TEXTAREA|SELECT)$/.test(el.tagName)) return;
      if (document.querySelector('.app-layout .modal-overlay')) return;
      const { p: hp, selected: sel, seats: list } = ref.current;
      const i = list.findIndex(s => s.id === sel);
      if (e.key === 'ArrowDown' || e.key === 'ArrowUp') {
        e.preventDefault();
        const next = list[Math.max(0, Math.min(list.length - 1, i < 0 ? 0 : i + (e.key === 'ArrowDown' ? 1 : -1)))];
        if (next) setSelected(next.id);
        return;
      }
      const s = list[i];
      if (!s || !hp.can.frontDesk || (s.state !== 'busy' && s.state !== 'paused')) return;
      if (e.key === '1' && s.state === 'busy' && !s.open) hp.extend(s, 30);
      else if (e.key === '2' && s.state === 'busy' && !s.open) hp.extend(s, 60);
      else if (e.key === '3') hp.pause(s);
      else if (e.key === '4') hp.end(s);
      else return;
      e.preventDefault();
    };
    window.addEventListener('keydown', onKey);
    return () => window.removeEventListener('keydown', onKey);
  }, []);

  const soon = p.hall.byEnd.filter(s => s.state === 'busy' && s.soon).slice(0, 3);
  const nextResv = seats.filter(s => s.resv && !s.resv.held).sort((a, b) => (a.resv!.startUtc < b.resv!.startUtc ? -1 : 1))[0];
  return (
    <div className="hv hv-lan">
      <div className="lan-main">
        <div className="lan-head">
          <h1 className="page-title">{t.styles.hallTab}</h1>
          <span className="page-sub">{fmt(t.styles.summary, { busy: c.busy, free: c.free, paused: c.paused, offline: c.offline })}</span>
          <span className="lan-hint">{t.styles.lan2004.select}</span>
        </div>
        {banner}
        {soon.length > 0 && <section className="lan-soon" aria-label={t.styles.lan2004.soon}>
          <header className="lan-panel-head"><span>{t.styles.lan2004.soon}</span><span>{t.styles.lan2004.soonHint}</span></header>
          {soon.map(s => (
            <div key={s.id} className="lan-soon-card">
              <div className="lan-soon-top"><span><b>{who(s)}</b> <small>{s.host}</small></span><b className="lan-soon-t">{clockText(s)}</b></div>
              <div className="lan-soon-sub"><span>{s.game ?? ''}</span><span>{fmt(t.styles.until, { time: endClock(s) })}</span></div>
              {p.can.frontDesk && (
                <div className="lan-soon-acts">
                  <button type="button" className="btn btn-primary" onClick={() => p.extend(s, 30)}>{t.styles.plus30}</button>
                  <button type="button" className="btn" onClick={() => p.extend(s, 60)}>{t.styles.plus60}</button>
                  <button type="button" className="btn" onClick={() => p.end(s)}>{t.styles.end}</button>
                </div>
              )}
            </div>
          ))}
        </section>}
        <div className="lan-tabs" role="group">
          <button type="button" className={zone === null ? 'active' : ''} aria-pressed={zone === null} onClick={() => setZone(null)}>{t.styles.lan2004.all}</button>
          {p.hall.zones.map(z => (
            <button key={z.id ?? 'none'} type="button" className={zone === (z.id ?? '') ? 'active' : ''} aria-pressed={zone === (z.id ?? '')}
              onClick={() => setZone(zone === (z.id ?? '') ? null : z.id ?? '')}>{z.name}</button>
          ))}
        </div>
        <div className="lan-board">
          <table className="lan-table">
            <thead><tr>
              <th>{t.styles.board.cols.pc}</th><th>{t.styles.board.cols.player}</th><th>{t.styles.board.cols.game}</th>
              <th className="lan-left">{t.styles.board.cols.left}</th><th className="lan-end">{t.styles.board.cols.end}</th><th>{t.styles.board.cols.pay}</th>
            </tr></thead>
            {p.hall.zones.filter(z => zone === null || (z.id ?? '') === zone).map(z => (
              <tbody key={z.id ?? 'none'} style={{ ['--z' as string]: zoneVar(z.index) }}>
                <tr className="lan-team"><th colSpan={6} scope="rowgroup">
                  <b>{z.name}</b>{z.price !== null && <span>{fmt(t.styles.perHour, { price: money(z.price) })}</span>}
                  <span className="lan-team-count">{fmt(t.styles.zoneBusy, { busy: z.busy, total: z.seats.length })}</span>
                </th></tr>
                {z.seats.map(s => <Row key={s.id} p={p} s={s} selected={selected === s.id} onSelect={() => setSelected(s.id)} />)}
              </tbody>
            ))}
          </table>
        </div>
        <div className="lan-status">
          {p.revenue && <span>{fmt(t.styles.lan2004.cash, { amount: cash(p.revenue.today) })}</span>}
          {nextResv && <span>{fmt(t.styles.lan2004.next, { text: `${nextResv.host}, ${nextResv.resv!.name}, ${nextResv.resv!.startLocal}` })}</span>}
        </div>
      </div>
      <aside className="hv-rail lan-rail">
        <Radar p={p} selected={selected} />
        <OrderList orders={p.orders} now={p.now} />
        {p.revenue && (
          <div className="lan-hud">
            <b>{cash(p.revenue.today)}</b>
            <span>{t.styles.lan2004.today}, {t.styles.week} {money(p.revenue.week)}</span>
          </div>
        )}
      </aside>
    </div>
  );
}
