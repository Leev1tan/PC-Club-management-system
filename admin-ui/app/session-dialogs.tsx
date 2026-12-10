'use client';
import { pressable } from './pressable';
import { useEffect, useMemo, useState } from 'react';
import { api, apiError, errorText, getJson, postJson } from './api';
import { ApiError, Package, StartQuote, Tariff, TransferQuote, clockTime, isOverrun } from './billing';
import { cash, fmt, methodLabel, money, t } from './i18n';
import { Icon } from './icons';
import { PickedPlayer, PlayerPicker } from './player-picker';

type ToastFn = (message: string, type?: 'success' | 'error' | 'info') => void;
type PlayerLite = { id: string; username: string; displayName: string; balance: number; bonusPoints: number; debt?: number };
type DeviceLite = {
  id: string; hostname: string; zoneId: string | null; zoneName: string | null; status: string;
  occupancyStatus: string; enrollment?: string;
};
export type SessionLite = {
  id: string; deviceId: string; deviceHostname: string | null; userId: string | null; username: string | null;
  isPrepaid: boolean; endUtc: string | null; pausedUtc?: string | null; cutoffUtc?: string | null; totalCost: number;
  currentCost?: number | null; tariffName: string | null; packageName?: string | null;
};

type Method = 'balance' | 'cash' | 'card' | 'free';

function MethodPicker({ value, onChange, player, free }: { value: Method; onChange: (m: Method) => void; player: boolean; free?: boolean }) {
  const options: Method[] = [...(player ? ['balance', 'cash', 'card'] as Method[] : ['cash', 'card'] as Method[]), ...(free ? ['free'] as Method[] : [])];
  return (
    <div className="quick-select-grid" style={{ gridTemplateColumns: `repeat(${options.length}, 1fr)` }}>
      {options.map(m => (
        <div key={m} className={`quick-select-item ${value === m ? 'selected' : ''}`} {...pressable(() => onChange(m), value === m)}>
          <div className="quick-select-label">{methodLabel(m)}</div>
        </div>
      ))}
    </div>
  );
}

const durations = [
  { min: 30, label: `30 ${t.minutesShort}` }, { min: 60, label: `1 ${t.hoursShort}` }, { min: 120, label: `2 ${t.hoursShort}` },
  { min: 180, label: `3 ${t.hoursShort}` }, { min: 300, label: `5 ${t.hoursShort}` }, { min: null as number | null, label: t.session.open },
];

