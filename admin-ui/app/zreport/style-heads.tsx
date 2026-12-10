'use client';
// The Z-report parts of the new styles (styles phase 1), where the mockups define them:
// A (plan): the cash as a dimension chain from the float to the counted sum, and the variance in a red revision cloud;
// B (board): the four key figures in split-flap tiles; C (notebook): the grand total with a double rule (the sheet,
// the margin line and the column rules are in halls/halls.css). The same numbers as the report below them.
import { cash, fmt, money, t } from '../i18n';
import type { ZReport } from '../pos';
import { signedMoney } from '../pos';
import { Flaps, RevisionCloud } from '../halls/parts';

const varianceWord = (v: number | null) => v == null ? t.styles.z.notCounted : v === 0 ? t.styles.z.exact : v < 0 ? t.styles.z.short : t.styles.z.over;

function Variance({ z, cloud }: { z: ZReport; cloud: boolean }) {
  const v = z.cash.variance;
  return (
    <div className={`z-variance ${v ? 'off' : ''}`}>
      <span>{t.styles.z.variance}</span>
      <b>{v == null ? t.none : `${signedMoney(v)} ${t.currency}`}</b>
      <span>{varianceWord(v)}</span>
      {cloud && v !== 0 && v != null && <RevisionCloud radius={9} />}
    </div>
  );
}

/** A: the cash of the drawer as a dimension chain (float, in, out; expected; counted) and the variance in a cloud. */
export function PlanZHead({ z }: { z: ZReport }) {
  const c = z.cash;
  const opening = c.opening ?? 0;
  const extent = Math.max(1, opening + c.in, c.counted ?? 0);
  const w = (n: number) => `${Math.max(0, (n / extent) * 100)}%`;
  const expected = c.expected ?? opening + c.in - c.out;
  return (
    <section className="z-plan-head">
      <div className="z-chain">
        <h2>{t.styles.z.chain}</h2>
        <div className="z-chain-dims">
          <span style={{ width: w(opening) }}>{t.styles.z.float} {money(opening)}</span>
          <span style={{ width: w(c.in) }} className="right">{t.styles.z.in} +{money(c.in)}</span>
        </div>
        <div className="z-chain-bar">
          <i className="float" style={{ width: w(opening) }} />
          <i className="in" style={{ width: w(c.in - c.out) }} />
          <i className="out" style={{ width: w(c.out) }} />
          <span className="z-chain-out">{t.styles.z.out} −{money(c.out)}</span>
        </div>
        <div className="z-chain-dim"><span style={{ width: w(expected) }}>{t.styles.z.expected} {cash(expected)}</span></div>
        {c.counted != null && <div className="z-chain-counted"><i style={{ width: w(c.counted) }} /><span>{t.styles.z.counted} {cash(c.counted)}</span></div>}
      </div>
      <Variance z={z} cloud />
    </section>
  );
}

/** B: the four key figures of the shift in flap tiles. */
export function BoardZHead({ z }: { z: ZReport }) {
  const cards = [
    { label: `${t.styles.z.revenue}, ${t.currency}`, note: t.styles.z.noTopUps, value: money(z.time.total + z.bar.net) },
    { label: t.styles.z.cashCounted, note: z.cash.expected != null ? fmt(t.styles.z.expectedShort, { amount: money(z.cash.expected) }) : '', value: z.cash.counted != null ? money(z.cash.counted) : '—' },
    { label: t.styles.z.variance, note: varianceWord(z.cash.variance), value: z.cash.variance != null ? signedMoney(z.cash.variance) : '—', bad: !!z.cash.variance },
    { label: t.styles.z.cardNet, note: t.styles.z.noRefunds, value: money(z.card.net) },
  ];
  return (
    <section className="z-board-head">
      {cards.map(c => (
        <div key={c.label} className={`z-flap-card ${c.bad ? 'bad' : ''}`}>
          <div className="z-flap-top"><span>{c.label}</span><span>{c.note}</span></div>
          <Flaps text={c.value} className={`big ${c.bad ? 'soon' : ''}`} />
        </div>
      ))}
    </section>
  );
}

/** A and C: the grand total of the revenue (time and bar), under a single rule and over a double rule. */
export function GrandTotal({ z }: { z: ZReport }) {
  return (
    <div className="z-grand"><span>{t.styles.z.grandTotal}</span><b>{cash(z.time.total + z.bar.net)}</b></div>
  );
}

export { Variance };
