// Types of the billing API (tariffs with rules, packages, ledger, transfer) used by the admin UI.

export type TariffRule = { name: string; days: number[]; start: string; end: string; pricePerHour: number; happyHour?: boolean };
/** The happy hour of a tariff now (active) or the next one within 24 hours. */
export type HappyHour = {
  active: boolean; name: string; start: string; end: string; pricePerHour: number; normalPricePerHour: number; fromUtc: string; untilUtc: string;
};
export type Tariff = {
  id: string; name: string; pricePerHour: number; isDefault: boolean; zoneId: string | null; zoneName: string | null;
  billingStepMinutes: number; minimumCharge: number; rules: TariffRule[]; priceNow: number; ruleNow: string | null;
  happyHour?: HappyHour | null;
};
export type Package = {
  id: string; name: string; zoneId: string | null; zoneName: string | null; price: number; durationMinutes: number | null;
  windowStart: string | null; windowEnd: string | null; days: number[]; isActive: boolean; sortOrder: number;
  availableNow: boolean; endsAtIfStartedNow: string | null; minutesIfStartedNow: number | null;
  unavailableCode: string | null; unavailableReason: string | null;
};
export type BonusTier = { minAmount: number; percent: number };
export type BillingSettings = { timeZone: string; clubTimeNow: string; currency: string; bonusTopUpRules: BonusTier[] };
export type QuoteSlice = { startUtc: string; endUtc: string; pricePerHour: number; ruleName: string | null; minutes: number; amount: number; happyHour?: boolean };
export type Quote = { tariffId: string; tariffName: string; total: number; minutes: number; minimumApplied: boolean; slices: QuoteSlice[] };
export type TransferQuote = {
  sessionId: string; targetDeviceId: string; targetHostname: string; targetZoneId: string | null;
  targetTariffId: string | null; targetTariffName: string | null; targetPackageId: string | null; targetPackageName: string | null;
  surcharge: number; remainingMinutes: number; basis: 'none' | 'tariff' | 'package' | 'segments';
};
/** The price of a start or a check-in before it (POST /api/sessions/quote, /api/reservations/{id}/check-in-quote). */
export type StartQuote = {
  deviceId: string; hostname: string; kind: 'minutes' | 'package' | 'open' | 'balance' | 'event';
  tariffId: string | null; tariffName: string | null; packageId: string | null; packageName: string | null;
  minutes: number | null; endUtc: string | null; pricePerHourNow: number | null;
  listPrice: number; discount: number; discountPercent: number; discountKind: 'tier' | 'promo' | null; discountName: string | null;
  promoCode: string | null; promoBonus: number; happyHourAmount: number | null; price: number; paymentMethod: string | null; free: boolean;
  fromBonus: number; fromBalance: number; atDesk: number; insufficient: boolean; deposit: number;
  balanceBefore: number | null; bonusBefore: number | null; balanceAfter: number | null; bonusAfter: number | null;
  slices: QuoteSlice[];
};
/** An error answer of the API: the code and its arguments (session_into_reservation: name, start, latest end, minutes, id). */
export type ApiError = { code: string | null; args: string[]; text: string };
/** A later reservation or event of the PC refuses the session (same arguments; a manager overrides both with a reason). */
export const isOverrun = (e: ApiError | null | undefined): boolean =>
  e?.code === 'session_into_reservation' || e?.code === 'session_into_event';

export type LedgerEntry = {
  id: number; createdUtc: string; userId: string | null; type: string; method: string; amount: number;
  balanceDelta: number; bonusDelta: number; deskAmount: number; balanceAfter: number | null; bonusAfter: number | null;
  sessionId: string | null; packageId: string | null; deviceId: string | null; description: string | null; reason: string | null;
  actorUsername: string | null; shiftId?: number | null; saleId?: number | null; debtDelta?: number; debtAfter?: number | null;
  messageKey?: string | null; messageArgs?: string | null;
};
export type LedgerCheck = {
  balance: number; ledgerBalance: number; bonus: number; ledgerBonus: number; ok: boolean; brokenRowId: number | null; debt?: number; ledgerDebt?: number;
};

/** Cashback of a top-up by the tiers (same rule as the server: highest reached tier). */
export function cashbackFor(tiers: BonusTier[], amount: number): number {
  const tier = tiers.filter(x => x.percent > 0 && amount >= x.minAmount).sort((a, b) => b.minAmount - a.minAmount)[0];
  return tier && amount > 0 ? Math.round(amount * tier.percent) / 100 : 0;
}

// Tariff rules, packages and happy hours are set in club time: show their times in the club time zone
// (a browser in another zone showed "Happy hour 14-16 from 12:00")
export { clubClock as clockTime } from './i18n';
