namespace Cms.Server.Auth;

/// <summary>
/// The message keys of the ledger descriptions (the admin UI and the player page translate them, admin-ui/app/i18n.ts
/// msg). Keys start with "l."; the parts that a row may add start with "l.p.". Every key here needs a text in both
/// languages of the UI (MessageKeyTests checks it).
/// </summary>
public static class LedgerMessages
{
    public static readonly string[] Keys =
    {
        "l.session", "l.package", "l.event_session", "l.p.discount_tier", "l.p.discount_promo", "l.p.discount",
        "l.session_end", "l.session_end_desk", "l.session_end_debt", "l.extend", "l.transfer",
        "l.promo_percent", "l.promo_minutes", "l.promo_money", "l.p.on_host", "l.p.minus",
        "l.topup", "l.cashback", "l.tier_bonus", "l.refund", "l.cashback_reversal", "l.adjust_balance", "l.adjust_bonus",
        "l.debt_pay", "l.debt_writeoff",
        "l.deposit_hold_pc", "l.deposit_hold_zone", "l.deposit_returned_cancel", "l.deposit_applied", "l.deposit_kept", "l.deposit_returned_noshow",
        "l.bar_sale", "l.bar", "l.bar_refund", "l.p.of_shift", "l.order_hold", "l.order_delivered", "l.order_cancelled",
        "l.event_fee_hold", "l.event_fee_withdrawn", "l.event_fee_cancelled", "l.event_fee_kept", "l.cash_payout",
    };

    /// <summary>The discount part of a start: the tier (its name) or a promo code (discountName = "промокод CODE" or the tier name).</summary>
    private static TextMessage Discount(TextMessage m, string? discountName, decimal percent, decimal discount)
    {
        if (discount <= 0) return m;
        var promo = discountName?.StartsWith("промокод ", StringComparison.Ordinal) == true;
        return m.Plus(promo ? "l.p.discount_promo" : "l.p.discount_tier")
            .With(new { tier = promo ? null : discountName, code = promo ? discountName!["промокод ".Length..] : null, percent, discount });
    }

    public static TextMessage Session(string host, int minutes, string tariff, decimal amount, string? discountName, decimal percent, decimal discount) =>
        Discount(TextMessage.Of("l.session", new { host, minutes, tariff, amount }), discountName, percent, discount);

    public static TextMessage Package(string package, string host, decimal amount, string? discountName, decimal percent, decimal discount) =>
        Discount(TextMessage.Of("l.package", new { package, host, amount }), discountName, percent, discount);

    public static TextMessage EventSession(long eventId, string host, string until, decimal amount) =>
        TextMessage.Of("l.event_session", new { eventId, host, until, amount });

    /// <summary>The end of an open-ended session: from the balances, at the desk or as debt.</summary>
    public static TextMessage SessionEnd(string kind, string host, int minutes, decimal amount, decimal percent) =>
        TextMessage.Of(kind switch { "desk" => "l.session_end_desk", "debt" => "l.session_end_debt", _ => "l.session_end" }, new { host, minutes, amount, percent })
            .Plus("l.p.discount", percent > 0);

    public static TextMessage Extend(string host, int minutes, decimal amount, decimal percent, decimal discount) =>
        TextMessage.Of("l.extend", new { host, minutes, amount, percent, discount }).Plus("l.p.discount", discount > 0);

    public static TextMessage Transfer(string from, string to, decimal amount) => TextMessage.Of("l.transfer", new { from, to, amount });

    public static TextMessage Promo(string kind, string code, decimal value, string? host, decimal bonus, decimal discount) => kind switch
    {
        "percent" => TextMessage.Of("l.promo_percent", new { code, percent = value, host, discount }).Plus("l.p.on_host", host != null).Plus("l.p.minus", discount > 0),
        "bonus_minutes" => TextMessage.Of("l.promo_minutes", new { code, minutes = (int)value, bonus }),
        _ => TextMessage.Of("l.promo_money", new { code, bonus })
    };

    public static TextMessage TopUp(decimal amount) => TextMessage.Of("l.topup", new { amount });
    public static TextMessage Cashback(decimal percent, decimal amount) => TextMessage.Of("l.cashback", new { percent, amount });
    public static TextMessage TierBonus(string tier, decimal percent, decimal amount) => TextMessage.Of("l.tier_bonus", new { tier, percent, amount });
    public static TextMessage Refund(decimal amount, string method, string reason) => TextMessage.Of("l.refund", new { amount, method, reason });
    public static TextMessage CashbackReversal(decimal amount) => TextMessage.Of("l.cashback_reversal", new { amount });
    public static TextMessage Adjust(bool bonus, decimal amount, string reason) => TextMessage.Of(bonus ? "l.adjust_bonus" : "l.adjust_balance", new { amount, reason });
    public static TextMessage DebtPay(decimal amount, string method) => TextMessage.Of("l.debt_pay", new { amount, method });
    public static TextMessage DebtWriteOff(decimal amount, string reason) => TextMessage.Of("l.debt_writeoff", new { amount, reason });