/** The price of a start before the start: the same numbers as the start (server quote, UX review open 1). */
export function QuoteBox({ quote, loading }: { quote: StartQuote | null; loading: boolean }) {
  if (!quote) return loading ? <div className="cost-box" aria-busy="true">{t.quote.loading}</div> : null;
  const line = (label: string, value: string, cls = '') => (
    <div className={`quote-line ${cls}`}><span>{label}</span><span>{value}</span></div>
  );
  const discountLabel = quote.discountKind === 'promo'
    ? fmt(t.quote.discountPromo, { name: quote.discountName ?? '', percent: quote.discountPercent })
    : fmt(t.quote.discountTier, { name: quote.discountName ?? '', percent: quote.discountPercent });
  const player = quote.balanceAfter !== null;
  return (
    <div className="cost-box quote-box" role="status" aria-live="polite">
      <div className="quote-title"><Icon name="price" /> {t.quote.title}</div>
      {(quote.kind === 'open' || quote.kind === 'balance') && quote.pricePerHourNow !== null && (
        <div className="quote-note">{fmt(t.quote.openNow, { price: cash(quote.pricePerHourNow) })}</div>
      )}
      {quote.kind === 'balance' && quote.endUtc && <div className="quote-note">{fmt(t.quote.balanceUntil, { time: clockTime(quote.endUtc) })}</div>}
      {quote.listPrice > 0 && line(t.quote.list, cash(quote.listPrice))}
      {quote.discount > 0 && line(discountLabel, `−${cash(quote.discount)}`, 'money-minus')}
      {quote.promoBonus > 0 && line(`${t.quote.promoBonus} ${quote.promoCode ?? ''}`, `+${cash(quote.promoBonus)}`)}
      {quote.deposit > 0 && line(t.quote.deposit, `+${cash(quote.deposit)}`)}
      {(quote.kind !== 'open' && quote.kind !== 'balance') && line(t.quote.toPay, quote.free ? t.pay.free : cash(quote.price), 'quote-total')}
      {(quote.happyHourAmount ?? 0) > 0 && line(`· ${t.quote.happyHour}`, cash(quote.happyHourAmount))}
      {quote.fromBonus > 0 && line(t.quote.fromBonus, cash(quote.fromBonus))}
      {quote.fromBalance > 0 && line(t.quote.fromBalance, cash(quote.fromBalance))}
      {quote.atDesk > 0 && line(`${t.quote.atDesk} (${methodLabel(quote.paymentMethod)})`, cash(quote.atDesk))}
      {quote.slices.length > 1 && (
        <div className="quote-slices">
          {quote.slices.map((s, i) => (
            <span key={i}>{clockTime(s.startUtc)}–{clockTime(s.endUtc)} · {s.ruleName ?? t.tariffs.base} · {cash(s.pricePerHour)}/{t.hoursShort} = {cash(s.amount)}</span>
          ))}
        </div>
      )}
      {quote.endUtc && quote.kind !== 'balance' && <div className="quote-note">{fmt(t.quote.endsAt, { time: clockTime(quote.endUtc) })}</div>}
      {player && !quote.insufficient && (
        <div className="quote-note">{fmt(t.quote.balanceAfter, { balance: cash(quote.balanceAfter), bonus: cash(quote.bonusAfter) })}</div>
      )}
      {quote.insufficient && <div className="auth-error" role="alert">{t.quote.insufficient}</div>}
    </div>
  );
}

/**
 * A later reservation or event of the PC (409 session_into_reservation / session_into_event, UX review open 3, audit
 * item 5): the latest end and the most minutes,
 * a button that sells them (or, for a resume or a move, a hint), and for a manager the override with a reason (audited
 * by the server).
 */
export function OverrunBox({ error, onSell, sellLabel, hint, canOverride, override, setOverride, reason, setReason }: {
  error: ApiError; onSell?: (minutes: number) => void; sellLabel?: string; hint?: string; canOverride: boolean;
  override: boolean; setOverride: (on: boolean) => void; reason: string; setReason: (text: string) => void;
}) {
  const [name, start, end, minutesText] = error.args;
  const minutes = Number(minutesText) || 0;
  const event = error.code === 'session_into_event';
  return (
    <div className="resv-hold-box" role="alert">
      <div><strong>{event ? t.overrun.eventTitle : t.overrun.title}.</strong> {fmt(event ? t.overrun.eventText : t.overrun.text,
        { name: name ?? '', start: start ?? '', end: end ?? '', minutes })}</div>
      {onSell && sellLabel
        ? (minutes > 0
          ? <button type="button" className="btn btn-sm btn-primary" style={{ marginTop: 6 }} onClick={() => onSell(minutes)}>{fmt(sellLabel, { minutes })}</button>
          : <div className="auth-sub">{event ? t.overrun.eventNone : t.overrun.none}</div>)
        : hint && <div className="auth-sub">{hint}</div>}
      {canOverride && (
        <>
          <label className="check-row"><input type="checkbox" checked={override} onChange={e => setOverride(e.target.checked)} /> {event ? t.overrun.eventOverride : t.overrun.override}</label>
          {override && <input className="form-input" placeholder={t.overrun.reason} aria-label={t.overrun.reason} value={reason} onChange={e => setReason(e.target.value)} />}
        </>
      )}
    </div>
  );
}

