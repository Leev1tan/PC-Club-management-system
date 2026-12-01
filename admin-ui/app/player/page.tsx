'use client';
import { useCallback, useEffect, useState } from 'react';
import { LangSwitch } from '../auth';
import { api, isOffline, postJson } from '../api';
import { cash, clubClock, clubDateTime, fmt, lang, ledgerTypeLabel, messageText, setClubZone, setCurrency, t } from '../i18n';
import { ClubThemeProvider, useClubTheme } from '../theme';

// The self-service page of players (/player): sign-in with the lock-screen user name and PIN, then the own account,
// read only. The server sends only the data of the signed-in account (the id comes from the player cookie).
type Status = { enabled: boolean; demo: boolean; sessionMinutes: number; currency: string; currencySymbol: string; demoUsername: string | null; demoPin: string | null };
type Session = { pc: string; package: string | null; tariff: string | null; startUtc: string; endUtc: string | null; prepaid: boolean; paused: boolean; discountPercent: number };
type Line = {
  id: number; createdUtc: string; type: string; amount: number; balanceDelta: number; bonusDelta: number; debtDelta: number; balanceAfter: number | null;
  description: string | null; messageKey?: string | null; messageArgs?: string | null;
};
type Reservation = { id: number; status: string; startUtc: string; endUtc: string; pc: string | null; zone: string | null; deposit: number };
type Me = {
  username: string; displayName: string; balance: number; bonus: number; debt: number; tier: string | null; currency: string; timeZone: string;
  sessions: Session[]; ledger: Line[]; reservations: Reservation[];
};

const signed = (n: number) => `${n > 0 ? '+' : n < 0 ? '−' : ''}${cash(Math.abs(n))}`;

export default function PlayerPage() {
  return <ClubThemeProvider staff={false}><PlayerContent /></ClubThemeProvider>;
}

function PlayerContent() {
  const { logoUrl } = useClubTheme();
  const [status, setStatus] = useState<Status | null | undefined>(undefined);
  const [me, setMe] = useState<Me | null | undefined>(undefined);
  const [username, setUsername] = useState('');
  const [pin, setPin] = useState('');
  const [busy, setBusy] = useState(false);
  const [error, setError] = useState('');
  const [, setRev] = useState(0);

  // The static page is built in Ukrainian; the browser may show English: no text before the first effect (no hydration mismatch)
  const [mounted, setMounted] = useState(false);
  useEffect(() => { document.documentElement.lang = lang; setMounted(true); }, []);

  const loadMe = useCallback(async () => {
    try {
      const res = await api('/api/player/me');
      if (!res.ok) { setMe(null); return; }
      const data = (await res.json()) as Me;
      setClubZone(data.timeZone);
      if (setCurrency(data.currency)) setRev(v => v + 1);
      setMe(data);
    } catch {
      setMe(null);
    }
  }, []);

  useEffect(() => {
    (async () => {
      try {
        const res = await api('/api/player/status');
        const s = res.ok ? (await res.json()) as Status : null;
        if (s && setCurrency(s.currency)) setRev(v => v + 1);
        setStatus(s);
        if (s?.enabled) await loadMe(); else setMe(null);
      } catch {
        setStatus(null);
      }
    })();
  }, [loadMe]);

  const signIn = async () => {
    setBusy(true);
    setError('');
    try {
      const res = await postJson('/api/player/login', { username: username.trim(), pin });
      if (res.ok) { setPin(''); await loadMe(); return; }
      if (isOffline(res)) { setError(t.common.unreachable); return; }
      if (res.status === 429) {
        const body = await res.json().catch(() => null) as { code?: string; args?: string[] } | null;
        setError(body?.code === 'login_locked' ? fmt(t.portal.locked, { min: body.args?.[0] ?? '15' }) : t.portal.tooMany);
      } else setError(t.portal.wrong);
    } catch {
      setError(t.common.unreachable);
    } finally {
      setBusy(false);
    }
  };

  const signOut = async () => {
    await postJson('/api/player/logout');
    setMe(null);
  };

  if (!mounted) return <div className="book-page" aria-busy="true" />;
  return (
    <div className="book-page">
      <header className="book-header">
        <div className="book-brand">
          {/* eslint-disable-next-line @next/next/no-img-element */}
          {logoUrl && <img className="club-logo book-logo" src={logoUrl} alt={t.theme.logoAlt} />}
          <h1 className="book-title">{t.portal.title}</h1>
        </div>
        <LangSwitch />
      </header>
      {status?.demo && status.demoUsername && !me && (
        <div className="demo-banner book-banner" role="note">{fmt(t.portal.demoBanner, { user: status.demoUsername, pin: status.demoPin ?? '' })}</div>
      )}

      {status === undefined || (status?.enabled && me === undefined) ? <div className="book-card book-muted" aria-busy="true">{t.loading}</div>
        : !status?.enabled ? <div className="book-card">{t.portal.off}</div>
        : !me ? (
          <form className="book-card portal-signin" onSubmit={e => { e.preventDefault(); if (!busy) signIn(); }}>
            <h2 className="book-step-title">{t.portal.signInTitle}</h2>
            <p className="book-hint">{t.portal.signInHint}</p>
            <label className="form-label" htmlFor="pp-user">{t.portal.username}</label>
            <input id="pp-user" className="form-input" autoComplete="username" autoCapitalize="none" maxLength={100} required value={username}
              onChange={e => setUsername(e.target.value)} />
            <label className="form-label" htmlFor="pp-pin">{t.portal.pin}</label>
            <input id="pp-pin" className="form-input" type="password" autoComplete="current-password" maxLength={64} required value={pin}
              onChange={e => setPin(e.target.value)} />
            {error && <div className="auth-error" role="alert">{error}</div>}
            <button type="submit" className="btn btn-primary book-submit" disabled={busy || !username.trim() || !pin}>{t.portal.signIn}</button>
          </form>
        ) : <Account me={me} minutes={status.sessionMinutes} onSignOut={signOut} />}
    </div>
  );
}

