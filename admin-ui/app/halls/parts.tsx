'use client';
// Small parts that several hall views share (styles phase 1). Every colour comes from the tokens of app/themes.css;
// the look of each part per style is in app/style-chrome.css and app/halls/halls.css.
import { useEffect, useRef, useState } from 'react';
import { cash, fmt, money, t } from '../i18n';
import { Icon } from '../icons';
import type { BarOrder } from '../orders-tab';
import { HallProps, Seat, endClock, freeNote, leftText, who } from './model';

/** The split-flap tiles of the departure board (B): one tile per figure, a hairline across the middle. */
export function Flaps({ text, className }: { text: string; className?: string }) {
  return (
    <span className={`flaps ${className ?? ''}`} aria-label={text} role="img">
      {[...text].map((ch, i) => /[\s:.,]/.test(ch)
        ? <span key={i} className={ch.trim() ? 'flap-sep' : 'flap-gap'} aria-hidden="true">{ch.trim()}</span>
        : <span key={i} className="flap" aria-hidden="true">{ch}</span>)}
    </span>
  );
}

/** The scalloped outline of a box: arcs of about r px along every side (the revision cloud of A). */
function cloudPath(w: number, h: number, r: number) {
  const nx = Math.max(2, Math.round(w / (2 * r))), ny = Math.max(2, Math.round(h / (2 * r)));
  const sx = w / nx, sy = h / ny;
  let d = `M 0 0`;
  for (let i = 1; i <= nx; i++) d += ` A ${sx / 2} ${sx / 2} 0 0 1 ${(i * sx).toFixed(1)} 0`;
  for (let i = 1; i <= ny; i++) d += ` A ${sy / 2} ${sy / 2} 0 0 1 ${w} ${(i * sy).toFixed(1)}`;
  for (let i = nx - 1; i >= 0; i--) d += ` A ${sx / 2} ${sx / 2} 0 0 1 ${(i * sx).toFixed(1)} ${h}`;
  for (let i = ny - 1; i >= 0; i--) d += ` A ${sy / 2} ${sy / 2} 0 0 1 0 ${(i * sy).toFixed(1)}`;
  return d + ' Z';
}

/**
 * The revision cloud of the plan style (A): a red scalloped outline around what needs the cashier now. It fills its
 * parent (which must be position: relative) with a small margin and follows the size of the parent.
 */
export function RevisionCloud({ radius = 6 }: { radius?: number }) {
  const ref = useRef<SVGSVGElement>(null);
  const [size, setSize] = useState<{ w: number; h: number } | null>(null);
  useEffect(() => {
    const el = ref.current?.parentElement;
    if (!el) return;
    const measure = () => setSize({ w: el.offsetWidth + 8, h: el.offsetHeight + 8 });
    measure();
    const ro = new ResizeObserver(measure);
    ro.observe(el);
    return () => ro.disconnect();
  }, []);
  return (
    <svg ref={ref} className="rev-cloud" aria-hidden="true" width={size?.w ?? 0} height={size?.h ?? 0}
      viewBox={size ? `-2 -2 ${size.w + 4} ${size.h + 4}` : undefined}>
      {size && <path d={cloudPath(size.w, size.h, radius)} />}
    </svg>
  );
}

/** The time left in the signature of the style: flap tiles on the board, a tag on air, plain text elsewhere. */
export function TimeLeft({ seat, style, short }: { seat: Seat; style: string; short?: boolean }) {
  const text = short ? clockText(seat) : leftText(seat.left);
  if (style === 'board') return <Flaps text={clockText(seat)} className={seat.soon ? 'soon' : ''} />;
  return <span className={`hv-left ${seat.soon ? 'soon' : ''} ${seat.state === 'paused' ? 'paused' : ''}`}>{text}</span>;
}

/** "0:05" for the clocks of the styles (h:mm), "—" for an open session. */
export const clockText = (s: Seat) => (s.left === null ? '—' : `${Math.floor(s.left / 60)}:${String(s.left % 60).padStart(2, '0')}`);