/** Asks the server for the price whenever the request changes (300 ms after the last change). */
export function useQuote(path: string | null, body: unknown): { quote: StartQuote | null; error: ApiError | null; loading: boolean } {
  const [state, setState] = useState<{ quote: StartQuote | null; error: ApiError | null; loading: boolean }>({ quote: null, error: null, loading: false });
  const key = path ? path + JSON.stringify(body) : null;
  useEffect(() => {
    if (!path) { setState({ quote: null, error: null, loading: false }); return; }
    let live = true;
    setState(s => ({ ...s, loading: true }));
    const timer = setTimeout(async () => {
      const res = await postJson(path, body);
      if (!live) return;
      if (res.ok) setState({ quote: await res.json() as StartQuote, error: null, loading: false });
      else setState({ quote: null, error: await apiError(res), loading: false });
    }, 300);
    return () => { live = false; clearTimeout(timer); };
    // eslint-disable-next-line react-hooks/exhaustive-deps
  }, [key]);
  return state;
}

/** Start a session on a free PC: tariff time (prepaid or open-ended) or a package of the PC's zone. */
export function StartSessionDialog({ device, tariffs, toast, onClose, onDone, canGiveFree = false, reservation = null, canOverride = false }: {
  device: { id: string; hostname: string; zoneId: string | null }; tariffs: Tariff[];
  toast: ToastFn; onClose: () => void; onDone: () => void; canGiveFree?: boolean;
  /** The reservation that holds the PC (a start needs the override of a manager). */
  reservation?: { name: string; startLocal: string; startUtc?: string; held: boolean; isEvent?: boolean } | null; canOverride?: boolean;
}) {
  const held = !!reservation?.held;
  const [override, setOverride] = useState(false);
  const zoneTariffs = useMemo(() => tariffs.filter(x => !x.zoneId || x.zoneId === device.zoneId), [tariffs, device.zoneId]);
  const defaultTariff = zoneTariffs.find(x => x.zoneId === device.zoneId && x.isDefault) ?? zoneTariffs.find(x => x.zoneId === device.zoneId)
    ?? zoneTariffs.find(x => x.isDefault) ?? zoneTariffs[0];
  const [mode, setMode] = useState<'tariff' | 'package'>('tariff');
  const [tariffId, setTariffId] = useState(defaultTariff?.id ?? '');
  const [duration, setDuration] = useState<number | null>(60);
  const [packages, setPackages] = useState<Package[] | null>(null);
  const [packageId, setPackageId] = useState('');
  const [player, setPlayer] = useState<PickedPlayer | null>(null);
  const [method, setMethod] = useState<Method>('cash');
  const [useBonus, setUseBonus] = useState(true);
  const [busy, setBusy] = useState(false);
  const [reason, setReason] = useState('');
  const [promo, setPromo] = useState('');
  const [overrun, setOverrun] = useState(false);
  const [overrunReason, setOverrunReason] = useState('');

  useEffect(() => {
    getJson<Package[]>(`/api/packages?deviceId=${device.id}&activeOnly=true`).then(list => {
      setPackages(list ?? []);
      setPackageId(list?.find(p => p.availableNow)?.id ?? '');
    });
  }, [device.id]);

  useEffect(() => { setMethod(player ? 'balance' : 'cash'); }, [player]);

  const prepaid = mode === 'package' || duration !== null;
  const free = prepaid && method === 'free';
  const promoCode = player && !free && promo.trim() ? promo.trim() : null;
  const body = mode === 'package'
    ? { deviceId: device.id, userId: player?.id ?? null, packageId, paymentMethod: method, useBonus, reason: free ? reason : null,
        overrideReservation: (held && override) || overrun, overrideReason: overrun ? overrunReason : null, promoCode }
    : { deviceId: device.id, tariffId, userId: player?.id ?? null, durationMinutes: duration, paymentMethod: prepaid ? method : null, useBonus,
        reason: free ? reason : null, overrideReservation: (held && override) || overrun, overrideReason: overrun ? overrunReason : null, promoCode };
  const ready = mode === 'package' ? !!packageId : !!tariffId;
  const { quote, error, loading } = useQuote(ready ? '/api/sessions/quote' : null, body);
  const overrunError = isOverrun(error) ? error : null;
  // The box stays while a manager allows the overrun and types the reason (the quote then answers with a price)
  const [overrunInfo, setOverrunInfo] = useState<ApiError | null>(null);
  useEffect(() => {
    if (overrunError) setOverrunInfo(overrunError);
    else if (!overrun && (quote || error)) setOverrunInfo(null);
  }, [overrunError, overrun, quote, error]);
  const debtBlocks = !prepaid && (player?.debt ?? 0) > 0;
  const custom = duration !== null && !durations.some(d => d.min === duration);

  const start = async () => {
    setBusy(true);
    const res = await postJson('/api/sessions', body);
    setBusy(false);
    if (!res.ok) { toast(`${t.common.errorPrefix}: ${await errorText(res)}`, 'error'); return; }
    // The paid amount: it shows a promo discount or a bonus payment at once
    const started = await res.json().catch(() => null) as { totalCost?: number; isPrepaid?: boolean } | null;
    toast(t.session.started + (started?.isPrepaid && typeof started.totalCost === 'number' ? ` · ${cash(started.totalCost)}` : ''), 'success');
    onDone();
  };

  return (
    <div className="modal-overlay" onClick={onClose}>
      <div className="modal" role="dialog" aria-modal="true" onClick={e => e.stopPropagation()}>
        <div className="modal-title">{fmt(t.session.startTitle, { host: device.hostname })}</div>
        {held && (
          <div className="resv-hold-box">
            {fmt(reservation!.isEvent ? t.events.heldWarning : t.resv.heldWarning, { name: reservation!.name, time: reservation!.startLocal })}
            {canOverride && <label className="check-row"><input type="checkbox" checked={override} onChange={e => setOverride(e.target.checked)} /> {t.resv.override}</label>}
          </div>
        )}
        <div className="filter-bar">
          <button className={`filter-chip ${mode === 'tariff' ? 'active' : ''}`} onClick={() => setMode('tariff')}>{t.session.modeTariff}</button>
          <button className={`filter-chip ${mode === 'package' ? 'active' : ''}`} onClick={() => setMode('package')}>
            {t.session.modePackage} {packages && `(${packages.length})`}
          </button>
        </div>

        {mode === 'tariff' ? (
          <>
            <div className="form-group">
              <label className="form-label" htmlFor="start-tariff">{t.session.tariff}</label>
              <select id="start-tariff" className="form-select" value={tariffId} onChange={e => setTariffId(e.target.value)}>
                {zoneTariffs.map(x => (
                  <option key={x.id} value={x.id}>{x.name} — {t.session.current.toLowerCase()} {cash(x.priceNow)}/{t.hoursShort}{x.ruleNow ? ` (${x.ruleNow})` : ''}</option>
                ))}
              </select>
            </div>
            <div className="form-group">
              <label className="form-label">{t.session.duration}</label>
              <div className="quick-select-grid">
                {durations.map(d => (
                  <div key={d.label} className={`quick-select-item ${duration === d.min ? 'selected' : ''}`} {...pressable(() => setDuration(d.min), duration === d.min)}>
                    <div className="quick-select-label">{d.label}</div>
                  </div>
                ))}
                {custom && (
                  <div className="quick-select-item selected" {...pressable(() => undefined, true)}>
                    <div className="quick-select-label">{duration} {t.minutesShort}</div>
                  </div>
                )}
              </div>
              {duration === null && <div className="auth-sub">{t.session.openHint}</div>}
            </div>
          </>
        ) : (
          <div className="form-group">
            {packages === null ? <div className="user-chip">{t.loading}</div>
              : packages.length === 0 ? <div className="user-chip">{t.session.noPackages}</div> : (
                <div className="package-list">
                  {packages.map(p => (
                    <div key={p.id} className={`quick-select-item ${packageId === p.id ? 'selected' : ''} ${p.availableNow ? '' : 'disabled'}`}
                      title={p.unavailableReason ?? ''} {...pressable(() => { if (p.availableNow) setPackageId(p.id); }, packageId === p.id)}
                      aria-disabled={!p.availableNow}>
                      <div className="quick-select-label">{p.name}</div>
                      <div className="quick-select-sub">
                        {cash(p.price)} · {p.availableNow && p.endsAtIfStartedNow
                          ? fmt(t.session.endsAt, { time: clockTime(p.endsAtIfStartedNow) })
                          : <>{t.packages.outsideHours}{p.windowStart ? ` (${p.windowStart}–${p.windowEnd})` : ''}</>}
                      </div>
                    </div>
                  ))}
                </div>
              )}
          </div>
        )}

        <PlayerPicker value={player} onChange={setPlayer} label={t.session.player} />

        {player && !free && (
          <div className="form-group">
            <label className="form-label" htmlFor="start-promo">{t.promo.codeLabel}</label>
            <input id="start-promo" className="form-input data" maxLength={32} placeholder={t.promo.codePlaceholder} value={promo}
              onChange={e => setPromo(e.target.value.toUpperCase())} />
            {promoCode && <div className="auth-sub">{t.promo.codeHint}</div>}
          </div>
        )}

        {prepaid && (
          <div className="form-group">
            <label className="form-label">{t.pay.method}</label>
            <MethodPicker value={method} onChange={setMethod} player={!!player} free={canGiveFree} />
            {player && method === 'balance' && (
              <label className="check-row"><input type="checkbox" checked={useBonus} onChange={e => setUseBonus(e.target.checked)} /> {t.pay.useBonus}</label>
            )}
            {!player && method !== 'free' && <div className="auth-sub">{t.pay.guestAtDesk}</div>}
            {free && (
              <>
                <div className="auth-sub">{t.pay.freeHint}</div>
                <input className="form-input" placeholder={t.pay.freeReason} aria-label={t.pay.freeReason} value={reason} onChange={e => setReason(e.target.value)} />
              </>
            )}
          </div>
        )}
        {debtBlocks && <div className="auth-error">{fmt(t.session.playerDebt, { amount: money(player?.debt) })}</div>}
        {overrunInfo && (
          <OverrunBox error={overrunInfo} sellLabel={t.overrun.sell} canOverride={canOverride}
            onSell={m => { setMode('tariff'); setDuration(m); setOverrun(false); }}
            override={overrun} setOverride={setOverrun} reason={overrunReason} setReason={setOverrunReason} />
        )}
        {error && !overrunError && !(held && !override && (error.code === 'pc_reserved' || error.code === 'pc_event')) && <div className="auth-error" role="alert">{error.text}</div>}
        <QuoteBox quote={quote} loading={loading} />

        <div className="modal-actions">
          <button className="btn" onClick={onClose}>{t.cancel}</button>
          {/* Never while a new quote loads: the box still shows the old price (audit v1.0.0, must fix 3) */}
          <button className="btn btn-primary" disabled={busy || loading || !ready || !quote || quote.insufficient || debtBlocks || (free && reason.trim().length < 3)
            || (held && !override) || (overrun && overrunReason.trim().length < 3)} onClick={start}>{t.session.start}</button>
        </div>
      </div>
    </div>
  );
}

