'use client';
import { useCallback, useEffect, useState } from 'react';
import { errorText, getJson, postJson } from './api';
import { cash, clubDateTime, fmt, money, t } from './i18n';

type ToastFn = (message: string, type?: 'success' | 'error' | 'info') => void;
export type PromoCode = {
  id: number; code: string; kind: 'percent' | 'bonus_money' | 'bonus_minutes'; value: number; validFrom: string | null; validTo: string | null;
  maxUses: number | null; usedCount: number; zoneId: string | null; zoneName: string | null; enabled: boolean; state: string; note: string | null;
};
type PromoUse = { id: number; username: string; sessionId: string | null; bonus: number; discount: number; createdUtc: string; actorUsername: string | null };
type Draft = { code: string; kind: PromoCode['kind']; value: number; validFrom: string; validTo: string; maxUses: string; zoneId: string; note: string };

const emptyDraft: Draft = { code: '', kind: 'percent', value: 10, validFrom: '', validTo: '', maxUses: '', zoneId: '', note: '' };
const stateBadge: Record<string, string> = { active: 'badge-green', disabled: 'badge-red', not_started: 'badge-blue', expired: 'badge-amber', used_up: 'badge-amber' };

/** What a code gives, as text: "−20% on PC time", "+50.00 ₴ bonus", "60 min as bonus". */
export const promoText = (p: { kind: string; value: number }) =>
  fmt(t.promo.describe[p.kind] ?? '{value}', { value: p.kind === 'bonus_money' ? money(p.value) : p.value });

/**
 * Promo codes (Tariffs tab, Owner and Manager): create a code, turn it on or off, see who used it. The server keeps
 * the use count and the one use per account; a code is never deleted.
 */
