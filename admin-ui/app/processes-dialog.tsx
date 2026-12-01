'use client';
import { useCallback, useEffect, useMemo, useRef, useState } from 'react';
import { postJson } from './api';
import { clubClock, clubDateTime, clubZoneId, fmt, locale, t } from './i18n';
import { Icon } from './icons';

type ToastFn = (message: string, type?: 'success' | 'error' | 'info') => void;

/** The PC of the dialog; sessionOf: the player or guest of the active session (the confirm says that the session goes on). */
export type ProcessTarget = { id: string; hostname: string; sessionOf?: string | null };

/** A row of POST /api/devices/{id}/processes (Cms.Shared.RemoteProcess). startedUtc and cpuPercent: null when Windows refuses them. */
type Proc = {
  pid: number; name: string; sessionId: number; memoryMb: number; startedUtc: string | null; cpuPercent: number | null;
  windowTitle: string | null; protected: boolean; kind: 'app' | 'club' | 'system';
};
type ProcList = { hostname: string; takenUtc: string; total: number; truncated: boolean; simulated: boolean; processes: Proc[] };
type KillAnswer = { outcome: 'killed' | 'not_found' | 'protected' | 'failed'; reason: string | null; simulated: boolean };
/** A refusal of the server: code (pc_offline, pc_timeout, agent_outdated, lock_screen_unavailable, processes_busy, ...) and its text. */
type Problem = { code: string; error: string };

async function problemOf(res: Response): Promise<Problem> {
  let body: { code?: string; error?: string; title?: string } | null = null;
  try { body = await res.json(); } catch { body = null; }
  const code = body?.code ?? (res.status === 403 ? 'processes_forbidden' : res.status === 504 ? 'pc_timeout' : 'other');
  return { code, error: body?.error ?? body?.title ?? `HTTP ${res.status}` };
}

const problemText = (p: Problem) => t.processes.error[p.code] ?? { title: t.processes.error.other.title, hint: p.error };

const memory = (mb: number) => mb >= 1024
  ? `${(mb / 1024).toLocaleString(locale, { minimumFractionDigits: 1, maximumFractionDigits: 1 })} ${t.processes.gb}`
  : `${Math.round(mb).toLocaleString(locale)} ${t.processes.mb}`;

const cpu = (value: number | null) => value === null ? t.processes.unknown : `${value.toLocaleString(locale, { maximumFractionDigits: 1 })} %`;

/** The start in the club time zone: the time today, else the date and the time. */
const started = (iso: string | null) => {
  if (!iso) return t.processes.unknown;
  return Date.now() - new Date(iso).getTime() < 20 * 3600_000 ? clubClock(iso) : clubDateTime(iso);
};

/**
 * The running processes of a club PC (Owner, Manager, Tech): search, sort by memory or CPU, system processes behind a switch, and
 * the end of a frozen or forbidden program after a confirmation. The server asks the PC (about 2-5 s, at most 12 s) and says why
 * when it cannot: offline, no answer, an old agent, a silent lock screen. Protected rows (Windows, club) have no end button; the
 * server and the PC refuse them too. Every end is in the audit log; the list views are not.
 */