/**
 * An extension that runs into a later reservation of the PC (409 session_into_reservation, UX review open 3): extend by
 * the minutes that are left, or a manager allows the requested minutes with a reason (audited by the server).
 */
export function ExtendConflictDialog({ sessionId, host, minutes, error, toast, canOverride, onClose, onDone }: {
  sessionId: string; host: string; minutes: number; error: ApiError; toast: ToastFn; canOverride: boolean; onClose: () => void; onDone: () => void;
}) {
  const [override, setOverride] = useState(false);
  const [reason, setReason] = useState('');
  const [busy, setBusy] = useState(false);
  const extend = async (by: number, allow: boolean) => {
    setBusy(true);
    const res = await postJson(`/api/sessions/${sessionId}/extend`, { minutes: by, overrideReservation: allow, overrideReason: allow ? reason : null });
    setBusy(false);
    if (!res.ok) { toast(`${t.common.errorPrefix}: ${await errorText(res)}`, 'error'); return; }
    toast(fmt(t.session.extended, { minutes: by }), 'success');
    onDone();
  };
  return (
    <div className="modal-overlay" onClick={onClose}>
      <div className="modal" role="dialog" aria-modal="true" onClick={e => e.stopPropagation()}>
        <div className="modal-title">{fmt(t.overrun.extendTitle, { host })}</div>
        <OverrunBox error={error} sellLabel={t.overrun.extendUpTo} canOverride={canOverride} onSell={m => extend(m, false)}
          override={override} setOverride={setOverride} reason={reason} setReason={setReason} />
        <div className="modal-actions">
          <button className="btn" onClick={onClose}>{t.cancel}</button>
          {override && <button className="btn btn-primary" disabled={busy || reason.trim().length < 3} onClick={() => extend(minutes, true)}>
            {t.overrun.confirmOverride} (+{minutes} {t.minutesShort})</button>}
        </div>
      </div>
    </div>
  );
}

