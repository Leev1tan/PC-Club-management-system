'use client';
import { pressable } from './pressable';
import { useCallback, useEffect, useState } from 'react';
import { Permissions, errorText, getJson, postJson } from './api';
import { BillingSettings, LedgerCheck, LedgerEntry, cashbackFor } from './billing';
import { dateTime, fmt, ledgerTypeLabel, methodLabel, money, t } from './i18n';
import { PlayerTier } from './loyalty';

type ToastFn = (message: string, type?: 'success' | 'error' | 'info') => void;
type Player = { id: string; username: string; displayName: string; balance: number; bonusPoints: number; createdUtc: string; debt?: number };
type Form = 'topup' | 'refund' | 'adjust' | 'debt' | 'writeoff' | null;

const fmtDateTime = (iso: string) => dateTime(iso);

const signed = (n: number) => (n > 0 ? `+${money(n)}` : money(n));

/**
 * Player card: real balance, bonus balance, debt, ledger history (append-only), top-up and debt
 * payment (front desk), refund, corrections and debt write-off (Owner, Manager). The server checks every role again.
 */
export function PlayerCard({ player, can, toast, initialForm, onClose, onChanged }: {
  player: Player; can: Permissions; toast: ToastFn; initialForm?: Form; onClose: () => void; onChanged: () => void;
}) {
  const [me, setMe] = useState<Player>(player);
  const [rows, setRows] = useState<LedgerEntry[]>([]);
  const [more, setMore] = useState(false);
  const [check, setCheck] = useState<LedgerCheck | null>(null);
  const [form, setForm] = useState<Form>(initialForm ?? null);
  const [settings, setSettings] = useState<BillingSettings | null>(null);

  const load = useCallback(async () => {
    const [u, page, c] = await Promise.all([
      getJson<Player>(`/api/users/${player.id}`),
      getJson<LedgerEntry[]>(`/api/users/${player.id}/ledger?take=50`),
      getJson<LedgerCheck>(`/api/users/${player.id}/ledger/check`),
    ]);
    if (u) setMe(u);
    setRows(page ?? []);
    setMore((page?.length ?? 0) === 50);
    setCheck(c);
  }, [player.id]);

  useEffect(() => { load(); getJson<BillingSettings>('/api/billing/settings').then(setSettings); }, [load]);

  const loadMore = async () => {
    const last = rows[rows.length - 1];
    const page = await getJson<LedgerEntry[]>(`/api/users/${player.id}/ledger?take=50&beforeId=${last?.id ?? ''}`) ?? [];
    setRows([...rows, ...page]);
    setMore(page.length === 50);
  };

  const done = (message: string) => {
    toast(message, 'success');
    setForm(null);
    load();
    onChanged();
  };

  return (
    <div className="modal-overlay" onClick={onClose}>
      <div className="modal modal-wide" onClick={e => e.stopPropagation()}>
        <div className="modal-title">{fmt(t.player.cardTitle, { username: me.username })} · <span className="data">{me.displayName}</span></div>

        <div className="stats-grid" style={{ marginBottom: 12 }}>
          <div className="stat-card">
            <div className="stat-card-label">{t.player.balance}</div>
            <div className="stat-card-value" style={{ color: 'var(--ok)' }}>{money(me.balance)} {t.currency}</div>
          </div>
          <div className="stat-card">
            <div className="stat-card-label">{t.player.bonus}</div>
            <div className="stat-card-value" style={{ color: 'var(--warn)' }}>{money(me.bonusPoints)} {t.currency}</div>
            <div className="stat-card-sub">{t.player.bonusHint}</div>
          </div>
          <PlayerTier playerId={me.id} refresh={rows.length + (rows[0]?.id ?? 0)} />
          {(me.debt ?? 0) > 0 && (
            <div className="stat-card debt-card">
              <div className="stat-card-label">{t.player.debt}</div>
              <div className="stat-card-value" style={{ color: 'var(--danger)' }}>{money(me.debt)} {t.currency}</div>
              <div className="stat-card-sub">{t.player.debtHint}</div>
            </div>
          )}
        </div>
        {check && (
          <div className={check.ok ? 'user-chip' : 'auth-error'} style={{ marginBottom: 10 }}>
            {check.ok ? t.player.reconciled : `${t.player.notReconciled} (${money(check.ledgerBalance)} / ${money(check.ledgerBonus)})`}
          </div>
        )}

        <div style={{ display: 'flex', gap: 6, flexWrap: 'wrap', marginBottom: 12 }}>
          {can.frontDesk && <button className="btn btn-success btn-sm" onClick={() => setForm('topup')}>{t.player.topUp}</button>}
          {can.management && <button className="btn btn-sm" onClick={() => setForm('refund')}>{t.player.refund}</button>}
          {can.management && <button className="btn btn-sm" onClick={() => setForm('adjust')}>{t.player.adjust}</button>}
          {can.frontDesk && (me.debt ?? 0) > 0 && <button className="btn btn-danger btn-sm" onClick={() => setForm('debt')}>{t.player.payDebt}</button>}
          {can.management && (me.debt ?? 0) > 0 && <button className="btn btn-sm" onClick={() => setForm('writeoff')}>{t.player.writeOff}</button>}
          {!can.management && <span className="user-chip">{t.player.managerOnly}</span>}
        </div>

        {form === 'topup' && <TopUpForm player={me} settings={settings} toast={toast} onCancel={() => setForm(null)} onDone={done} />}
        {form === 'refund' && <RefundForm player={me} toast={toast} onCancel={() => setForm(null)} onDone={done} />}
        {form === 'adjust' && <AdjustForm player={me} toast={toast} onCancel={() => setForm(null)} onDone={done} />}
        {(form === 'debt' || form === 'writeoff') && <DebtForm player={me} writeOff={form === 'writeoff'} toast={toast} onCancel={() => setForm(null)} onDone={done} />}

        <div className="form-label" style={{ marginTop: 8 }}>{t.player.history}</div>
        <div className="table-wrapper ledger-table">
          <table className="data-table">
            <thead><tr>
              <th>{t.player.col.time}</th><th>{t.player.col.type}</th><th>{t.player.col.amount}</th><th>{t.player.col.balance}</th>
              <th>{t.player.col.bonus}</th><th>{t.player.col.method}</th><th>{t.player.col.description}</th><th>{t.player.col.who}</th>
            </tr></thead>
            <tbody>
              {rows.length === 0 ? (
                <tr><td colSpan={8} style={{ textAlign: 'center', padding: 20, color: 'var(--text-muted)' }}>{t.player.noHistory}</td></tr>
              ) : rows.map(r => (
                <tr key={r.id}>
                  <td style={{ whiteSpace: 'nowrap' }}>{fmtDateTime(r.createdUtc)}</td>
                  <td><span className={`badge ${r.balanceDelta + r.bonusDelta < 0 || r.deskAmount < 0 ? 'badge-red' : r.type === 'bonus_accrual' ? 'badge-amber' : 'badge-blue'}`}>{ledgerTypeLabel(r.type)}</span></td>
                  <td style={{ whiteSpace: 'nowrap' }}>
                    {r.balanceDelta !== 0 && <div className={r.balanceDelta > 0 ? 'money-plus' : 'money-minus'}>{signed(r.balanceDelta)} {t.currency}</div>}
                    {r.bonusDelta !== 0 && <div className={r.bonusDelta > 0 ? 'money-plus' : 'money-minus'}>{signed(r.bonusDelta)} {t.player.bonus.toLowerCase()}</div>}
                    {(r.debtDelta ?? 0) !== 0 && <div className={(r.debtDelta ?? 0) > 0 ? 'money-minus' : 'money-plus'}>{signed(r.debtDelta ?? 0)} {t.player.debtShort}</div>}
                    {r.balanceDelta === 0 && r.bonusDelta === 0 && !r.debtDelta && <div>{money(r.amount)} {t.currency}</div>}
                  </td>
                  <td>{r.balanceAfter !== null ? money(r.balanceAfter) : t.none}</td>
                  <td>{r.bonusAfter !== null ? money(r.bonusAfter) : t.none}</td>
                  <td>{methodLabel(r.method === 'none' ? null : r.method)}</td>
                  <td>{r.description}{r.reason && r.description?.includes(r.reason) !== true && <div className="audit-details">{r.reason}</div>}</td>
                  <td className="user-chip">{r.actorUsername ?? t.none}</td>
                </tr>
              ))}
            </tbody>
          </table>
        </div>
        {more && <div style={{ textAlign: 'center', marginTop: 8 }}><button className="btn btn-sm" onClick={loadMore}>{t.more}</button></div>}

        <div className="modal-actions">
          <button className="btn" onClick={onClose}>{t.close}</button>
        </div>
      </div>
    </div>
  );
}