/** "Звільняться першими": the next sessions to end, with +30 min and End for the front desk. */
export function NextList({ p, style, limit = 5, actions = true, title }: { p: HallProps; style: string; limit?: number; actions?: boolean; title?: string }) {
  const list = p.hall.byEnd.slice(0, limit);
  return (
    <section className="hv-panel hv-next" aria-label={title ?? t.styles.nextTitle}>
      <header className="hv-panel-head"><span>{title ?? t.styles.nextTitle}</span><span className="hv-muted">{t.styles.endCol}</span></header>
      {list.length === 0 ? <p className="hv-empty">{t.styles.noneSoon}</p> : (
        <ul className="hv-rows">
          {list.map(s => (
            <li key={s.id} className={`hv-row ${s.soon ? 'soon' : ''}`}>
              <span className="hv-host">{s.host}</span>
              <span className="hv-who">{who(s)}</span>
              <span className="hv-end">{endClock(s)}</span>
              <TimeLeft seat={s} style={style} />
              {actions && p.can.frontDesk && s.state === 'busy' && (
                <span className="hv-acts">
                  <button type="button" className="btn btn-sm" onClick={() => p.extend(s, 30)}>{t.styles.plus30}</button>
                  <button type="button" className="btn btn-sm btn-danger" onClick={() => p.end(s)}>{t.styles.end}</button>
                </span>
              )}
            </li>
          ))}
        </ul>
      )}
    </section>
  );
}

/** "Вільні зараз": free PCs with their price now and a Start button. */
export function FreeList({ p, priceOf }: { p: HallProps; priceOf: (s: Seat) => number | null }) {
  return (
    <section className="hv-panel hv-free" aria-label={t.styles.freeTitle}>
      <header className="hv-panel-head"><span>{t.styles.freeTitle}</span><span className="hv-muted">{p.hall.free.length}</span></header>
      {p.hall.free.length === 0 ? <p className="hv-empty">{t.styles.noFree}</p> : (
        <ul className="hv-rows">
          {p.hall.free.slice(0, 6).map(s => {
            const price = priceOf(s);
            const note = freeNote(s);
            return (
              <li key={s.id} className="hv-row">
                <span className="hv-host">{s.host}</span>
                <span className="hv-price">{price !== null ? fmt(t.styles.perHour, { price: money(price) }) : ''}{note ? <span className="hv-muted"> {note}</span> : null}</span>
                {p.can.frontDesk && <button type="button" className="btn btn-sm" onClick={() => p.start(s)}>{t.styles.start}</button>}
              </li>
            );
          })}
        </ul>
      )}
    </section>
  );
}

const minutesAgo = (iso: string, now: number) => Math.max(0, Math.floor((now - new Date(iso).getTime()) / 60000));

/** "Замовлення з ПК": the open bar orders of the players (the orders tab handles them). */
export function OrderList({ orders, now }: { orders: BarOrder[]; now: number }) {
  return (
    <section className="hv-panel hv-orders" aria-label={t.styles.ordersTitle}>
      <header className="hv-panel-head"><span>{t.styles.ordersTitle}</span><span className="hv-muted">{orders.length}</span></header>
      {orders.length === 0 ? <p className="hv-empty">{t.styles.noOrders}</p> : (
        <ul className="hv-rows">
          {orders.slice(0, 4).map(o => (
            <li key={o.id} className="hv-order">
              <span className="hv-host">{o.hostname}</span>
              <span className="hv-order-items">{o.items.map(i => `${i.name}${i.quantity > 1 ? ` × ${i.quantity}` : ''}`).join(', ')}
                <span className="hv-muted">{fmt(t.styles.orderLine, { status: t.styles.orderStatus[o.status] ?? o.status, min: minutesAgo(o.createdUtc, now) })}</span>
              </span>
              <span className="hv-sum">{cash(o.total)}</span>
            </li>
          ))}
        </ul>
      )}
    </section>
  );
}

/** The primary action of a hall: a new session on the first free PC (the start dialog lets the cashier choose another). */
export function StartButton({ p, className }: { p: HallProps; className?: string }) {
  const first = p.hall.free[0];
  if (!p.can.frontDesk) return null;
  return (
    <button type="button" className={`btn btn-primary hv-start ${className ?? ''}`} disabled={!first} onClick={() => first && p.start(first)}>
      <Icon name="play" /> {t.styles.startSession}
    </button>
  );
}

/** A seat element is the anchor of the PC menu: a click opens the menu with every action of the PC map. */
export function seatProps(p: HallProps, s: Seat) {
  return {
    'data-pc': s.id,
    role: 'button' as const,
    tabIndex: 0,
    'aria-haspopup': 'menu' as const,
    'aria-expanded': p.menuFor === s.id,
    onClick: () => p.toggleMenu(s.id),
    onKeyDown: (e: React.KeyboardEvent<HTMLElement>) => {
      if (e.target !== e.currentTarget || (e.key !== 'Enter' && e.key !== ' ')) return;
      e.preventDefault();
      p.toggleMenu(s.id);
    },
  };
}
