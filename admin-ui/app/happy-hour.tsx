'use client';
import { clockTime, type HappyHour, type Tariff } from './billing';
import { fmt, money, t } from './i18n';

/** The tariff of a zone: its default tariff, else its first by name, else the club default (like the server). */
function zoneTariff(tariffs: Tariff[], zoneId: string): Tariff | undefined {
  const own = tariffs.filter(x => x.zoneId === zoneId).sort((a, b) => Number(b.isDefault) - Number(a.isDefault) || a.name.localeCompare(b.name));
  return own[0] ?? tariffs.find(x => x.isDefault && !x.zoneId) ?? tariffs.find(x => x.isDefault);
}

/** "Happy hour until 16:00 · 30 ₴/h (then 45)" or "Happy hour from 14:00 · 30 ₴/h". */
export function happyHourText(h: HappyHour): string {
  return fmt(h.active ? t.happy.now : t.happy.next, {
    name: h.name, until: clockTime(h.untilUtc), from: clockTime(h.fromUtc), price: money(h.pricePerHour), normal: money(h.normalPricePerHour),
  });
}

/**
 * The happy hours of the zones on the PC map (spec area 2): the zone tariff runs one now or starts one within a day.
 * The tariffs come with the 5-second refresh, so a happy hour appears and ends on its own.
 */
export function HappyHourStrip({ zones, tariffs }: { zones: { id: string; name: string; color: string }[]; tariffs: Tariff[] }) {
  const items = zones.map(z => ({ zone: z, happy: zoneTariff(tariffs, z.id)?.happyHour ?? null }))
    .filter((x): x is { zone: typeof x.zone; happy: HappyHour } => !!x.happy);
  if (items.length === 0) return null;
  return (
    <div className="happy-strip" role="status">
      {items.map(({ zone, happy }) => (
        <span key={zone.id} className={`happy-chip ${happy.active ? 'active' : ''}`}>
          <span className="zone-dot" style={{ background: zone.color }} />
          <strong>{zone.name}</strong> {happyHourText(happy)}
        </span>
      ))}
    </div>
  );
}