function TopUpForm({ player, settings, toast, onCancel, onDone }: {
  player: Player; settings: BillingSettings | null; toast: ToastFn; onCancel: () => void; onDone: (message: string) => void;
}) {
  const [amount, setAmount] = useState('100');
  const [method, setMethod] = useState<'cash' | 'card'>('cash');
  const [busy, setBusy] = useState(false);
  const value = parseFloat(amount.replace(',', '.')) || 0;
  const bonus = cashbackFor(settings?.bonusTopUpRules ?? [], value);

  const submit = async () => {
    setBusy(true);
    const res = await postJson(`/api/users/${player.id}/topup`, { amount: value, method });
    setBusy(false);
    if (!res.ok) { toast(`${t.common.errorPrefix}: ${await errorText(res)}`, 'error'); return; }
    onDone(fmt(t.player.topUpDone, { amount: money(value) }) + (bonus > 0 ? fmt(t.player.bonusAdded, { bonus: money(bonus) }) : ''));
  };

  return (
    <div className="section-card">
      <div className="section-card-title" style={{ marginBottom: 8 }}>{t.player.topUpTitle}</div>
      <div className="quick-select-grid" style={{ gridTemplateColumns: 'repeat(5, 1fr)' }}>
        {[50, 100, 200, 500, 1000].map(p => (
          <div key={p} className={`quick-select-item ${amount === String(p) ? 'selected' : ''}`} {...pressable(() => setAmount(String(p)), amount === String(p))}>
            <div className="quick-select-label">{p} {t.currency}</div>
            {cashbackFor(settings?.bonusTopUpRules ?? [], p) > 0 && <div className="quick-select-sub">+{money(cashbackFor(settings?.bonusTopUpRules ?? [], p))}</div>}
          </div>
        ))}
      </div>
      <div className="form-grid">
        <input className="form-input" type="number" min="1" value={amount} onChange={e => setAmount(e.target.value)} />
        <div className="quick-select-grid" style={{ gridTemplateColumns: 'repeat(2, 1fr)', marginBottom: 0 }}>
          {(['cash', 'card'] as const).map(m => (
            <div key={m} className={`quick-select-item ${method === m ? 'selected' : ''}`} {...pressable(() => setMethod(m), method === m)}>
              <div className="quick-select-label">{methodLabel(m)}</div>
            </div>
          ))}
        </div>
      </div>
      {bonus > 0 && <div className="auth-sub" style={{ color: 'var(--warn)' }}>{fmt(t.bonus.preview, { bonus: money(bonus) })}</div>}
      <div className="modal-actions">
        <button className="btn btn-sm" onClick={onCancel}>{t.cancel}</button>
        <button className="btn btn-success btn-sm" disabled={busy || value <= 0} onClick={submit}>{t.player.topUp} {money(value)} {t.currency}</button>
      </div>
    </div>
  );
}