/**
 * A resume whose moved end runs into a later reservation of the PC (409 session_into_reservation, server phase 23): the
 * session stays paused, or a manager allows the resume with a reason (audited by the server).
 */
export function ResumeConflictDialog({ sessionId, host, error, toast, canOverride, onClose, onDone }: {
  sessionId: string; host: string; error: ApiError; toast: ToastFn; canOverride: boolean; onClose: () => void; onDone: () => void;
}) {
  const [override, setOverride] = useState(false);
  const [reason, setReason] = useState('');
  const [busy, setBusy] = useState(false);
  const resume = async () => {
    setBusy(true);
    const res = await postJson(`/api/sessions/${sessionId}/resume`, { overrideReservation: true, overrideReason: reason });
    setBusy(false);
    if (!res.ok) { toast(`${t.common.errorPrefix}: ${await errorText(res)}`, 'error'); return; }
    toast(t.session.resumedToast, 'success');
    onDone();
  };
  return (
    <div className="modal-overlay" onClick={onClose}>
      <div className="modal" role="dialog" aria-modal="true" onClick={e => e.stopPropagation()}>
        <div className="modal-title">{fmt(t.overrun.resumeTitle, { host })}</div>
        <OverrunBox error={error} hint={t.overrun.resumeHint} canOverride={canOverride}
          override={override} setOverride={setOverride} reason={reason} setReason={setReason} />
        <div className="modal-actions">
          <button className="btn" onClick={onClose}>{t.cancel}</button>
          {override && <button className="btn btn-primary" disabled={busy || reason.trim().length < 3} onClick={resume}>{t.overrun.confirmResume}</button>}
        </div>
      </div>
    </div>
  );
}