    public static TextMessage DepositHold(long id, string? host, string? zone, string start, decimal amount) =>
        TextMessage.Of(host != null ? "l.deposit_hold_pc" : "l.deposit_hold_zone", new { id, host, zone, start, amount });
    public static TextMessage Deposit(string key, long id, decimal amount) => TextMessage.Of(key, new { id, amount });

    public static TextMessage BarSale(long sale, string items, decimal amount) => TextMessage.Of("l.bar_sale", new { sale, items, amount });
    /// <summary>A bar sale without the receipt number (rows of the demo seed).</summary>
    public static TextMessage Bar(string items, decimal amount) => TextMessage.Of("l.bar", new { items, amount });
    public static TextMessage BarRefund(long sale, string items, decimal amount, string reason, long? shift, bool otherShift) =>
        TextMessage.Of("l.bar_refund", new { sale, items, amount, reason, shift }).Plus("l.p.of_shift", otherShift && shift.HasValue);
    public static TextMessage OrderHold(long order, string host, string items, decimal amount) => TextMessage.Of("l.order_hold", new { order, host, items, amount });
    public static TextMessage OrderRelease(bool delivered, long order, decimal amount) =>
        TextMessage.Of(delivered ? "l.order_delivered" : "l.order_cancelled", new { order, amount });

    public static TextMessage EventFeeHold(long eventId, string start, decimal amount) => TextMessage.Of("l.event_fee_hold", new { eventId, start, amount });
    public static TextMessage EventFee(string key, long eventId, decimal amount) => TextMessage.Of(key, new { eventId, amount });
    public static TextMessage CashPayout(decimal amount, string reason) => TextMessage.Of("l.cash_payout", new { amount, reason });
}

/// <summary>
/// The message keys of audit rows with an explicit text (keys "a.x.y"). Every other new audit row gets the key
/// "a." + its action and uses its details as the arguments (AuditLogger); the UI shows the stored English summary when it
/// has no text for a key.
/// </summary>
public static class AuditMessages
{
    public static readonly string[] Keys =
    {
        "a.session.started", "a.p.paid", "a.p.discount", "a.p.promo_bonus", "a.session.free_time", "a.p.reason", "a.p.price_zero",
        "a.session.extended", "a.session.ended", "a.p.due", "a.p.debt", "a.session.transferred", "a.p.surcharge",
        "a.session.paused", "a.session.resumed", "a.overrun.session", "a.overrun.extension", "a.overrun.event", "a.overrun.event_extension",
        "a.sale.refunded", "a.p.other_shift",
    };

    /// <summary>What a start sold: minutes, a package, an event, from the balance, open-ended.</summary>
    public static TextMessage SessionStarted(string host, string? player, string kind, int? minutes, string? package, long? eventId, DateTimeOffset? endUtc,
        decimal price, string? method, decimal percent, decimal discount, string? promo, decimal promoBonus) =>
        TextMessage.Of("a.session.started", new { host, player, kind, minutes, package, eventId, endUtc, price, method, percent, discount, promo, promoBonus })
            .Plus("a.p.paid", price > 0).Plus("a.p.discount", percent > 0).Plus("a.p.promo_bonus", promo != null && promoBonus > 0);

    public static TextMessage FreeTime(string host, int? minutes, string? package, decimal value, string? reason) =>
        TextMessage.Of("a.session.free_time", new { host, minutes, package, value, reason }).Plus("a.p.reason", reason != null).Plus("a.p.price_zero", reason == null);

    public static TextMessage Extended(string host, int minutes, decimal cost, string? method) =>
        TextMessage.Of("a.session.extended", new { host, minutes, cost, method });

    public static TextMessage Ended(string host, decimal cost, decimal due, decimal debt, string? reason) =>
        TextMessage.Of("a.session.ended", new { host, cost, due, debt, reason }).Plus("a.p.due", due > 0).Plus("a.p.debt", debt > 0).Plus("a.p.reason", reason != null);

    public static TextMessage Transferred(string from, string to, decimal surcharge, string? method) =>
        TextMessage.Of("a.session.transferred", new { from, to, surcharge, method }).Plus("a.p.surcharge", surcharge > 0);

    public static TextMessage Paused(string host, int? left) => TextMessage.Of("a.session.paused", new { host, left });
    public static TextMessage Resumed(string host, int minutes) => TextMessage.Of("a.session.resumed", new { host, minutes });

    public static TextMessage OverrunOverridden(bool extension, string host, long reservation, string start, string end, string limit, string reason) =>
        TextMessage.Of(extension ? "a.overrun.extension" : "a.overrun.session", new { host, reservation, start, end, limit, reason });

    public static TextMessage EventOverrunOverridden(bool extension, string host, long eventId, string start, string end, string limit, string reason) =>
        TextMessage.Of(extension ? "a.overrun.event_extension" : "a.overrun.event", new { host, eventId, start, end, limit, reason });

    public static TextMessage SaleRefunded(long sale, long? refund, decimal total, string method, string reason, long? shift, bool otherShift) =>
        TextMessage.Of("a.sale.refunded", new { sale, refund, total, method, reason, shift }).Plus("a.p.other_shift", otherShift && shift.HasValue);
}