function Account({ me, minutes, onSignOut }: { me: Me; minutes: number; onSignOut: () => void }) {
  return (
    <div className="portal">
      <div className="book-card">
        <div className="portal-head">
          <div>
            <h2 className="book-step-title">{fmt(t.portal.hello, { name: me.displayName })}</h2>
            <div className="book-hint data">@{me.username}</div>
          </div>
          <button className="btn btn-sm" onClick={onSignOut}>{t.portal.signOut}</button>
        </div>
        <div className="portal-tiles">
          <div className="portal-tile"><span>{t.portal.balance}</span><strong>{cash(me.balance)}</strong></div>
          <div className="portal-tile"><span>{t.portal.bonus}</span><strong>{cash(me.bonus)}</strong><small>{t.portal.bonusHint}</small></div>
          {me.debt > 0 && <div className="portal-tile portal-debt"><span>{t.portal.debt}</span><strong>{cash(me.debt)}</strong></div>}
          {me.tier && <div className="portal-tile"><span>{t.portal.tier}</span><strong className="data">{me.tier}</strong></div>}
        </div>
        <p className="book-hint">{fmt(t.portal.readOnly, { min: minutes })}</p>
      </div>

      <section className="book-card">
        <h2 className="book-step-title">{t.portal.sessions}</h2>
        {me.sessions.length === 0 ? <div className="book-muted">{t.portal.noSessions}</div> : (
          <ul className="portal-list">
            {me.sessions.map((s, i) => (
              <li key={i}>
                <strong className="data">{s.pc}</strong> · {s.package ?? s.tariff ?? '—'}
                <span className="portal-sub">
                  {s.endUtc ? fmt(t.portal.until, { time: clubClock(s.endUtc) }) : t.portal.open}
                  {s.paused && ` · ${t.portal.paused}`}{s.discountPercent > 0 && ` · −${s.discountPercent}%`}
                </span>
              </li>
            ))}
          </ul>
        )}
      </section>

      <section className="book-card">
        <h2 className="book-step-title">{t.portal.reservations}</h2>
        {me.reservations.length === 0 ? <div className="book-muted">{t.portal.noReservations}</div> : (
          <ul className="portal-list">
            {me.reservations.map(r => (
              <li key={r.id}>
                <strong>{clubDateTime(r.startUtc)}–{clubClock(r.endUtc)}</strong> · {r.pc ?? (r.zone ? fmt(t.portal.anyPc, { zone: r.zone }) : '—')}
                <span className="portal-sub">
                  {(t.resv.status as Record<string, string>)[r.status] ?? r.status}{r.deposit > 0 && ` · ${fmt(t.portal.deposit, { amount: cash(r.deposit) })}`}
                </span>
              </li>
            ))}
          </ul>
        )}
      </section>

      <section className="book-card">
        <h2 className="book-step-title">{fmt(t.portal.history, { n: me.ledger.length })}</h2>
        {me.ledger.length === 0 ? <div className="book-muted">{t.portal.noHistory}</div> : (
          <ul className="portal-list">
            {me.ledger.map(l => (
              <li key={l.id}>
                <span className="portal-row">
                  <span>{ledgerTypeLabel(l.type)}</span>
                  <span className="portal-amounts">
                    {l.balanceDelta !== 0 && <strong>{signed(l.balanceDelta)}</strong>}
                    {l.bonusDelta !== 0 && <span className="portal-bonus">{signed(l.bonusDelta)} {t.portal.bonus.toLowerCase()}</span>}
                    {l.debtDelta !== 0 && <span className="portal-debt">{signed(l.debtDelta)} {t.portal.debt.toLowerCase()}</span>}
                  </span>
                </span>
                <span className="portal-sub">
                  {clubDateTime(l.createdUtc)}{l.balanceAfter != null && ` · ${fmt(t.portal.after, { amount: cash(l.balanceAfter) })}`}
                </span>
                {(l.messageKey || l.description) && <span className="portal-sub">{messageText(l.messageKey, l.messageArgs) ?? l.description}</span>}
              </li>
            ))}
          </ul>
        )}
      </section>
    </div>
  );
}
