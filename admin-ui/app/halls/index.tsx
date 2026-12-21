'use client';
// The hall view and the dashboard of a new style (styles phase 1). The four club themes keep the PC map of app/page.tsx.
import type { ReactNode } from 'react';
import { cash, dateOnly, fmt, t } from '../i18n';
import { BoardHall } from './board';
import { KeycapsHall } from './keycaps';
import { LanHall } from './lan2004';
import { LanshiftHall } from './lanshift';
import { HallProps, zonePrice } from './model';
import { NotebookHall } from './notebook';
import { OnAirHall } from './onair';
import { Flaps, FreeList, NextList, OrderList, StartButton } from './parts';
import { PlanHall } from './plan';

import './halls.css';

export function HallView({ style, p, banner }: { style: string; p: HallProps; banner?: ReactNode }) {
  switch (style) {
    case 'plan': return <PlanHall p={p} banner={banner} />;
    case 'board': return <BoardHall p={p} banner={banner} />;
    case 'notebook': return <NotebookHall p={p} banner={banner} />;
    case 'onair': return <OnAirHall p={p} banner={banner} />;
    case 'keycaps': return <KeycapsHall p={p} banner={banner} />;
    case 'lan2004': return <LanHall p={p} banner={banner} />;
    case 'lanshift': return <LanshiftHall p={p} banner={banner} />;
    default: return null;
  }
}

/** A key figure in the signature of the style: flap tiles on the board, plain figures elsewhere (the CSS of the style). */
function Figure({ style, value }: { style: string; value: string }) {
  return style === 'board' ? <Flaps text={value} className="big" /> : <span className="dash-fig-value">{value}</span>;
}

/**
 * The dashboard of a new style: the key figures of the hall in the signature of the style, the sessions that end next,
 * the free PCs and the orders, then the active sessions and the zones of the classic dashboard (the same data).
 */
export function StyleDashboard({ style, p, sessions, zones }: { style: string; p: HallProps; sessions: ReactNode; zones: ReactNode }) {
  const c = p.hall.counts;
  const figures: { key: string; label: string; value: string; sub?: string; tone?: string }[] = [
    { key: 'busy', label: t.styles.counts.busy, value: String(c.busy), sub: fmt(t.dashboard.online, { n: c.online }) },
    { key: 'free', label: t.styles.counts.free, value: String(c.free), tone: 'ok' },
    { key: 'paused', label: t.styles.counts.paused, value: String(c.paused) },
    { key: 'offline', label: t.styles.counts.offline, value: String(c.offline), tone: c.offline > 0 ? 'danger' : undefined },
  ];
  if (p.revenue) figures.push({ key: 'revenue', label: t.styles.revenueToday, value: cash(p.revenue.today), sub: `${t.styles.week}: ${cash(p.revenue.week)}` });
  return (
    <div className={`style-dash dash-${style}`}>
      <div className="page-header">
        <span className="page-title">{t.nav.dashboard}</span>
        <span className="page-sub">{dateOnly(new Date(p.now).toISOString())} · {fmt(t.styles.summary, { busy: c.busy, free: c.free, paused: c.paused, offline: c.offline })}</span>
        <StartButton p={p} />
      </div>
      <div className="dash-figs">
        {figures.map(f => (
          <div key={f.key} className={`dash-fig fig-${f.key} ${f.tone ?? ''}`}>
            <span className="dash-fig-label">{f.label}</span>
            <Figure style={style} value={f.value} />
            {f.sub && <span className="dash-fig-sub">{f.sub}</span>}
          </div>
        ))}
      </div>
      <div className="dash-cols">
        <div className="dash-main">{sessions}</div>
        <div className="dash-rail">
          <NextList p={p} style={style} />
          <FreeList p={p} priceOf={s => zonePrice(p, s)} />
          <OrderList orders={p.orders} now={p.now} />
        </div>
      </div>
      {zones}
    </div>
  );
}