export function PromoCodesSection({ zones, toast }: { zones: { id: string; name: string }[]; toast: ToastFn }) {
  const [codes, setCodes] = useState<PromoCode[] | null>(null);
  const [draft, setDraft] = useState<Draft | null>(null);
  const [usesOf, setUsesOf] = useState<{ id: number; uses: PromoUse[] } | null>(null);
  const [busy, setBusy] = useState(false);
  const load = useCallback(async () => setCodes(await getJson<PromoCode[]>('/api/promo-codes')), []);
  useEffect(() => { load(); }, [load]);
  if (!codes) return null;

  const create = async () => {
    if (!draft || busy) return;
    setBusy(true);
    const res = await postJson('/api/promo-codes', {
      code: draft.code, kind: draft.kind, value: draft.value, validFrom: draft.validFrom || null, validTo: draft.validTo || null,
      maxUses: draft.maxUses ? Number(draft.maxUses) : null, zoneId: draft.zoneId || null, note: draft.note || null,
    }).finally(() => setBusy(false));
    if (!res.ok) { toast(`${t.common.errorPrefix}: ${await errorText(res)}`, 'error'); return; }
    toast(t.promo.created, 'success');
    setDraft(null);
    load();
  };

  const toggle = async (p: PromoCode) => {
    const res = await postJson(`/api/promo-codes/${p.id}`,
      { enabled: !p.enabled, validFrom: p.validFrom, validTo: p.validTo, maxUses: p.maxUses, zoneId: p.zoneId, note: p.note }, 'PUT');
    if (!res.ok) { toast(`${t.common.errorPrefix}: ${await errorText(res)}`, 'error'); return; }
    toast(t.promo.changed, 'success');
    load();
  };

  const showUses = async (p: PromoCode) => {
    if (usesOf?.id === p.id) { setUsesOf(null); return; }
    setUsesOf({ id: p.id, uses: (await getJson<PromoUse[]>(`/api/promo-codes/${p.id}/uses`)) ?? [] });
  };

  const edit = (patch: Partial<Draft>) => setDraft({ ...(draft ?? emptyDraft), ...patch });

  return (
    <div className="section-card">
      <div className="section-card-header">
        <span className="section-card-title">{t.promo.title}</span>
        {!draft && <button className="btn btn-sm" onClick={() => setDraft(emptyDraft)}>{t.promo.add}</button>}
      </div>
      <div className="auth-sub">{t.promo.hint}</div>
      {draft && (
        <div className="promo-form">
          <label className="rule-times">{t.promo.code}
            <input className="form-input data" maxLength={32} value={draft.code} placeholder="WELCOME50" onChange={e => edit({ code: e.target.value.toUpperCase() })} />
          </label>
          <label className="rule-times">{t.promo.kind}
            <select className="form-select" value={draft.kind} onChange={e => edit({ kind: e.target.value as Draft['kind'] })}>
              {(['percent', 'bonus_money', 'bonus_minutes'] as const).map(k => <option key={k} value={k}>{t.promo.kinds[k]}</option>)}
            </select>
          </label>
          <label className="rule-times">{t.promo.value}
            <input className="form-input" type="number" min={draft.kind === 'bonus_money' ? 0.01 : 1} step={draft.kind === 'bonus_money' ? 0.01 : 1}
              value={draft.value} onChange={e => edit({ value: Number(e.target.value) })} />
          </label>
          <label className="rule-times">{t.promo.from}
            <input className="form-input" type="date" value={draft.validFrom} onChange={e => edit({ validFrom: e.target.value })} />
          </label>
          <label className="rule-times">{t.promo.to}
            <input className="form-input" type="date" value={draft.validTo} onChange={e => edit({ validTo: e.target.value })} />
          </label>
          <label className="rule-times">{t.promo.maxUses}
            <input className="form-input" type="number" min={1} placeholder={t.promo.unlimited} value={draft.maxUses} onChange={e => edit({ maxUses: e.target.value })} />
          </label>
          <label className="rule-times">{t.promo.zone}
            <select className="form-select" value={draft.zoneId} onChange={e => edit({ zoneId: e.target.value })}>
              <option value="">{t.promo.anyZone}</option>
              {zones.map(z => <option key={z.id} value={z.id}>{z.name}</option>)}
            </select>
          </label>
          <label className="rule-times">{t.promo.note}
            <input className="form-input" maxLength={200} value={draft.note} onChange={e => edit({ note: e.target.value })} />
          </label>
          <div className="modal-actions">
            <button className="btn btn-sm" onClick={() => setDraft(null)}>{t.cancel}</button>
            <button className="btn btn-primary btn-sm" disabled={busy || draft.code.trim().length < 3} onClick={create}>{t.promo.create}</button>
          </div>
        </div>
      )}
      {codes.length === 0 ? <div className="user-chip">{t.promo.noCodes}</div> : (
        <div className="table-wrapper" style={{ marginTop: 8 }}>
          <table className="data-table">
            <thead><tr><th>{t.promo.code}</th><th>{t.promo.kind}</th><th>{t.promo.from} – {t.promo.to}</th><th>{t.promo.uses}</th><th>{t.promo.zone}</th><th>{t.promo.state}</th><th /></tr></thead>
            <tbody>
              {codes.map(p => (
                <tr key={p.id}>
                  <td><span className="data">{p.code}</span>{p.note && <div className="form-hint">{p.note}</div>}</td>
                  <td>{promoText(p)}</td>
                  <td>{!p.validFrom && !p.validTo ? t.promo.anyDate : `${p.validFrom ?? '…'} – ${p.validTo ?? '…'}`}</td>
                  <td>{p.usedCount}{p.maxUses ? ` / ${p.maxUses}` : ''}</td>
                  <td>{p.zoneName ?? t.promo.anyZone}</td>
                  <td><span className={`badge ${stateBadge[p.state] ?? ''}`}>{t.promo.states[p.state] ?? p.state}</span></td>
                  <td className="promo-actions">
                    <button className="btn btn-sm" onClick={() => toggle(p)}>{p.enabled ? t.promo.turnOff : t.promo.turnOn}</button>
                    <button className="btn btn-sm" disabled={p.usedCount === 0} onClick={() => showUses(p)}>{usesOf?.id === p.id ? t.promo.hideUses : t.promo.showUses}</button>
                  </td>
                </tr>
              ))}
            </tbody>
          </table>
        </div>
      )}
      {usesOf && (
        <div className="table-wrapper" style={{ marginTop: 8 }}>
          {usesOf.uses.length === 0 ? <div className="user-chip">{t.promo.noUses}</div> : (
            <table className="data-table">
              <thead><tr><th>{t.time}</th><th>{t.promo.player}</th><th>{t.promo.value}</th><th>{t.promo.by}</th></tr></thead>
              <tbody>
                {usesOf.uses.map(u => (
                  <tr key={u.id}>
                    <td>{clubDateTime(u.createdUtc)}</td>
                    <td className="data">@{u.username}</td>
                    <td>{u.bonus > 0 ? `+${cash(u.bonus)}` : u.discount > 0 ? `−${cash(u.discount)}` : '—'}</td>
                    <td>{u.actorUsername ?? '—'}</td>
                  </tr>
                ))}
              </tbody>
            </table>
          )}
        </div>
      )}
    </div>
  );
}
