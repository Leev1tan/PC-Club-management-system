'use client';
import { ReactNode, useEffect, useState } from 'react';
import { getJson } from './api';
import { dateTime, clock, fmt, methodLabel, t } from './i18n';

/** The fields of a session row that the tab needs (SessionDetailView of the server). */
export type SessionRow = {
  id: string; deviceHostname: string | null; username: string | null; startUtc: string; endUtc: string | null; status: string;
  pausedUtc?: string | null; paymentMethod?: string | null;
};
type Page<S> = { items: S[]; total: number; page: number; pageSize: number };

const PAGE_SIZE = 50;

/**
 * The sessions tab (UX review open 8): the server pages the sessions (newest first) and searches by the player, the PC
 * and the club dates of the start, so the tab shows every session, not only the last 200. The page refreshes with the
 * other data of the screen (tick).
 */
export function SessionsTab<S extends SessionRow>({ tick, label, left, cost, actions }: {
  tick: unknown; label: (s: S) => ReactNode; left: (s: S) => ReactNode; cost: (s: S) => ReactNode; actions: (s: S) => ReactNode;
}) {
  const [status, setStatus] = useState<'all' | 'active' | 'ended'>('all');
  const [playerInput, setPlayerInput] = useState('');
  const [pcInput, setPcInput] = useState('');
  const [player, setPlayer] = useState('');
  const [pc, setPc] = useState('');
  const [from, setFrom] = useState('');
  const [to, setTo] = useState('');
  const [page, setPage] = useState(1);
  const [data, setData] = useState<Page<S> | null>(null);

  // The text filters search 350 ms after the last key
  useEffect(() => {
    const h = setTimeout(() => { setPlayer(playerInput.trim()); setPc(pcInput.trim()); setPage(1); }, 350);
    return () => clearTimeout(h);
  }, [playerInput, pcInput]);

  useEffect(() => {
    let live = true;
    const q = new URLSearchParams({ page: String(page), pageSize: String(PAGE_SIZE) });
    if (status !== 'all') q.set('status', status);
    if (player) q.set('player', player);
    if (pc) q.set('pc', pc);
    if (from) q.set('from', from);
    if (to) q.set('to', to);
    getJson<Page<S>>(`/api/sessions/search?${q}`).then(d => { if (live && d) setData(d); });
    return () => { live = false; };
  }, [status, player, pc, from, to, page, tick]);

  const pages = data ? Math.max(1, Math.ceil(data.total / data.pageSize)) : 1;
  const reset = () => { setStatus('all'); setPlayerInput(''); setPcInput(''); setFrom(''); setTo(''); setPage(1); };
  return (
    <>
      <div className="page-header">
        <span className="page-title">{t.sessions.title}</span>
        <div className="filter-bar" style={{ marginBottom: 0 }}>
          {(['all', 'active', 'ended'] as const).map(f => (
            <button key={f} className={`filter-chip ${status === f ? 'active' : ''}`} onClick={() => { setStatus(f); setPage(1); }}>
              {f === 'all' ? t.common.all : f === 'active' ? t.sessions.active : t.sessions.ended}
            </button>
          ))}
        </div>
      </div>
      <div className="session-search">
        <div className="form-group">
          <label className="form-label" htmlFor="ss-player">{t.sessionSearch.search}</label>
          <input id="ss-player" className="form-input" type="search" placeholder={t.pickPlayer.placeholder} value={playerInput} onChange={e => setPlayerInput(e.target.value)} />
        </div>
        <div className="form-group">
          <label className="form-label" htmlFor="ss-pc">{t.sessionSearch.pc}</label>
          <input id="ss-pc" className="form-input" type="search" value={pcInput} onChange={e => setPcInput(e.target.value)} />
        </div>
        <div className="form-group">
          <label className="form-label" htmlFor="ss-from">{t.sessionSearch.from}</label>
          <input id="ss-from" className="form-input" type="date" value={from} onChange={e => { setFrom(e.target.value); setPage(1); }} />
        </div>
        <div className="form-group">
          <label className="form-label" htmlFor="ss-to">{t.sessionSearch.to}</label>
          <input id="ss-to" className="form-input" type="date" value={to} onChange={e => { setTo(e.target.value); setPage(1); }} />
        </div>
        <button className="btn" onClick={reset}>{t.sessionSearch.reset}</button>
      </div>

      <div className="table-wrapper">
        <table className="data-table">
          <thead><tr>
            <th>{t.sessions.col.pc}</th><th>{t.sessions.col.player}</th><th>{t.sessions.col.tariff}</th><th>{t.sessions.col.start}</th><th>{t.sessions.col.left}</th><th>{t.sessions.col.cost}</th><th>{t.sessions.col.status}</th><th></th>
          </tr></thead>
          <tbody>
            {!data ? (
              <tr><td colSpan={8} style={{ textAlign: 'center', padding: 40, color: 'var(--text-muted)' }}>{t.loading}</td></tr>
            ) : data.items.length === 0 ? (
              <tr><td colSpan={8} style={{ textAlign: 'center', padding: 40, color: 'var(--text-muted)' }}>{t.sessions.empty}</td></tr>
            ) : data.items.map(s => (
              <tr key={s.id}>
                <td style={{ fontWeight: 600, color: 'var(--text-primary)' }}>{s.deviceHostname || '—'}</td>
                <td>{s.username || t.guest}</td>
                <td>{label(s)}</td>
                <td>{dateTime(s.startUtc)}</td>
                <td style={{ color: s.status === 'active' ? 'var(--info)' : 'var(--text-muted)' }}>
                  {s.status === 'active' ? left(s) : s.endUtc ? clock(s.endUtc) : '—'}
                </td>
                <td style={{ fontWeight: 600 }}>{cost(s)}</td>
                <td>
                  <span className={`badge ${s.status !== 'active' ? 'badge-amber' : s.pausedUtc ? 'badge-amber' : 'badge-green'}`}>
                    {s.status !== 'active' ? t.sessions.statusEnded : s.pausedUtc ? t.session.paused : t.sessions.statusActive}
                  </span>
                  <div className="user-chip">{methodLabel(s.paymentMethod)}</div>
                </td>
                <td>{s.status === 'active' && actions(s)}</td>
              </tr>
            ))}
          </tbody>
        </table>
      </div>
      {data && (
        <div className="pager" role="navigation" aria-label={t.sessions.title}>
          <span className="user-chip">{fmt(t.sessionSearch.total, { n: data.total })}</span>
          <button className="btn btn-sm" disabled={page <= 1} onClick={() => setPage(p => Math.max(1, p - 1))}>{t.sessionSearch.prev}</button>
          <span className="user-chip">{fmt(t.sessionSearch.page, { page: data.page, pages })}</span>
          <button className="btn btn-sm" disabled={page >= pages} onClick={() => setPage(p => p + 1)}>{t.sessionSearch.next}</button>
        </div>
      )}
    </>
  );
}