function RefundForm({ player, toast, onCancel, onDone }: { player: Player; toast: ToastFn; onCancel: () => void; onDone: (message: string) => void }) {
  const [amount, setAmount] = useState('');
  const [method, setMethod] = useState<'cash' | 'card'>('cash');
  const [reason, setReason] = useState('');
  const [busy, setBusy] = useState(false);
  const value = parseFloat(amount.replace(',', '.')) || 0;

  const submit = async () => {
    setBusy(true);
    const res = await postJson(`/api/users/${player.id}/refund`, { amount: value, method, reason });
    setBusy(false);
    if (!res.ok) { toast(`${t.common.errorPrefix}: ${await errorText(res)}`, 'error'); return; }
    onDone(fmt(t.player.refundDone, { amount: money(value) }));
  };

  return (
    <div className="section-card">
      <div className="section-card-title" style={{ marginBottom: 8 }}>{t.player.refundTitle}</div>
      <div className="auth-sub">{t.player.refundHint}</div>
      <div className="form-grid">
        <input className="form-input" type="number" min="1" max={player.balance} placeholder={`${t.player.amount} (≤ ${money(player.balance)})`} value={amount} onChange={e => setAmount(e.target.value)} />
        <div className="quick-select-grid" style={{ gridTemplateColumns: 'repeat(2, 1fr)', marginBottom: 0 }}>
          {(['cash', 'card'] as const).map(m => (
            <div key={m} className={`quick-select-item ${method === m ? 'selected' : ''}`} {...pressable(() => setMethod(m), method === m)}>
              <div className="quick-select-label">{methodLabel(m)}</div>
            </div>
          ))}
        </div>
      </div>
      <input className="form-input" placeholder={t.player.reason} value={reason} onChange={e => setReason(e.target.value)} style={{ marginTop: 8 }} />
      <div className="modal-actions">
        <button className="btn btn-sm" onClick={onCancel}>{t.cancel}</button>
        <button className="btn btn-danger btn-sm" disabled={busy || value <= 0 || value > player.balance || reason.trim().length < 3} onClick={submit}>{t.player.refund}</button>
      </div>
    </div>
  );
}