export function ProcessesDialog({ target, toast, onClose }: { target: ProcessTarget; toast: ToastFn; onClose: () => void }) {
  const [list, setList] = useState<ProcList | null>(null);
  const [loading, setLoading] = useState(true);
  const [problem, setProblem] = useState<Problem | null>(null);
  const [query, setQuery] = useState('');
  const [sort, setSort] = useState<'memory' | 'cpu'>('memory');
  const [showSystem, setShowSystem] = useState(false);
  const [confirm, setConfirm] = useState<Proc | null>(null);
  const [killing, setKilling] = useState(false);
  const alive = useRef(true);
  const started0 = useRef(false);
  const seq = useRef(0);

  useEffect(() => {
    alive.current = true;
    return () => { alive.current = false; };
  }, []);

  const load = useCallback(async () => {
    const n = ++seq.current;
    setLoading(true);
    try {
      const res = await postJson(`/api/devices/${target.id}/processes`);
      if (!alive.current || n !== seq.current) return;
      if (res.ok) {
        setList(await res.json() as ProcList);
        setProblem(null);
      } else {
        setProblem(await problemOf(res));
      }
    } catch {
      if (alive.current && n === seq.current) setProblem({ code: 'unreachable', error: t.common.unreachable });
    } finally {
      if (alive.current && n === seq.current) setLoading(false);
    }
  }, [target.id]);

  // One request when the dialog opens (also under the double effects of the React dev mode: the server allows one list per PC)
  useEffect(() => {
    if (started0.current) return;
    started0.current = true;
    load();
  }, [load]);

  // Esc closes the confirmation first, then the dialog
  useEffect(() => {
    const onKey = (e: KeyboardEvent) => {
      if (e.key !== 'Escape' || killing) return;
      if (confirm) setConfirm(null); else onClose();
    };
    window.addEventListener('keydown', onKey);
    return () => window.removeEventListener('keydown', onKey);
  }, [confirm, killing, onClose]);

  const systemCount = list?.processes.filter(p => p.kind === 'system').length ?? 0;
  const appCount = list?.processes.filter(p => p.kind === 'app').length ?? 0;
  const q = query.trim().toLocaleLowerCase(locale);
  const rows = useMemo(() => {
    if (!list) return [];
    return list.processes
      .filter(p => showSystem || p.kind !== 'system')
      .filter(p => !q || p.name.toLocaleLowerCase(locale).includes(q) || (p.windowTitle ?? '').toLocaleLowerCase(locale).includes(q) || String(p.pid) === q)
      .sort((a, b) => sort === 'cpu'
        ? (b.cpuPercent ?? -1) - (a.cpuPercent ?? -1) || b.memoryMb - a.memoryMb
        : b.memoryMb - a.memoryMb || a.name.localeCompare(b.name));
  }, [list, q, showSystem, sort]);

  const kill = async (p: Proc) => {
    setKilling(true);
    try {
      const res = await postJson(`/api/devices/${target.id}/processes/kill`, { pid: p.pid, name: p.name, startedUtc: p.startedUtc });
      const values = { name: p.name, host: target.hostname };
      if (res.ok) {
        const a = await res.json() as KillAnswer;
        if (a.outcome === 'killed') {
          toast(fmt(a.simulated ? t.processes.result.killedSimulated : t.processes.result.killed, values) +
            (a.reason === 'children_left' ? ` ${t.processes.result.childrenLeft}` : ''), 'success');
        } else if (a.outcome === 'not_found') toast(fmt(t.processes.result.notFound, values), 'info');
        else if (a.outcome === 'protected') toast(fmt(t.processes.result.protected, values), 'error');
        else toast(fmt(t.processes.result.failed, { ...values, reason: a.reason ?? t.none }), 'error');
      } else {
        const pr = await problemOf(res);
        toast(pr.code === 'process_protected' ? fmt(t.processes.result.protected, values)
          : pr.code === 'pc_timeout' ? t.processes.result.timeout
          : problemText(pr).title, 'error');
      }
    } catch {
      toast(t.common.unreachable, 'error');
    } finally {
      if (alive.current) {
        setKilling(false);
        setConfirm(null);
        load(); // the list after the end, also after an error (the PC may have gone offline)
      }
    }
  };

  const state = problem ? problemText(problem) : null;

  return (
    <div className="modal-overlay" onClick={() => { if (!killing && !confirm) onClose(); }}>
      <div className="modal modal-wide proc-modal" role="dialog" aria-modal="true" aria-labelledby="proc-title" onClick={e => e.stopPropagation()}>
        <div className="modal-title" id="proc-title">{fmt(t.processes.title, { host: target.hostname })}</div>
        <p className="auth-sub">{t.processes.hint}</p>

        {list && !state && <div className="proc-toolbar">
          <input className="form-input" type="search" value={query} onChange={e => setQuery(e.target.value)} placeholder={t.processes.search}
            aria-label={t.processes.search} />
          <div className="filter-bar proc-sort" role="group" aria-label={t.processes.sortLabel}>
            <button className={`filter-chip ${sort === 'memory' ? 'active' : ''}`} aria-pressed={sort === 'memory'} onClick={() => setSort('memory')}>{t.processes.sortMemory}</button>
            <button className={`filter-chip ${sort === 'cpu' ? 'active' : ''}`} aria-pressed={sort === 'cpu'} onClick={() => setSort('cpu')}>{t.processes.sortCpu}</button>
          </div>
          <label className="check-row">
            <input type="checkbox" checked={showSystem} onChange={e => setShowSystem(e.target.checked)} />
            {fmt(t.processes.showSystem, { n: systemCount })}
          </label>
          <button className="btn btn-sm" onClick={load} disabled={loading || killing}>{loading ? t.processes.refreshing : t.processes.refresh}</button>
        </div>}

        {list && !state && (
          <div className="proc-meta">
            <span>{fmt(t.processes.summary, { apps: appCount, total: list.total })}</span>
            <span>{fmt(t.processes.takenAt, { time: new Date(list.takenUtc).toLocaleTimeString(locale, { timeZone: clubZoneId() }) })}</span>
            {list.truncated && <span>{fmt(t.processes.truncated, { shown: list.processes.length, total: list.total })}</span>}
            {list.simulated && <span className="badge badge-amber">{t.processes.simulated}</span>}
          </div>
        )}

        <div aria-live="polite">
          {loading && !list && !state && (
            <div className="empty-state" aria-busy="true">
              <div className="empty-state-icon proc-busy"><Icon name="devices" /></div>
              <div className="empty-state-title">{t.processes.loading}</div>
            </div>
          )}

          {state && !loading && (
            <div className="empty-state" role="alert">
              <div className="empty-state-icon"><Icon name={problem?.code === 'pc_offline' ? 'offline' : problem?.code === 'agent_outdated' ? 'upgrade' : problem?.code === 'pc_timeout' ? 'sessions' : 'warning'} /></div>
              <div className="empty-state-title">{state.title}</div>
              <div className="empty-state-sub">{fmt(state.hint, { error: problem?.error ?? '' })}</div>
              <button className="btn btn-sm proc-retry" onClick={load}>{t.processes.tryAgain}</button>
            </div>
          )}
          {state && loading && (
            <div className="empty-state" aria-busy="true">
              <div className="empty-state-icon proc-busy"><Icon name="devices" /></div>
              <div className="empty-state-title">{t.processes.loading}</div>
            </div>
          )}

          {list && !state && rows.length === 0 && (
            <div className="empty-state">
              <div className="empty-state-icon"><Icon name={q ? 'search' : 'check'} /></div>
              <div className="empty-state-title">{q ? fmt(t.processes.emptySearch, { q: query.trim() }) : t.processes.emptyApps}</div>
              {!q && !showSystem && <div className="empty-state-sub">{t.processes.emptyAppsHint}</div>}
            </div>
          )}

          {list && !state && rows.length > 0 && (
            <div className={`proc-scroll ${loading ? 'proc-stale' : ''}`}>
              <table className="data-table proc-table">
                <thead><tr>
                  <th>{t.processes.col.name}</th><th>{t.processes.col.title}</th><th className="num">{t.processes.col.memory}</th>
                  <th className="num">{t.processes.col.cpu}</th><th>{t.processes.col.started}</th><th>{t.processes.col.action}</th>
                </tr></thead>
                <tbody>
                  {rows.map(p => (
                    <tr key={p.pid} className={p.kind === 'system' ? 'proc-row-system' : undefined}>
                      <td><span className="proc-name">{p.name}</span><span className="proc-pid">{p.pid}</span></td>
                      <td className="proc-title" data-label={t.processes.col.title} title={p.windowTitle ?? undefined}>{p.windowTitle ?? t.none}</td>
                      <td className="num" data-label={t.processes.col.memory}>{memory(p.memoryMb)}</td>
                      <td className="num" data-label={t.processes.col.cpu} title={p.cpuPercent === null ? t.processes.unknownHint : undefined}>{cpu(p.cpuPercent)}</td>
                      <td data-label={t.processes.col.started} title={p.startedUtc === null ? t.processes.unknownHint : undefined}>{started(p.startedUtc)}</td>
                      <td className="proc-action">
                        {p.protected
                          ? <span className="proc-lock" title={p.kind === 'club' ? t.processes.protectedClub : t.processes.protectedSystem}>
                              <Icon name="lock" /> {p.kind === 'club' ? t.processes.lockedClub : p.kind === 'system' ? t.processes.lockedSystem : t.processes.lockedOther}
                            </span>
                          : <button className="btn btn-danger btn-sm" disabled={killing || loading} onClick={() => setConfirm(p)}
                              aria-label={fmt(t.processes.endAria, { name: p.name })}>{t.processes.end}</button>}
                      </td>
                    </tr>
                  ))}
                </tbody>
              </table>
            </div>
          )}
        </div>

        <div className="modal-actions">
          <button className="btn" onClick={onClose} disabled={killing}>{t.close}</button>
        </div>
      </div>

      {confirm && (
        <div className="modal-overlay proc-confirm-overlay" onClick={e => { e.stopPropagation(); if (!killing) setConfirm(null); }}>
          <div className="modal proc-confirm" role="alertdialog" aria-modal="true" aria-labelledby="proc-confirm-title" aria-describedby="proc-confirm-warning" onClick={e => e.stopPropagation()}>
            <div className="modal-title" id="proc-confirm-title">{fmt(t.processes.confirm.title, { name: confirm.name, host: target.hostname })}</div>
            <div className="power-warning" id="proc-confirm-warning" role="alert"><Icon name="warning" /> {t.processes.confirm.warning}</div>
            {target.sessionOf && <p className="auth-sub">{fmt(t.processes.confirm.session, { who: target.sessionOf })}</p>}
            <dl className="power-facts">
              <dt>{t.processes.confirm.pid}</dt><dd className="mono">{confirm.pid}</dd>
              {confirm.windowTitle && <><dt>{t.processes.confirm.window}</dt><dd>{confirm.windowTitle}</dd></>}
              <dt>{t.processes.confirm.started}</dt><dd>{started(confirm.startedUtc)}</dd>
              <dt>{t.processes.confirm.memory}</dt><dd>{memory(confirm.memoryMb)}</dd>
            </dl>
            <div className="modal-actions">
              <button className="btn" onClick={() => setConfirm(null)} disabled={killing} autoFocus>{t.cancel}</button>
              <button className="btn btn-danger" onClick={() => kill(confirm)} disabled={killing}>{killing ? t.processes.confirm.busy : t.processes.confirm.confirm}</button>
            </div>
          </div>
        </div>
      )}
    </div>
  );
}