/**
 * Move an active session to a free PC; shows the price difference before the move. A target PC that is held now
 * (pc_reserved, pc_event) or whose later reservation begins before the end of the session (session_into_reservation)
 * refuses the move; the owner or a manager overrides it, the second with a reason (audited by the server). The quote
 * then asks with the override, so the price shows before the move.
 */
export function TransferDialog({ session, devices, players, toast, onClose, onDone, canOverride = false }: {
  session: SessionLite; devices: DeviceLite[]; players: PlayerLite[]; toast: ToastFn; onClose: () => void; onDone: () => void;
  canOverride?: boolean;
}) {
  const from = devices.find(d => d.id === session.deviceId);
  const free = devices.filter(d => d.id !== session.deviceId && d.occupancyStatus === 'free' && (d.enrollment ?? 'approved') === 'approved');
  const [target, setTarget] = useState('');
  const [quote, setQuote] = useState<TransferQuote | null>(null);
  const [quoteError, setQuoteError] = useState<ApiError | null>(null);
  const player = players.find(p => p.id === session.userId) ?? null;
  const [method, setMethod] = useState<Method>(player ? 'balance' : 'cash');
  const [busy, setBusy] = useState(false);
  const [holdOverride, setHoldOverride] = useState(false);
  const [overrun, setOverrun] = useState(false);
  const [overrunReason, setOverrunReason] = useState('');
  const [holdInfo, setHoldInfo] = useState<ApiError | null>(null);
  const [overrunInfo, setOverrunInfo] = useState<ApiError | null>(null);
  const override = holdOverride || overrun;

  // Another target PC starts without an override
  const pick = (id: string) => {
    setTarget(id); setHoldOverride(false); setOverrun(false); setOverrunReason(''); setHoldInfo(null); setOverrunInfo(null);
  };

  useEffect(() => {
    if (!target) { setQuote(null); setQuoteError(null); return; }
    let live = true;
    setQuote(null); // a quote without (or with) the override must not enable the move with the other choice
    (async () => {
      const res = await api(`/api/sessions/${session.id}/transfer-quote?targetDeviceId=${target}${override ? '&overrideReservation=true' : ''}`);
      if (!live) return;
      if (res.ok) { setQuote(await res.json()); setQuoteError(null); }
      else { setQuote(null); setQuoteError(await apiError(res)); }
    })();
    return () => { live = false; };
  }, [session.id, target, override]);

  const holdError = quoteError?.code === 'pc_reserved' || quoteError?.code === 'pc_event' ? quoteError : null;
  const overrunError = isOverrun(quoteError) ? quoteError : null;
  // The boxes stay while a manager overrides (the quote then answers with a price)
  useEffect(() => {
    if (holdError) setHoldInfo(holdError);
    else if (!holdOverride && (quote || quoteError)) setHoldInfo(null);
    if (overrunError) setOverrunInfo(overrunError);
    else if (!overrun && (quote || quoteError)) setOverrunInfo(null);
  }, [holdError, overrunError, holdOverride, overrun, quote, quoteError]);

  const move = async () => {
    setBusy(true);
    const res = await postJson(`/api/sessions/${session.id}/transfer`, {
      targetDeviceId: target, paymentMethod: quote && quote.surcharge > 0 ? method : null,
      overrideReservation: override, overrideReason: overrun ? overrunReason : null,
    });
    setBusy(false);
    if (!res.ok) { toast(`${t.common.errorPrefix}: ${await errorText(res)}`, 'error'); return; }
    toast(fmt(t.transfer.done, { host: free.find(d => d.id === target)?.hostname ?? '' }), 'success');
    onDone();
  };

  const basis = quote && (quote.basis === 'tariff' ? fmt(t.transfer.basisTariff, { minutes: quote.remainingMinutes })
    : quote.basis === 'package' ? fmt(t.transfer.basisPackage, { minutes: quote.remainingMinutes, name: quote.targetPackageName ?? '' })
    : quote.basis === 'segments' ? fmt(t.transfer.basisSegments, { tariff: quote.targetTariffName ?? '' })
    : t.transfer.basisNone);

  return (
    <div className="modal-overlay" onClick={onClose}>
      <div className="modal" onClick={e => e.stopPropagation()}>
        <div className="modal-title">{fmt(t.transfer.title, { host: session.deviceHostname ?? '' })}</div>
        <div className="form-group">
          <label className="form-label" htmlFor="transfer-target">{t.transfer.target}</label>
          {free.length === 0 ? <div className="user-chip">{t.transfer.noFree}</div> : (
            <select id="transfer-target" className="form-select" value={target} onChange={e => pick(e.target.value)}>
              <option value="">—</option>
              {free.map(d => (
                <option key={d.id} value={d.id}>
                  {d.hostname} · {d.zoneName ?? t.none}{d.zoneId === from?.zoneId ? ` (${t.transfer.sameZone})` : ''}{d.status !== 'online' ? ` · ${t.devices.offlineShort}` : ''}
                </option>
              ))}
            </select>
          )}
        </div>
        {holdInfo && (
          <div className="resv-hold-box" role="alert">
            {holdInfo.code === 'pc_event' ? holdInfo.text : fmt(t.transfer.held, { name: holdInfo.args[0] ?? '', time: holdInfo.args[1] ?? '' })}
            {canOverride && <label className="check-row"><input type="checkbox" checked={holdOverride} onChange={e => setHoldOverride(e.target.checked)} /> {t.transfer.override}</label>}
          </div>
        )}
        {overrunInfo && (
          <OverrunBox error={overrunInfo} hint={t.overrun.transferHint} canOverride={canOverride}
            override={overrun} setOverride={setOverrun} reason={overrunReason} setReason={setOverrunReason} />
        )}
        {quoteError && !holdError && !overrunError && <div className="auth-error" role="alert">{quoteError.text}</div>}
        {quote && (
          <div className="cost-box">
            {quote.surcharge > 0 ? <><Icon name="price" /> <strong>{fmt(t.transfer.surcharge, { amount: money(quote.surcharge) })}</strong></> : <strong>{t.transfer.noSurcharge}</strong>}
            <div className="quote-slices"><span>{basis}</span><span>{t.transfer.noRefund}</span></div>
          </div>
        )}
        {quote && quote.surcharge > 0 && (
          <div className="form-group">
            <label className="form-label">{t.pay.method}</label>
            <MethodPicker value={method} onChange={setMethod} player={!!player} />
          </div>
        )}
        <div className="modal-actions">
          <button className="btn" onClick={onClose}>{t.cancel}</button>
          <button className="btn btn-primary" disabled={busy || !quote || (overrun && overrunReason.trim().length < 3)} onClick={move}>{t.transfer.confirm}</button>
        </div>
      </div>
    </div>
  );
}