function AdjustForm({ player, toast, onCancel, onDone }: { player: Player; toast: ToastFn; onCancel: () => void; onDone: (message: string) => void }) {
  const [target, setTarget] = useState<'balance' | 'bonus'>('balance');
  const [amount, setAmount] = useState('');
  const [reason, setReason] = useState('');
  const [busy, setBusy] = useState(false);
  const value = parseFloat(amount.replace(',', '.')) || 0;

  const submit = async () => {
    setBusy(true);
    const res = await postJson(`/api/users/${player.id}/adjust`, { amount: value, reason, target });
    setBusy(false);
    if (!res.ok) { toast(`${t.common.errorPrefix}: ${await errorText(res)}`, 'error'); return; }
    onDone(t.player.adjustDone);
  };

  return (
    <div className="section-card">
      <div className="section-card-title" style={{ marginBottom: 8 }}>{t.player.adjustTitle}</div>
      <div className="auth-sub">{t.player.adjustHint}</div>
      <div className="form-grid">
        <div className="quick-select-grid" style={{ gridTemplateColumns: 'repeat(2, 1fr)', marginBottom: 0 }}>
          {(['balance', 'bonus'] as const).map(x => (
            <div key={x} className={`quick-select-item ${target === x ? 'selected' : ''}`} {...pressable(() => setTarget(x), target === x)}>
              <div className="quick-select-label">{x === 'balance' ? t.player.targetBalance : t.player.targetBonus}</div>
            </div>
          ))}
        </div>
        <input className="form-input" type="number" placeholder={`${t.player.amount}: -50 / 100`} value={amount} onChange={e => setAmount(e.target.value)} />
      </div>
      <input className="form-input" placeholder={t.player.reason} value={reason} onChange={e => setReason(e.target.value)} style={{ marginTop: 8 }} />
      <div className="modal-actions">
        <button className="btn btn-sm" onClick={onCancel}>{t.cancel}</button>
        <button className="btn btn-primary btn-sm" disabled={busy || value === 0 || reason.trim().length < 3} onClick={submit}>{t.save}</button>
      </div>
    </div>
  );
}

/** Pay off the debt (front desk: cash, card or the balance) or write it off (Owner, Manager, with a reason). */
function DebtForm({ player, writeOff, toast, onCancel, onDone }: {
  player: Player; writeOff: boolean; toast: ToastFn; onCancel: () => void; onDone: (message: string) => void;
}) {
  const [amount, setAmount] = useState(money(player.debt ?? 0));
  const [method, setMethod] = useState<'cash' | 'card' | 'balance'>('cash');
  const [reason, setReason] = useState('');
  const [busy, setBusy] = useState(false);
  const value = parseFloat(amount.replace(',', '.')) || 0;

  const submit = async () => {
    setBusy(true);
    const res = writeOff
      ? await postJson(`/api/users/${player.id}/debt/writeoff`, { amount: value, reason })
      : await postJson(`/api/users/${player.id}/debt/pay`, { amount: value, method });
    setBusy(false);
    if (!res.ok) { toast(`${await errorText(res)}`, 'error'); return; }
    onDone(fmt(writeOff ? t.player.writeOffDone : t.player.payDebtDone, { amount: money(value) }));
  };

  return (
    <div className="section-card">
      <div className="section-card-title" style={{ marginBottom: 8 }}>{writeOff ? t.player.writeOffTitle : t.player.payDebtTitle}</div>
      <div className="auth-sub">{writeOff ? t.player.writeOffHint : t.player.payDebtHint}</div>
      <div className="form-grid">
        <input className="form-input" type="number" min="0.01" max={player.debt} step="0.01" value={amount} onChange={e => setAmount(e.target.value)} />
        {!writeOff && (
          <div className="quick-select-grid" style={{ gridTemplateColumns: 'repeat(3, 1fr)', marginBottom: 0 }}>
            {(['cash', 'card', 'balance'] as const).map(m => (
              <div key={m} className={`quick-select-item ${method === m ? 'selected' : ''}`} {...pressable(() => setMethod(m), method === m)}>
                <div className="quick-select-label">{methodLabel(m)}</div>
              </div>
            ))}
          </div>
        )}
      </div>
      {writeOff && <input className="form-input" placeholder={t.player.reason} value={reason} onChange={e => setReason(e.target.value)} style={{ marginTop: 8 }} />}
      <div className="modal-actions">
        <button className="btn btn-sm" onClick={onCancel}>{t.cancel}</button>
        <button className={`btn btn-sm ${writeOff ? '' : 'btn-success'}`} disabled={busy || value <= 0 || value > (player.debt ?? 0) || (writeOff && reason.trim().length < 3)}
          onClick={submit}>{writeOff ? t.player.writeOff : t.player.payDebt}</button>
      </div>
    </div>
  );
}