/** End a session; for open-ended sessions choose how the rest is paid at the desk. */
export function EndSessionDialog({ session, players, toast, onClose, onDone }: {
  session: SessionLite; players: PlayerLite[]; toast: ToastFn; onClose: () => void; onDone: () => void;
}) {
  const player = players.find(p => p.id === session.userId) ?? null;
  const [method, setMethod] = useState<Method>(player ? 'balance' : 'cash');
  const [deskMethod, setDeskMethod] = useState<'cash' | 'card' | 'debt'>('cash');
  const [useBonus, setUseBonus] = useState(true);
  const [busy, setBusy] = useState(false);

  const end = async () => {
    setBusy(true);
    const res = await postJson(`/api/sessions/${session.id}/end`, session.isPrepaid ? {} : { paymentMethod: method, deskMethod, useBonus });
    setBusy(false);
    if (!res.ok) { toast(`${t.common.errorPrefix}: ${await errorText(res)}`, 'error'); return; }
    const ended = await res.json();
    if (ended.debtRecorded > 0) toast(fmt(t.session.endedDebt, { amount: money(ended.debtRecorded) }), 'info');
    else toast(ended.amountDue > 0 ? fmt(t.session.endedDue, { amount: money(ended.amountDue) }) : t.session.ended, ended.amountDue > 0 ? 'info' : 'success');
    onDone();
  };

  return (
    <div className="modal-overlay" onClick={onClose}>
      <div className="modal" onClick={e => e.stopPropagation()}>
        <div className="modal-title"><Icon name="stop" /> {fmt(t.session.endTitle, { host: session.deviceHostname ?? '' })}</div>
        {session.isPrepaid ? <div className="auth-sub">{t.session.endPrepaid}</div> : (
          <>
            <div className="cost-box"><Icon name="price" /> {fmt(t.session.endOpenCost, { amount: money(session.currentCost ?? 0) })}</div>
            <div className="form-group">
              <label className="form-label">{t.pay.method}</label>
              <MethodPicker value={method} onChange={setMethod} player={!!player} />
              {player && method === 'balance' && (
                <>
                  <div className="auth-sub">{t.session.endOpenPlayer} ({cash(player.balance)} + {money(player.bonusPoints)} {t.player.bonus.toLowerCase()})</div>
                  <label className="check-row"><input type="checkbox" checked={useBonus} onChange={e => setUseBonus(e.target.checked)} /> {t.pay.useBonus}</label>
                  <label className="form-label">{t.session.deskMethod}</label>
                  <div className="quick-select-grid" style={{ gridTemplateColumns: 'repeat(3, 1fr)' }}>
                    {(['cash', 'card', 'debt'] as const).map(m => (
                      <div key={m} className={`quick-select-item ${deskMethod === m ? 'selected' : ''}`} {...pressable(() => setDeskMethod(m), deskMethod === m)}>
                        <div className="quick-select-label">{methodLabel(m)}</div>
                      </div>
                    ))}
                  </div>
                  {deskMethod === 'debt' && <div className="auth-sub">{t.session.debtHint}</div>}
                </>
              )}
            </div>
          </>
        )}
        <div className="modal-actions">
          <button className="btn" onClick={onClose}>{t.cancel}</button>
          <button className="btn btn-danger" disabled={busy} onClick={end}>{t.session.end}</button>
        </div>
      </div>
    </div>
  );
}
