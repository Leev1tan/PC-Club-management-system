using Cms.Server.Auth;
using Cms.Server.Controllers;
using Cms.Server.Data;
using Cms.Server.Repositories;
using Cms.Server.Reservations;
using Cms.Shared;
using Microsoft.EntityFrameworkCore;

namespace Cms.Server.Billing;

/// <summary>
/// The session of a player of an event (Events/EventService): the PC time costs Price (from the balances, bonus first) or
/// nothing (free, audited as free time of the event), and the session ends at the common end of the event.
/// </summary>
public sealed record EventTerms(long EventId, DateTimeOffset EndUtc, bool Free, decimal Price);

/// <summary>A hold that a manager overrode: of a reservation or of an event.</summary>
public sealed record HoldOverride(ReservationHold? Reservation, Cms.Server.Events.EventHold? Event);

/// <summary>AmountDue: paid at the desk now; Debt: recorded on the player account instead (deskMethod debt).</summary>
public sealed record EndResult(SessionEntity Session, decimal AmountDue, Charge FromBalances, decimal Debt = 0);

/// <summary>
/// The price of a start before the start (SessionService.QuoteStartAsync): Kind minutes, package, open, balance or event;
/// ListPrice - Discount = Price (to pay now); the split FromBonus + FromBalance (player balances) or AtDesk; Insufficient
/// when the balances are too low; Deposit = a held deposit that a check-in puts back onto the balance first; the balances
/// before and after (players). PricePerHourNow: the tariff price of now (open-ended time is billed at the end).
/// </summary>
public sealed record StartQuote(
    Guid DeviceId, string Hostname, string Kind, Guid? TariffId, string? TariffName, Guid? PackageId, string? PackageName,
    int? Minutes, DateTimeOffset? EndUtc, decimal? PricePerHourNow,
    decimal ListPrice, decimal Discount, decimal DiscountPercent, string? DiscountKind, string? DiscountName, string? PromoCode, decimal PromoBonus,
    decimal? HappyHourAmount, decimal Price, string? PaymentMethod, bool Free,
    decimal FromBonus, decimal FromBalance, decimal AtDesk, bool Insufficient, decimal Deposit,
    decimal? BalanceBefore, decimal? BonusBefore, decimal? BalanceAfter, decimal? BonusAfter,
    IReadOnlyList<QuoteSliceView> Slices)
{
    /// <summary>A manager override of a later reservation is part of this start (its id).</summary>
    public long? OverrunReservationId { get; init; }
    /// <summary>A manager override of a later event is part of this start (its id).</summary>
    public long? OverrunEventId { get; init; }
}

/// <summary>Price difference of a move to another PC (see SessionService.QuoteTransferAsync).</summary>
public sealed record TransferQuote(
    Guid SessionId, Guid TargetDeviceId, string TargetHostname, Guid? TargetZoneId,
    Guid? TargetTariffId, string? TargetTariffName, Guid? TargetPackageId, string? TargetPackageName,
    decimal Surcharge, int RemainingMinutes, string Basis);

/// <summary>
/// Session rules (spec area 2) used by the API and the demo simulator:
///  - start with a tariff (prepaid minutes or open-ended) or a package of the PC's zone, paid from the
///    player balances (bonus first) or at the desk (cash/card; walk-in guests always at the desk);
///  - open-ended sessions are billed at the end per segment and per time-of-day rule;
///  - pause stops the time (PC locked); resume moves the end by the paused time, never past a cut-off;
///  - transfer moves an active session to a free PC; a move to another zone pays the price difference
///    for the remaining time (tariff time: price of the remaining window in both tariffs; package: the
///    pro-rated price difference to the package of the same kind in the target zone). A move to a
///    cheaper zone refunds nothing.
/// Money changes, ledger rows, the session row and the audit entry commit in one transaction; the
/// database allows one active session per PC and refuses concurrent changes of a session.
/// </summary>
public sealed class SessionService
{
    private readonly CmsDbContext _db;
    private readonly IDeviceRepository _devices;
    private readonly ClubClock _clock;
    private readonly AuditLogger? _audit;
    private readonly StaffActor? _actor;

    public SessionService(CmsDbContext db, IDeviceRepository devices, ClubClock? clock = null, AuditLogger? audit = null, StaffActor? actor = null)
    {
        _db = db;
        _devices = devices;
        _clock = clock ?? ClubClock.System();
        _audit = audit;
        _actor = actor;
    }

    /// <summary>Owner or Manager: may give free PC time (payment method free, with a reason).</summary>
    public bool CanGiveFreeTime { get; init; }

    /// <summary>Owner or Manager: may start a session on a PC held for a reservation of someone else (OverrideReservation, audited).</summary>
    public bool CanOverrideReservation { get; init; }

    /// <summary>Set by the check-in of this reservation: its own hold does not block the start.</summary>
    public long? CheckInReservationId { get; init; }

    /// <summary>Set by an event for the session of one of its players: price, end, and the event's own hold does not block it.</summary>
    public EventTerms? Event { get; init; }

    /// <summary>
    /// A PC held for a reservation (from the hold until the grace period ends) or for an event (from the hold until
    /// the event ends) takes no other session: the check-in of the reservation or the event starts it, or the owner or
    /// a manager overrides the hold (the caller audits it).
    /// </summary>
    private async Task<BillingResult<HoldOverride?>> CheckHoldAsync(Guid deviceId, bool overrideRequested)
    {
        if (Event != null) return BillingResult<HoldOverride?>.Success(null); // the event owns its PCs until its end
        var booked = await Cms.Server.Events.EventHolds.ActiveAsync(_db, deviceId, _clock);
        if (booked != null)
        {
            if (!overrideRequested) return Cms.Server.Events.EventErrors.PcEvent.With(booked.Name, booked.StartLocal, booked.Id);
            if (!CanOverrideReservation) return ReservationErrors.OverrideNeedsManager;
            return BillingResult<HoldOverride?>.Success(new HoldOverride(null, booked));
        }
        if (CheckInReservationId.HasValue) return BillingResult<HoldOverride?>.Success(null);
        var hold = await ReservationHolds.ActiveAsync(_db, deviceId, _clock);
        if (hold == null) return BillingResult<HoldOverride?>.Success(null);
        if (!overrideRequested) return ReservationErrors.PcReserved.With(hold.Name, hold.StartLocal, hold.Id);
        if (!CanOverrideReservation) return ReservationErrors.OverrideNeedsManager;
        return BillingResult<HoldOverride?>.Success(new HoldOverride(hold, null));
    }

    private Task AuditOverrideAsync(HoldOverride hold, string hostname, Guid sessionId, string? player)
    {
        if (_audit == null) return Task.CompletedTask;
        var who = player != null ? "@" + player : "a guest";
        if (hold.Event is { } e)
            return _audit.WriteAsync(AuditActions.EventHoldOverridden, "event", e.Id,
                $"Booking of event #{e.Id} ({e.StartLocal}-{e.EndLocal}) overridden on {hostname}: a session for {who} started",
                new { eventId = e.Id, device = hostname, sessionId, player, eventStartUtc = e.StartUtc });
        var r = hold.Reservation!;
        return _audit.WriteAsync(AuditActions.ReservationHoldOverridden, "reservation", r.Id,
            $"Hold of reservation #{r.Id} ({r.StartLocal}) overridden on {hostname}: a session for {who} started",
            new { reservation = r.Id, device = hostname, sessionId, player, reservedAt = r.StartUtc });
    }

    private Task AuditAsync(string action, Guid sessionId, string summary, object details, TextMessage? message = null) =>
        _audit?.WriteAsync(action, "session", sessionId, summary, details, message: message) ?? Task.CompletedTask;

    private static bool IsFree(string? method) => string.Equals(method?.Trim(), PaymentMethods.Free, StringComparison.OrdinalIgnoreCase);

    /// <summary>Free time: Owner or Manager, with a reason (at least 3 characters).</summary>
    private BillingResult<string> CheckFree(string? reason)
    {
        if (!CanGiveFreeTime) return BillingErrors.FreeNeedsManager;
        var why = reason?.Trim();
        if (why is not { Length: >= 3 }) return BillingErrors.ReasonRequired;
        return BillingResult<string>.Success(why.Length > 300 ? why[..300] : why);
    }

    // ===== Start =====

    /// <summary>
    /// Everything a start decides before it changes anything: the device, the player, the tariff or package, the price
    /// with its discount and promo code, the end, the payment method and the holds. The start executes the plan; the
    /// price quote (QuoteStartAsync) shows it. So the quote and the start always use the same pricing code.
    /// </summary>
    private sealed class StartPlan
    {
        public required DeviceEntity Device { get; init; }
        public UserEntity? User { get; init; }
        public TariffEntity? Tariff { get; init; }
        public PackageEntity? Package { get; init; }
        public PackageTerms? Terms { get; init; }
        public int? Minutes { get; init; }
        /// <summary>To pay now (after the discount; 0 for free time and open-ended time).</summary>
        public decimal Price { get; init; }
        public decimal ListPrice { get; init; }
        public decimal Discount { get; init; }
        public decimal DiscountPercent { get; init; }
        public LoyaltyTier? Tier { get; init; }
        public PromoCodeEntity? Promo { get; init; }
        public decimal PromoBonus { get; init; }
        /// <summary>Prepaid tariff minutes: the slices give the happy-hour part of the charge.</summary>
        public PriceQuote? StartQuote { get; init; }
        public DateTimeOffset? BalanceEnd { get; init; }
        public string? Method { get; init; }
        public string? FreeReason { get; init; }
        /// <summary>The list value of free time (audit).</summary>
        public decimal Value { get; init; }
        public bool Prepaid { get; init; }
        public HoldOverride? Held { get; init; }
        public Overrun? Overrun { get; init; }
        public DateTimeOffset Now { get; init; }
        public DateTimeOffset? EndUtc { get; init; }
        public TariffPricing? Pricing { get; init; }
    }

    /// <summary>A session or an extension that runs into the hold of a later reservation or event, allowed by a manager with a reason.</summary>
    private sealed record Overrun(NextHold Hold, DateTimeOffset Limit, string Reason);

    private string Local(DateTimeOffset utc) => _clock.ToLocal(utc).ToString("HH:mm", System.Globalization.CultureInfo.InvariantCulture);

    /// <summary>
    /// A session (from <paramref name="from"/> until <paramref name="end"/>; null = open-ended, looked at 12 hours ahead) may
    /// not run into the hold of a later confirmed reservation or of a later event of the PC (audit item 5: an event holds its
    /// PCs like a reservation; the earlier hold of the two counts). That is true for the check-in of a reservation too: its
    /// own booked end does not win over the hold of the next reservation (review phase 23). Refused with the latest end and
    /// the most minutes from <paramref name="from"/> (session_into_reservation or session_into_event); the owner or a manager
    /// overrides it with a reason (audited by the caller). A quote does not need the reason yet. <paramref name="held"/>: the
    /// hold of now that a manager overrode for this start or move; <paramref name="sessionId"/>: its own event does not stop
    /// the session of a player of the event.
    /// </summary>
    private async Task<BillingResult<Overrun?>> CheckOverrunAsync(Guid deviceId, DateTimeOffset from, DateTimeOffset? end, bool overrideRequested,
        string? reason, bool quote, HoldOverride? held = null, Guid? sessionId = null)
    {
        if (Event != null) return BillingResult<Overrun?>.Success(null); // the event owns its PCs until its end
        var until = end ?? _clock.UtcNow + ReservationMap.LookAhead;
        var except = new List<long>();
        if (CheckInReservationId is { } own) except.Add(own);
        if (held?.Reservation is { } overridden) except.Add(overridden.Id);
        var exceptEvents = sessionId is { } id
            ? await _db.EventPlayers.AsNoTracking().Where(p => p.SessionId == id).Select(p => p.EventId).ToListAsync()
            : new List<long>();
        if (held?.Event is { } overriddenEvent) exceptEvents.Add(overriddenEvent.Id);
        var next = await NextHoldAsync(deviceId, until, except, exceptEvents);
        if (next == null) return BillingResult<Overrun?>.Success(null);
        var limit = next.HoldUtc;
        if (end.HasValue && end.Value <= limit) return BillingResult<Overrun?>.Success(null);
        if (!overrideRequested)
            return (next.IsEvent ? Cms.Server.Events.EventErrors.SessionIntoEvent : ReservationErrors.SessionIntoReservation).With(next.Name, next.StartLocal,
                Local(limit), Math.Max(0, (int)Math.Floor((limit - from).TotalMinutes)), next.Id);
        if (!CanOverrideReservation) return ReservationErrors.OverrideNeedsManager;
        var why = reason?.Trim() ?? string.Empty;
        if (why.Length < 3 && !quote) return BillingErrors.ReasonRequired;
        return BillingResult<Overrun?>.Success(new Overrun(next, limit, why.Length > 300 ? why[..300] : why));
    }

    /// <summary>The earlier of the next reservation hold and the next event hold of the PC that begin before <paramref name="until"/>.</summary>
    private async Task<NextHold?> NextHoldAsync(Guid deviceId, DateTimeOffset until, IReadOnlyCollection<long> exceptReservations, IReadOnlyCollection<long> exceptEvents)
    {
        var reservation = await ReservationHolds.NextAsync(_db, deviceId, _clock, until, exceptReservations);
        var ev = await Cms.Server.Events.EventHolds.NextAsync(_db, deviceId, _clock, until, exceptEvents);
        return ev == null || (reservation != null && reservation.HoldUtc <= ev.HoldUtc) ? reservation : ev;
    }

    private Task AuditOverrunAsync(Overrun o, string hostname, Guid sessionId, DateTimeOffset? end, string? player, string what)
    {
        if (_audit == null) return Task.CompletedTask;
        var endText = end.HasValue ? Local(end.Value) : "open-ended";
        if (o.Hold.IsEvent) // never the name of the event in the audit log
            return _audit.WriteAsync(AuditActions.EventOverrunOverridden, "event", o.Hold.Id,
                $"{what} on {hostname} runs into event #{o.Hold.Id} ({o.Hold.StartLocal}): until {endText}, the hold begins {Local(o.Limit)}; overridden: {o.Reason}",
                new { eventId = o.Hold.Id, device = hostname, sessionId, player, endUtc = end, limitUtc = o.Limit, eventStartUtc = o.Hold.StartUtc, reason = o.Reason },
                message: AuditMessages.EventOverrunOverridden(what == "An extension", hostname, o.Hold.Id, o.Hold.StartLocal, endText, Local(o.Limit), o.Reason));
        return _audit.WriteAsync(AuditActions.ReservationOverrunOverridden, "reservation", o.Hold.Id,
            $"{what} on {hostname} runs into reservation #{o.Hold.Id} ({o.Hold.StartLocal}): until {endText}, the hold begins {Local(o.Limit)}; overridden: {o.Reason}",
            new { reservation = o.Hold.Id, device = hostname, sessionId, player, endUtc = end, limitUtc = o.Limit, reservedAt = o.Hold.StartUtc, reason = o.Reason },
            message: AuditMessages.OverrunOverridden(what == "An extension", hostname, o.Hold.Id, o.Hold.StartLocal, endText, Local(o.Limit), o.Reason));
    }

    private async Task<BillingResult<StartPlan>> PlanStartAsync(StartSessionRequest req, bool quote, decimal extraBalance = 0m)
    {
        var device = await _db.Devices.AsNoTracking().FirstOrDefaultAsync(d => d.Id == req.DeviceId);
        if (device == null) return BillingErrors.DeviceNotFound;
        if (device.Status != DeviceStatuses.Approved) return BillingErrors.DeviceNotApproved;
        if (req.DurationMinutes is < 0 or > 24 * 60) return BillingErrors.BadDuration;

        UserEntity? user = null;
        if (req.UserId.HasValue)
        {
            user = await _db.Users.AsNoTracking().FirstOrDefaultAsync(u => u.Id == req.UserId.Value);
            if (user == null) return BillingErrors.UserNotFound;
            user.Balance += extraBalance; // a check-in quote: the held deposit goes back onto the balance before the charge
        }

        var now = _clock.UtcNow;
        var held = await CheckHoldAsync(device.Id, req.OverrideReservation);
        if (!held.Ok) return held.Error!;
        PackageEntity? package = null;
        TariffEntity? tariff;
        PackageTerms? terms = null;
        decimal price;
        int? minutes = null;
        PriceQuote? startQuote = null; // prepaid tariff minutes: the slices give the happy-hour part of the charge

        if (Event is { } ev)
        {
            // An event session: the zone tariff prices a later extension; the event sets the price and the common end
            tariff = await ZoneTariffAsync(_db, device.ZoneId);
            minutes = Math.Max(1, (int)Math.Ceiling((ev.EndUtc - now).TotalMinutes));
            if (ev.EndUtc <= now) return Cms.Server.Events.EventErrors.EventOver;
            price = ev.Free ? 0m : ev.Price;
        }
        else if (req.PackageId.HasValue)
        {
            package = await _db.Packages.AsNoTracking().FirstOrDefaultAsync(p => p.Id == req.PackageId.Value);
            if (package == null) return BillingErrors.PackageNotFound;
            if (package.ZoneId == null || package.ZoneId != device.ZoneId) return BillingErrors.PackageOtherZone;
            var availability = PackageWindows.Evaluate(package, now, _clock.Zone);
            if (!availability.Available) return availability.Error!;
            terms = availability.Terms!;
            price = package.Price;
            minutes = terms.Minutes;
            // Zone tariff: prices extensions and transfers of the package session
            tariff = await ZoneTariffAsync(_db, device.ZoneId);
        }
        else
        {
            if (req.TariffId.HasValue)
            {
                tariff = await _db.Tariffs.AsNoTracking().FirstOrDefaultAsync(t => t.Id == req.TariffId.Value);
                if (tariff == null) return BillingErrors.TariffNotFound;
                if (tariff.ZoneId.HasValue && tariff.ZoneId != device.ZoneId) return BillingErrors.TariffOtherZone;
            }
            else
            {
                tariff = await ZoneTariffAsync(_db, device.ZoneId);
            }
            if (tariff == null) return BillingErrors.NoTariff;
            minutes = req.DurationMinutes is > 0 ? req.DurationMinutes : null;
            startQuote = minutes.HasValue ? TariffCalculator.QuoteFixed(await PricingAsync(tariff), now, minutes.Value, _clock.Zone) : null;
            price = startQuote?.Total ?? 0m;
        }

        var prepaid = package != null || minutes.HasValue;
        // A player who owes money plays prepaid until the debt is paid (an open-ended session could add to it)
        if (!prepaid && user is { Debt: > 0 }) return BillingErrors.PlayerHasDebt.With(user.Debt);
        // Promo code of a player account: a percent discount on the PC time, or bonus money / minutes onto the bonus balance
        PromoCodeEntity? promo = null;
        decimal promoBonus = 0m;
        if (!string.IsNullOrWhiteSpace(req.PromoCode))
        {
            if (user == null) return PromoErrors.NeedsPlayer;
            if (Event != null || IsFree(req.PaymentMethod)) return PromoErrors.NotForFreeTime;
            var found = await PromoCodes.CheckAsync(_db, req.PromoCode, user.Id, device.ZoneId, DateOnly.FromDateTime(_clock.ToLocal(now).DateTime));
            if (!found.Ok) return found.Error!;
            promo = found.Value!;
            if (promo.Kind == PromoKinds.BonusMoney) promoBonus = promo.Value;
            else if (promo.Kind == PromoKinds.BonusMinutes)
            {
                // Always the zone tariff of the PC: a tariff without a zone named in the start must not raise the value
                var zoneTariff = await ZoneTariffAsync(_db, device.ZoneId);
                if (zoneTariff == null) return PromoErrors.NoTariff;
                promoBonus = TariffCalculator.QuoteFixed(await PricingAsync(zoneTariff), now, (int)promo.Value, _clock.Zone, applyMinimum: false).Total;
                if (promoBonus <= 0) return PromoErrors.NoTariff;
            }
        }
        // Loyalty: the tier of a registered player gives a discount on PC time (not on free time or the price of an event)
        LoyaltyTier? tier = null;
        if (user != null && Event == null && !IsFree(req.PaymentMethod))
            tier = (await Loyalty.OfPlayerAsync(_db, user.Id, now))?.Tier is { PcDiscountPercent: > 0 } t ? t : null;
        var discountPercent = tier?.PcDiscountPercent ?? 0m;
        // A percent code replaces the tier discount when it is higher (the two do not add up)
        if (promo is { Kind: PromoKinds.Percent })
        {
            if (promo.Value <= discountPercent) return PromoErrors.NotBetter.With(discountPercent.ToString("0.##", System.Globalization.CultureInfo.InvariantCulture));
            discountPercent = promo.Value;
        }
        var listPrice = price;
        var discount = Loyalty.Discount(price, discountPercent);
        price -= discount;
        var pricing = tariff != null ? await PricingAsync(tariff) : null;
        // "From the balance": open-ended, paid from the balances, ends when they are used up
        DateTimeOffset? balanceEnd = null;
        if (req.LimitToBalance)
        {
            if (prepaid || user == null || IsFree(req.PaymentMethod) ||
                (PaymentMethods.Normalize(req.PaymentMethod) is { } m && m != PaymentMethods.Balance)) return BillingErrors.BalanceLimitNeedsPlayer;
            // Two sessions would spend the same balances: one session from the balance per player
            var other = await _db.Sessions.AsNoTracking().Where(s => s.UserId == user.Id && s.Status == "active" && s.DeviceId != device.Id)
                .Select(s => s.DeviceId).FirstOrDefaultAsync();
            if (other != Guid.Empty)
                return BillingErrors.PlayerBusy.With(await _db.Devices.AsNoTracking().Where(d => d.Id == other).Select(d => d.Hostname).FirstOrDefaultAsync() ?? "?");
            var available = user.Balance + (req.UseBonus ? user.BonusPoints + promoBonus : 0m);
            balanceEnd = ProjectEnd(until => Loyalty.Apply(TariffCalculator.QuotePlayed(new[] { (pricing!, now, until) }, pricing!, _clock.Zone).Total, discountPercent), available, now);
            if (balanceEnd < now.AddMinutes(MinBalanceMinutes))
                return BillingErrors.InsufficientBalance.With(
                    Loyalty.Apply(TariffCalculator.QuotePlayed(new[] { (pricing!, now, now.AddMinutes(MinBalanceMinutes)) }, pricing!, _clock.Zone).Total, discountPercent),
                    user.Balance, user.BonusPoints);
        }

        // A later reservation of this PC: the session must end before its hold (or a manager overrides it with a reason)
        var end = Event?.EndUtc ?? terms?.EndUtc ?? (minutes.HasValue ? now.AddMinutes(minutes.Value) : null);
        var overrun = await CheckOverrunAsync(device.Id, now, end ?? balanceEnd, req.OverrideReservation, req.OverrideReason, quote, held.Value);
        if (!overrun.Ok) return overrun.Error!;

        string? method = null;
        string? freeReason = null;
        var value = price;
        if (Event is { Free: true } freeEvent)
        {
            // Free PC time of an event that a manager created: audited as free time with the event as the reason
            value = tariff != null ? TariffCalculator.QuoteFixed(pricing!, now, minutes!.Value, _clock.Zone).Total : 0m;
            freeReason = $"event #{freeEvent.EventId}";
            method = PaymentMethods.Free;
            price = 0m;
        }
        else if (IsFree(req.PaymentMethod))
        {
            if (!prepaid) return BillingErrors.FreeNeedsPrepaid;
            if (!CanGiveFreeTime) return BillingErrors.FreeNeedsManager;
            var free = CheckFree(req.Reason);
            if (!free.Ok && !quote) return free.Error!;
            freeReason = free.Value ?? string.Empty;
            method = PaymentMethods.Free;
            price = 0m;
        }
        else if (prepaid)
        {
            var resolved = ResolveMethod(req.PaymentMethod, user);
            if (!resolved.Ok) return resolved.Error!;
            method = resolved.Value;
        }

        return BillingResult<StartPlan>.Success(new StartPlan
        {
            Device = device, User = user, Tariff = tariff, Package = package, Terms = terms, Minutes = minutes, Price = price, ListPrice = listPrice,
            Discount = discount, DiscountPercent = discountPercent, Tier = tier, Promo = promo, PromoBonus = promoBonus, StartQuote = startQuote,
            BalanceEnd = balanceEnd, Method = method, FreeReason = freeReason, Value = value, Prepaid = prepaid, Held = held.Value,
            Overrun = overrun.Value, Now = now, EndUtc = end, Pricing = pricing
        });
    }

    /// <summary>
    /// The price of a start before the start (the start dialog, the check-in dialog): the same plan as StartAsync, and the
    /// split of the charge into bonus, real balance and the desk, with the balances before and after. Changes nothing.
    /// <paramref name="deposit"/>: a check-in puts the held deposit back onto the balance before the charge.
    /// </summary>
    public async Task<BillingResult<StartQuote>> QuoteStartAsync(StartSessionRequest req, decimal deposit = 0m)
    {
        var planned = await PlanStartAsync(req, quote: true, extraBalance: deposit);
        if (!planned.Ok) return planned.Error!;
        var p = planned.Value!;
        decimal fromBonus = 0m, fromBalance = 0m, atDesk = 0m;
        var insufficient = false;
        if (p.Price > 0 && p.Method == PaymentMethods.Balance)
        {
            var split = Wallet.Split(p.User!.Balance, p.User.BonusPoints + p.PromoBonus, p.Price, SpendPurpose.PcTime, req.UseBonus);
            if (split == null) insufficient = true;
            else (fromBonus, fromBalance) = (split.FromBonus, split.FromBalance);
        }
        else if (p.Price > 0) atDesk = p.Price;

        var kind = Event != null ? "event" : p.Package != null ? "package" : p.Minutes.HasValue ? "minutes" : p.BalanceEnd.HasValue ? "balance" : "open";
        var priceNow = p.Pricing != null ? TariffCalculator.PriceAt(p.Pricing, _clock.ToLocal(p.Now)).PricePerHour : (decimal?)null;
        var promoPercent = p.Promo is { Kind: PromoKinds.Percent };
        return BillingResult<StartQuote>.Success(new StartQuote(
            p.Device.Id, p.Device.Hostname, kind, p.Tariff?.Id, p.Tariff?.Name, p.Package?.Id, p.Package?.Name,
            p.Minutes, p.EndUtc ?? p.BalanceEnd, priceNow,
            p.ListPrice, p.Discount, p.DiscountPercent, p.DiscountPercent > 0 ? (promoPercent ? "promo" : "tier") : null,
            p.DiscountPercent > 0 ? (promoPercent ? p.Promo!.Code : p.Tier?.Name) : null, p.Promo?.Code, p.PromoBonus,
            p.Package == null && Event == null ? HappyHours.PartOrNull(p.StartQuote, p.Price) : null,
            p.Price, p.Method, p.Method == PaymentMethods.Free, fromBonus, fromBalance, atDesk, insufficient, deposit,
            p.User != null ? p.User.Balance - deposit : null, p.User?.BonusPoints,
            p.User != null ? p.User.Balance - fromBalance : null, p.User != null ? p.User.BonusPoints + p.PromoBonus - fromBonus : null,
            (p.StartQuote?.Slices ?? Array.Empty<PriceSlice>()).Select(s => new QuoteSliceView(s.StartUtc, s.EndUtc, s.PricePerHour, s.RuleName,
                (int)Math.Round((s.EndUtc - s.StartUtc).TotalMinutes), TariffCalculator.Round(s.Amount)) { HappyHour = s.HappyHour }).ToList())
        {
            OverrunReservationId = p.Overrun?.Hold is { IsEvent: false } r ? r.Id : null,
            OverrunEventId = p.Overrun?.Hold is { IsEvent: true } e ? e.Id : null
        });
    }

    public async Task<BillingResult<SessionEntity>> StartAsync(StartSessionRequest req)
    {
        var cur = await _db.CurrencySymbolAsync();
        var planned = await PlanStartAsync(req, quote: false);
        if (!planned.Ok) return planned.Error!;
        var p = planned.Value!;
        var (device, user, tariff, package, minutes, now) = (p.Device, p.User, p.Tariff, p.Package, p.Minutes, p.Now);
        var (price, discount, discountPercent, promo, promoBonus, method) = (p.Price, p.Discount, p.DiscountPercent, p.Promo, p.PromoBonus, p.Method);
        var discountName = promo is { Kind: PromoKinds.Percent } ? $"промокод {promo.Code}" : p.Tier?.Name;
        var discountNameEn = promo is { Kind: PromoKinds.Percent } ? $"promo {promo.Code}" : p.Tier != null ? $"tier {p.Tier.Name}" : null;
        var balanceEnd = p.BalanceEnd;

        var session = new SessionEntity
        {
            Id = Guid.NewGuid(),
            DeviceId = device.Id,
            TariffId = tariff?.Id,
            UserId = user?.Id,
            StartUtc = now,
            EndUtc = p.EndUtc,
            CutoffUtc = p.Terms?.CutoffUtc,
            Status = "active",
            TotalCost = price,
            IsPrepaid = p.Prepaid,
            PackageId = package?.Id,
            PaymentMethod = method,
            PaidMinutes = minutes,
            LimitToBalance = balanceEnd.HasValue,
            BalanceEndUtc = balanceEnd,
            KeepBonus = balanceEnd.HasValue && !req.UseBonus,
            DiscountPercent = discountPercent
        };
        var discountText = discount > 0 ? $" (знижка {discountName} {discountPercent:0.##}%: -{MoneyText.Of(discount)} {cur})" : "";

        // A check-in runs inside the transaction of the reservation (it commits both)
        await using (var tx = await JoinedTransaction.BeginAsync(_db))
        {
            // A prepaid session that has run out but is not closed yet does not block the PC
            var active = await _db.Sessions.Where(s => s.DeviceId == device.Id && s.Status == "active").ToListAsync();
            var expired = active.Where(s => IsDue(s, now)).ToList();
            if (active.Count > expired.Count) return BillingErrors.DeviceBusy;

            try
            {
                if (expired.Count > 0)
                {
                    await CloseAsync(expired, now);
                    await _db.SaveChangesAsync(); // free the unique index first
                }

                if (promo != null)
                {
                    var refused = await PromoCodes.RedeemAsync(_db, _audit, _actor, promo, user!, session.Id, device.Id, device.Hostname, promoBonus, discount, now, cur);
                    if (refused != null) return refused;
                }

                if (price > 0)
                {
                    var paid = await PayAsync(user, method!, price, req.UseBonus,
                        package != null ? LedgerTypes.PackagePurchase : LedgerTypes.SessionCharge, session, now,
                        (package != null
                            ? $"Пакет «{package.Name}» на {device.Hostname} — {MoneyText.Of(price)} {cur}"
                            : Event != null
                                ? $"Подія №{Event.EventId} на {device.Hostname} (до {_clock.ToLocal(Event.EndUtc):HH:mm}) — {MoneyText.Of(price)} {cur}"
                                : $"Сесія на {device.Hostname} ({minutes} хв, {tariff!.Name}) — {MoneyText.Of(price)} {cur}") + discountText,
                        package == null && Event == null ? HappyHours.PartOrNull(p.StartQuote, price) : null,
                        package != null ? LedgerMessages.Package(package.Name, device.Hostname, price, discountName, discountPercent, discount)
                            : Event != null ? LedgerMessages.EventSession(Event.EventId, device.Hostname, _clock.ToLocal(Event.EndUtc).ToString("HH:mm", System.Globalization.CultureInfo.InvariantCulture), price)
                            : LedgerMessages.Session(device.Hostname, minutes!.Value, tariff!.Name, price, discountName, discountPercent, discount));
                    if (!paid.Ok) return paid.Error!;
                }

                _db.Sessions.Add(session);
                _db.SessionSegments.Add(NewSegment(session, now));
                await _db.SaveChangesAsync();
            }
            catch (DbUpdateException)
            {
                // Another session was started on this PC at the same moment; the payment is rolled back
                return BillingErrors.DeviceBusy;
            }

            var what = Event != null ? $"event #{Event.EventId} until {Local(session.EndUtc!.Value)}"
                : package != null ? $"package '{package.Name}' until {Local(session.EndUtc!.Value)}"
                : p.Prepaid ? $"{minutes} min"
                : balanceEnd.HasValue ? $"from the balance, until about {Local(balanceEnd.Value)}" : "open-ended";
            await AuditAsync(AuditActions.SessionStarted, session.Id,
                $"Session on {device.Hostname} for {(user != null ? "@" + user.Username : "a guest")}: {what}" +
                (price > 0 ? $", {MoneyText.Of(price)} {cur} " + PaidText(method) : "") +
                (discountPercent > 0 ? $", {discountNameEn} -{discountPercent:0.##}%" + (discount > 0 ? $" ({MoneyText.Of(discount)} {cur} off {MoneyText.Of(p.ListPrice)} {cur})" : "") : "") +
                (promo != null && promoBonus > 0 ? $", promo {promo.Code} +{MoneyText.Of(promoBonus)} {cur} bonus" : ""),
                new
                {
                    device.Hostname, deviceId = device.Id, tariff = tariff?.Name, package = package?.Name, minutes, cost = price,
                    prepaid = p.Prepaid, player = user?.Username, paymentMethod = method, endUtc = session.EndUtc, cutoffUtc = session.CutoffUtc,
                    limitToBalance = session.LimitToBalance, balanceEndUtc = session.BalanceEndUtc, eventId = Event?.EventId,
                    tier = p.Tier?.Name, discountPercent, discount, promo = promo?.Code, promoBonus
                },
                AuditMessages.SessionStarted(device.Hostname, user?.Username,
                    Event != null ? "event" : package != null ? "package" : p.Prepaid ? "minutes" : balanceEnd.HasValue ? "balance" : "open",
                    minutes, package?.Name, Event?.EventId, session.EndUtc ?? balanceEnd, price, method, discountPercent, discount, promo?.Code, promoBonus));
            if (p.Prepaid && price == 0)
            {
                // Time without payment: a free session with a reason, or a tariff / package that costs 0
                await AuditAsync(AuditActions.SessionFreeTime, session.Id,
                    $"Free time on {device.Hostname}: {what}, worth {MoneyText.Of(p.Value)} {cur}" + (p.FreeReason != null ? $": {p.FreeReason}" : $" (price 0 {cur})"),
                    new { device.Hostname, minutes, package = package?.Name, value = p.Value, reason = p.FreeReason, player = user?.Username },
                    AuditMessages.FreeTime(device.Hostname, minutes, package?.Name, p.Value, p.FreeReason));
            }
            if (p.Held is { } overridden) await AuditOverrideAsync(overridden, device.Hostname, session.Id, user?.Username);
            if (p.Overrun is { } overrun) await AuditOverrunAsync(overrun, device.Hostname, session.Id, session.EndUtc ?? balanceEnd, user?.Username, "A session");
            await tx.CommitAsync();
        }

        // Agent: end time (null = open-ended; from the balance: when it runs out), then unlock
        _devices.EnqueueCommand(device.Id, new EnqueueCommandRequest(CommandTypes.SessionSet, new { endUtc = session.EndUtc ?? session.BalanceEndUtc }));
        _devices.EnqueueCommand(device.Id, new EnqueueCommandRequest(CommandTypes.Unlock, null));
        return BillingResult<SessionEntity>.Success(session);
    }

    // ===== End =====

    /// <summary>
    /// Ends a session. Open-ended sessions are billed now: from the player balances (bonus first,
    /// never below zero), the rest is due at the desk (paid in cash or by card, also written to the
    /// ledger). Prepaid time and packages were paid at the start; unused time is not refunded.
    /// </summary>
    public async Task<BillingResult<EndResult>> EndAsync(Guid id, EndSessionRequest? req = null, string? why = null)
    {
        var cur = await _db.CurrencySymbolAsync();
        var session = await _db.Sessions.FindAsync(id);
        if (session == null) return BillingErrors.SessionNotFound;
        if (session.Status == "ended") return BillingErrors.SessionEnded;
        // balance (default for players): balances first, the rest at the desk with DeskMethod (default cash)
        // or, with DeskMethod debt, on the player's account; cash / card: everything at the desk (always for guests)
        var method = PaymentMethods.Normalize(req?.PaymentMethod);
        var owes = string.Equals(req?.DeskMethod?.Trim(), PaymentMethods.Debt, StringComparison.OrdinalIgnoreCase);
        var restMethod = owes ? PaymentMethods.Debt : PaymentMethods.Normalize(req?.DeskMethod);
        if (method == string.Empty || restMethod == string.Empty || restMethod == PaymentMethods.Balance) return BillingErrors.BadPaymentMethod;
        if (owes && !session.UserId.HasValue) return BillingErrors.DebtNeedsPlayer;
        if (owes && method is PaymentMethods.Cash or PaymentMethods.Card) return BillingErrors.BadPaymentMethod;
        if (method == null || (method == PaymentMethods.Balance && !session.UserId.HasValue))
            method = session.UserId.HasValue ? PaymentMethods.Balance : restMethod ?? PaymentMethods.Cash;
        var deskMethod = method == PaymentMethods.Balance ? restMethod ?? PaymentMethods.Cash : method;

        var now = _clock.UtcNow;
        var playedUntil = session.PausedUtc ?? now;
        decimal amountDue = 0, debt = 0;
        var charge = Charge.None;
        var device = await _db.Devices.AsNoTracking().FirstOrDefaultAsync(d => d.Id == session.DeviceId);

        await using (var tx = await _db.Database.BeginTransactionAsync())
        {
            var segments = await _db.SessionSegments.Where(s => s.SessionId == id).ToListAsync();
            foreach (var open in segments.Where(s => s.EndUtc == null)) open.EndUtc = playedUntil;

            PriceQuote? quote = null;
            if (!session.IsPrepaid)
            {
                quote = await QuotePlayedAsync(session, segments, playedUntil);
                // The loyalty discount of the start applies to the post-paid time too
                if (quote != null) session.TotalCost = Loyalty.Apply(quote.Total, session.DiscountPercent);
            }
            session.EndUtc = now;
            session.Status = "ended";
            session.PausedUtc = null;

            try
            {
                await _db.SaveChangesAsync(); // fails if someone else ended or changed the session
            }
            catch (DbUpdateConcurrencyException)
            {
                return BillingErrors.SessionChanged;
            }

            if (!session.IsPrepaid && session.TotalCost > 0)
            {
                var minutesText = $"{quote?.BilledMinutes ?? 0} хв" + (session.DiscountPercent > 0 ? $", знижка {session.DiscountPercent:0.##}%" : "");
                if (method == PaymentMethods.Balance)
                {
                    // A session from the balance that the player started without the bonus never spends it (audit item 4)
                    charge = await Wallet.ChargeUpToAsync(_db, session.UserId!.Value, session.TotalCost, SpendPurpose.PcTime,
                        (req?.UseBonus ?? true) && !session.KeepBonus);
                    if (charge.Total > 0)
                    {
                        await Ledger.AppendAsync(_db, new LedgerEntryEntity
                        {
                            UserId = session.UserId, Type = LedgerTypes.SessionCharge, Method = PaymentMethods.Balance,
                            Amount = charge.Total, BalanceDelta = -charge.FromBalance, BonusDelta = -charge.FromBonus,
                            SessionId = session.Id, DeviceId = session.DeviceId, HappyHourAmount = HappyHours.PartOrNull(quote, charge.Total),
                            Description = $"Сесія на {device?.Hostname ?? "?"} ({minutesText}) — {MoneyText.Of(charge.Total)} {cur}"
                        }.Say(LedgerMessages.SessionEnd("balance", device?.Hostname ?? "?", quote?.BilledMinutes ?? 0, charge.Total, session.DiscountPercent)), _actor, now);
                    }
                }
                amountDue = session.TotalCost - charge.Total;
                if (amountDue > 0 && deskMethod == PaymentMethods.Debt)
                {
                    // The player cannot pay: the rest goes on the player account, never lost
                    await Wallet.AddDebtAsync(_db, session.UserId!.Value, amountDue);
                    await Ledger.AppendAsync(_db, new LedgerEntryEntity
                    {
                        UserId = session.UserId, Type = LedgerTypes.SessionCharge, Method = PaymentMethods.Debt,
                        Amount = amountDue, DebtDelta = amountDue, SessionId = session.Id, DeviceId = session.DeviceId, HappyHourAmount = HappyHours.PartOrNull(quote, amountDue),
                        Description = $"Сесія на {device?.Hostname ?? "?"} ({minutesText}) — {MoneyText.Of(amountDue)} {cur} у борг"
                    }.Say(LedgerMessages.SessionEnd("debt", device?.Hostname ?? "?", quote?.BilledMinutes ?? 0, amountDue, session.DiscountPercent)), _actor, now);
                    debt = amountDue;
                    amountDue = 0;
                }
                else if (amountDue > 0)
                {
                    // The rest is paid at the desk
                    await Ledger.AppendAsync(_db, new LedgerEntryEntity
                    {
                        UserId = session.UserId, Type = LedgerTypes.SessionCharge, Method = deskMethod,
                        Amount = amountDue, DeskAmount = amountDue, SessionId = session.Id, DeviceId = session.DeviceId, HappyHourAmount = HappyHours.PartOrNull(quote, amountDue),
                        Description = $"Сесія на {device?.Hostname ?? "?"} ({minutesText}) — {MoneyText.Of(amountDue)} {cur} на касі"
                    }.Say(LedgerMessages.SessionEnd("desk", device?.Hostname ?? "?", quote?.BilledMinutes ?? 0, amountDue, session.DiscountPercent)), _actor, now);
                }
                var rest = amountDue + debt;
                session.PaymentMethod = charge.Total > 0 && rest > 0 ? $"{PaymentMethods.Balance}+{deskMethod}"
                    : charge.Total > 0 ? PaymentMethods.Balance : deskMethod;
                await _db.SaveChangesAsync();
            }

            // A club game account of the session goes back to the pool
            await Cms.Server.Accounts.GameAccountService.EndForSessionAsync(_db, session.Id, now, "session_end");
            await AuditAsync(AuditActions.SessionEnded, session.Id,
                $"Session on {device?.Hostname ?? "?"} ended: {MoneyText.Of(session.TotalCost)} {cur}" + (amountDue > 0 ? $", {MoneyText.Of(amountDue)} {cur} due at the desk" : "") +
                (debt > 0 ? $", {MoneyText.Of(debt)} {cur} recorded as debt" : "") + (why != null ? $" ({why})" : ""),
                new { session.DeviceId, cost = session.TotalCost, amountDue, debt, fromBalance = charge.FromBalance, fromBonus = charge.FromBonus,
                      prepaid = session.IsPrepaid, player = session.UserId, billedMinutes = quote?.BilledMinutes, reason = why },
                AuditMessages.Ended(device?.Hostname ?? "?", session.TotalCost, amountDue, debt, why));
            if (debt > 0 && _audit != null)
            {
                var owed = await Wallet.GetAccountsAsync(_db, session.UserId!.Value);
                await _audit.WriteAsync(AuditActions.PlayerDebtRecorded, "player", session.UserId,
                    $"Debt {MoneyText.Of(debt)} {cur} recorded: post-paid session on {device?.Hostname ?? "?"} not paid (debt now {MoneyText.Of(owed?.Debt)} {cur})",
                    new { amount = debt, sessionId = session.Id, device = device?.Hostname, cost = session.TotalCost, paidFromBalances = charge.Total, debtNow = owed?.Debt });
            }
            await tx.CommitAsync();
        }

        _devices.EnqueueCommand(session.DeviceId, new EnqueueCommandRequest(CommandTypes.SessionSet, new { endUtc = now }));
        _devices.EnqueueCommand(session.DeviceId, new EnqueueCommandRequest(CommandTypes.Lock, null));
        return BillingResult<EndResult>.Success(new EndResult(session, amountDue, charge, debt));
    }

    /// <summary>Current price of an open-ended session (also for the live display).</summary>
    public async Task<PriceQuote?> QuotePlayedAsync(SessionEntity session, IReadOnlyList<SessionSegmentEntity>? segments, DateTimeOffset until)
    {
        segments ??= await _db.SessionSegments.AsNoTracking().Where(s => s.SessionId == session.Id).ToListAsync();
        var spans = segments.Select(s => (s.TariffId ?? session.TariffId, s.StartUtc, End: s.EndUtc ?? until)).ToList();
        if (spans.Count == 0) spans.Add((session.TariffId, session.StartUtc, until)); // session of an older version
        var ids = spans.Where(s => s.Item1.HasValue).Select(s => s.Item1!.Value).Append(session.TariffId ?? Guid.Empty).Distinct().ToList();
        var pricing = await PricingAsync(ids);
        if (!session.TariffId.HasValue || !pricing.TryGetValue(session.TariffId.Value, out var billing))
        {
            billing = spans.Select(s => s.Item1).Where(t => t.HasValue && pricing.ContainsKey(t.Value)).Select(t => pricing[t!.Value]).LastOrDefault();
            if (billing == null) return null; // tariff deleted: nothing to bill
        }
        return TariffCalculator.QuotePlayed(
            spans.Select(s => (s.Item1.HasValue && pricing.TryGetValue(s.Item1.Value, out var p) ? p : billing, s.StartUtc, s.End)),
            billing, _clock.Zone);
    }

    // ===== Extend =====

    /// <summary>Adds minutes to a prepaid or package session, at the session tariff, never past a cut-off.</summary>
    public async Task<BillingResult<SessionEntity>> ExtendAsync(Guid id, ExtendSessionRequest req)
    {
        var cur = await _db.CurrencySymbolAsync();
        if (req.Minutes <= 0 || req.Minutes > 24 * 60) return BillingErrors.BadMinutes;
        var session = await _db.Sessions.FindAsync(id);
        if (session == null) return BillingErrors.SessionNotFound;
        if (session.Status != "active") return BillingErrors.SessionNotActive;
        if (session.PausedUtc.HasValue) return BillingErrors.SessionPaused;
        if (!session.IsPrepaid || !session.EndUtc.HasValue) return BillingErrors.OpenSessionNoEnd;

        var now = _clock.UtcNow;
        var baseEnd = session.EndUtc.Value > now ? session.EndUtc.Value : now;
        var newEnd = baseEnd.AddMinutes(req.Minutes);
        if (session.CutoffUtc.HasValue && newEnd > session.CutoffUtc.Value)
            return BillingErrors.PastCutoff.With($"{_clock.ToLocal(session.CutoffUtc.Value):HH:mm}");
        // A later reservation of this PC: the extension must end before its hold (or a manager overrides it with a reason)
        var overrun = await CheckOverrunAsync(session.DeviceId, baseEnd, newEnd, req.OverrideReservation, req.OverrideReason, quote: false, sessionId: session.Id);
        if (!overrun.Ok) return overrun.Error!;

        var tariff = session.TariffId.HasValue ? await _db.Tariffs.AsNoTracking().FirstOrDefaultAsync(t => t.Id == session.TariffId.Value) : null;
        var extendQuote = tariff != null ? TariffCalculator.QuoteFixed(await PricingAsync(tariff), baseEnd, req.Minutes, _clock.Zone, applyMinimum: false) : null;
        var listCost = extendQuote?.Total ?? 0m;
        var value = listCost;
        // The loyalty discount of the start applies to extensions too
        var extraCost = Loyalty.Apply(listCost, session.DiscountPercent);
        var device = await _db.Devices.AsNoTracking().FirstOrDefaultAsync(d => d.Id == session.DeviceId);
        var user = session.UserId.HasValue ? await _db.Users.AsNoTracking().FirstOrDefaultAsync(u => u.Id == session.UserId.Value) : null;
        string? freeReason = null;
        BillingResult<string> resolved;
        if (IsFree(req.PaymentMethod))
        {
            var free = CheckFree(req.Reason);
            if (!free.Ok) return free.Error!;
            freeReason = free.Value;
            resolved = BillingResult<string>.Success(PaymentMethods.Free);
            extraCost = 0m;
        }
        else
        {
            resolved = ResolveMethod(req.PaymentMethod, user);
            if (!resolved.Ok) return resolved.Error!;
        }

        await using (var tx = await _db.Database.BeginTransactionAsync())
        {
            if (extraCost > 0)
            {
                var paid = await PayAsync(user, resolved.Value!, extraCost, req.UseBonus, LedgerTypes.SessionCharge, session, now,
                    $"Продовження сесії на {device?.Hostname ?? "?"} (+{req.Minutes} хв) — {MoneyText.Of(extraCost)} {cur}" +
                    (extraCost < listCost ? $" (знижка {session.DiscountPercent:0.##}%: -{MoneyText.Of(listCost - extraCost)} {cur})" : ""),
                    HappyHours.PartOrNull(extendQuote, extraCost),
                    LedgerMessages.Extend(device?.Hostname ?? "?", req.Minutes, extraCost, session.DiscountPercent, listCost - extraCost));
                if (!paid.Ok) return paid.Error!;
            }

            session.EndUtc = newEnd;
            session.TotalCost += extraCost;
            session.PaidMinutes = (session.PaidMinutes ?? 0) + req.Minutes;
            try
            {
                await _db.SaveChangesAsync(); // fails if the session was ended or extended in between
            }
            catch (DbUpdateConcurrencyException)
            {
                return BillingErrors.SessionChanged;
            }
            await AuditAsync(AuditActions.SessionExtended, session.Id,
                $"Session on {device?.Hostname ?? "?"} extended by {req.Minutes} min, {MoneyText.Of(extraCost)} {cur} " + PaidText(resolved.Value),
                new { device?.Hostname, minutes = req.Minutes, cost = extraCost, player = user?.Username, paymentMethod = resolved.Value, newEndUtc = session.EndUtc },
                AuditMessages.Extended(device?.Hostname ?? "?", req.Minutes, extraCost, resolved.Value));
            if (extraCost == 0)
            {
                await AuditAsync(AuditActions.SessionFreeTime, session.Id,
                    $"Free time on {device?.Hostname ?? "?"}: +{req.Minutes} min, worth {MoneyText.Of(value)} {cur}" +
                    (freeReason != null ? $": {freeReason}" : tariff == null ? " (no tariff)" : $" (price 0 {cur})"),
                    new { device?.Hostname, minutes = req.Minutes, value, reason = freeReason, player = user?.Username },
                    AuditMessages.FreeTime(device?.Hostname ?? "?", req.Minutes, null, value, freeReason));
            }
            if (overrun.Value is { } o) await AuditOverrunAsync(o, device?.Hostname ?? "?", session.Id, newEnd, user?.Username, "An extension");
            await tx.CommitAsync();
        }

        _devices.EnqueueCommand(session.DeviceId, new EnqueueCommandRequest(CommandTypes.SessionSet, new { endUtc = session.EndUtc }));
        return BillingResult<SessionEntity>.Success(session);
    }

    // ===== Pause / resume =====

    /// <summary>Stops the time: the PC locks; post-paid time is not billed while paused.</summary>
    public async Task<BillingResult<SessionEntity>> PauseAsync(Guid id)
    {
        var session = await _db.Sessions.FindAsync(id);
        if (session == null) return BillingErrors.SessionNotFound;
        if (session.Status != "active") return BillingErrors.SessionNotActive;
        if (session.PausedUtc.HasValue) return BillingErrors.SessionPaused;
        var now = _clock.UtcNow;
        if (IsDue(session, now)) return BillingErrors.SessionExpired;

        session.PausedUtc = now;
        foreach (var open in await _db.SessionSegments.Where(s => s.SessionId == id && s.EndUtc == null).ToListAsync())
            open.EndUtc = now;
        try
        {
            await _db.SaveChangesAsync();
        }
        catch (DbUpdateConcurrencyException)
        {
            return BillingErrors.SessionChanged;
        }

        var device = await _db.Devices.AsNoTracking().FirstOrDefaultAsync(d => d.Id == session.DeviceId);
        var left = session.EndUtc.HasValue ? (int)Math.Round((session.EndUtc.Value - now).TotalMinutes) : (int?)null;
        await AuditAsync(AuditActions.SessionPaused, session.Id,
            $"Session on {device?.Hostname ?? "?"} paused" + (left.HasValue ? $" with {left} min left" : ""),
            new { device?.Hostname, minutesLeft = left, cutoffUtc = session.CutoffUtc },
            AuditMessages.Paused(device?.Hostname ?? "?", left));

        // Agent: no end time while paused (the countdown stops), then lock
        _devices.EnqueueCommand(session.DeviceId, new EnqueueCommandRequest(CommandTypes.SessionSet, new { endUtc = (DateTimeOffset?)null }));
        _devices.EnqueueCommand(session.DeviceId, new EnqueueCommandRequest(CommandTypes.Lock, null));
        return BillingResult<SessionEntity>.Success(session);
    }

    /// <summary>
    /// Starts the time again; a prepaid end moves by the paused time, never past the cut-off. Like a start, the moved end
    /// may not run into the hold of a later reservation of the PC (open-ended time: 12 hours ahead), also when that hold
    /// began during the pause: refused with the latest end and the most minutes, nothing changes; the owner or a manager
    /// overrides it with a reason (audited). A session from the balance keeps its end before the hold instead (see
    /// BalanceEndAsync) and is refused only when no minute is left before the hold.
    /// </summary>
    public async Task<BillingResult<SessionEntity>> ResumeAsync(Guid id, ResumeSessionRequest? req = null)
    {
        req ??= new ResumeSessionRequest();
        var session = await _db.Sessions.FindAsync(id);
        if (session == null) return BillingErrors.SessionNotFound;
        if (session.Status != "active") return BillingErrors.SessionNotActive;
        if (!session.PausedUtc.HasValue) return BillingErrors.SessionNotPaused;

        var now = _clock.UtcNow;
        var paused = now - session.PausedUtc.Value;
        if (paused < TimeSpan.Zero) paused = TimeSpan.Zero;
        DateTimeOffset? newEnd = null;
        if (session.EndUtc.HasValue && session.IsPrepaid)
        {
            newEnd = session.EndUtc.Value + paused;
            if (session.CutoffUtc.HasValue && newEnd > session.CutoffUtc.Value) newEnd = session.CutoffUtc.Value;
            if (newEnd <= now) return BillingErrors.SessionExpired; // the cut-off passed while paused
        }
        // A later reservation of this PC (review phase 23): the same check as a start
        var overrun = await CheckOverrunAsync(session.DeviceId, now, session.LimitToBalance ? now.AddMinutes(MinBalanceMinutes) : newEnd,
            req.OverrideReservation, req.OverrideReason, quote: false, sessionId: session.Id);
        if (!overrun.Ok) return overrun.Error!;

        if (newEnd.HasValue) session.EndUtc = newEnd;
        session.PausedUtc = null;
        _db.SessionSegments.Add(NewSegment(session, now));
        var device = await _db.Devices.AsNoTracking().FirstOrDefaultAsync(d => d.Id == session.DeviceId);
        await using (var tx = await _db.Database.BeginTransactionAsync())
        {
            try
            {
                await _db.SaveChangesAsync();
            }
            catch (DbUpdateConcurrencyException)
            {
                return BillingErrors.SessionChanged;
            }
            if (overrun.Value is { } o)
            {
                var player = session.UserId.HasValue ? await _db.Users.AsNoTracking().Where(u => u.Id == session.UserId).Select(u => u.Username).FirstOrDefaultAsync() : null;
                await AuditOverrunAsync(o, device?.Hostname ?? "?", session.Id, session.EndUtc ?? session.BalanceEndUtc, player, "A resumed session");
            }
            await tx.CommitAsync();
        }

        var agentEnd = session.EndUtc;
        if (session.LimitToBalance) agentEnd = await RefreshBalanceEndAsync(session, now, send: false) ?? agentEnd;
        await AuditAsync(AuditActions.SessionResumed, session.Id,
            $"Session on {device?.Hostname ?? "?"} resumed after {(int)Math.Round(paused.TotalMinutes)} min pause",
            new { device?.Hostname, pausedMinutes = Math.Round(paused.TotalMinutes, 1), newEndUtc = session.EndUtc },
            AuditMessages.Resumed(device?.Hostname ?? "?", (int)Math.Round(paused.TotalMinutes)));

        _devices.EnqueueCommand(session.DeviceId, new EnqueueCommandRequest(CommandTypes.SessionSet, new { endUtc = agentEnd }));
        _devices.EnqueueCommand(session.DeviceId, new EnqueueCommandRequest(CommandTypes.Unlock, null));
        return BillingResult<SessionEntity>.Success(session);
    }

    // ===== Transfer =====

    /// <summary>
    /// The price of a move, with the same checks as the move. overrideReservation: the price of a move that the owner or a
    /// manager overrides (a held PC or the hold of a later reservation); the quote needs no reason, the move does.
    /// </summary>
    public async Task<BillingResult<TransferQuote>> QuoteTransferAsync(Guid id, Guid targetDeviceId, bool overrideReservation = false)
    {
        var session = await _db.Sessions.AsNoTracking().FirstOrDefaultAsync(s => s.Id == id);
        if (session == null) return BillingErrors.SessionNotFound;
        var plan = await PlanTransferAsync(session, new TransferSessionRequest(targetDeviceId, OverrideReservation: overrideReservation), _clock.UtcNow, quote: true);
        return plan.Ok ? BillingResult<TransferQuote>.Success(plan.Value!.Quote) : plan.Error!;
    }

    /// <summary>Moves an active (also paused) session to a free PC; see the class comment for the price rule.</summary>
    public async Task<BillingResult<(SessionEntity Session, TransferQuote Quote)>> TransferAsync(Guid id, TransferSessionRequest req)
    {
        var cur = await _db.CurrencySymbolAsync();
        var session = await _db.Sessions.FindAsync(id);
        if (session == null) return BillingErrors.SessionNotFound;
        var now = _clock.UtcNow;
        var planned = await PlanTransferAsync(session, req, now, quote: false);
        if (!planned.Ok) return planned.Error!;
        var plan = planned.Value!;
        var quote = plan.Quote;

        var user = session.UserId.HasValue ? await _db.Users.AsNoTracking().FirstOrDefaultAsync(u => u.Id == session.UserId.Value) : null;
        string? method = null;
        if (quote.Surcharge > 0)
        {
            var resolved = ResolveMethod(req.PaymentMethod, user);
            if (!resolved.Ok) return resolved.Error!;
            method = resolved.Value;
        }
        var fromDeviceId = session.DeviceId;
        var paused = session.PausedUtc.HasValue;

        await using (var tx = await _db.Database.BeginTransactionAsync())
        {
            try
            {
                if (quote.Surcharge > 0)
                {
                    var paid = await PayAsync(user, method!, quote.Surcharge, req.UseBonus, LedgerTypes.SessionCharge, session, now,
                        $"Доплата за перехід {plan.FromHostname} → {quote.TargetHostname} — {MoneyText.Of(quote.Surcharge)} {cur}",
                        message: LedgerMessages.Transfer(plan.FromHostname, quote.TargetHostname, quote.Surcharge));
                    if (!paid.Ok) return paid.Error!;
                }

                foreach (var open in await _db.SessionSegments.Where(s => s.SessionId == id && s.EndUtc == null).ToListAsync())
                    open.EndUtc = now;
                session.DeviceId = req.TargetDeviceId;
                session.TariffId = quote.TargetTariffId ?? session.TariffId;
                session.PackageId = quote.TargetPackageId ?? session.PackageId;
                session.TotalCost += quote.Surcharge;
                if (!paused) _db.SessionSegments.Add(NewSegment(session, now));
                await _db.SaveChangesAsync();
            }
            catch (DbUpdateConcurrencyException)
            {
                return BillingErrors.SessionChanged;
            }
            catch (DbUpdateException)
            {
                return BillingErrors.DeviceBusy; // the target PC got a session at the same moment
            }

            // A club game account stays on the old PC (its client is logged in there) and ends with the move
            await Cms.Server.Accounts.GameAccountService.EndForSessionAsync(_db, session.Id, now, "transfer", fromDeviceId);
            await AuditAsync(AuditActions.SessionTransferred, session.Id,
                $"Session moved from {plan.FromHostname} to {quote.TargetHostname}" +
                (quote.Surcharge > 0 ? $", price difference {MoneyText.Of(quote.Surcharge)} {cur} " + PaidText(method) : ", no price difference"),
                new { from = plan.FromHostname, to = quote.TargetHostname, fromDeviceId, toDeviceId = req.TargetDeviceId,
                      surcharge = quote.Surcharge, basis = quote.Basis, remainingMinutes = quote.RemainingMinutes,
                      tariff = quote.TargetTariffName, package = quote.TargetPackageName, paymentMethod = method, paused },
                AuditMessages.Transferred(plan.FromHostname, quote.TargetHostname, quote.Surcharge, method));
            if (plan.Held is { } overridden)
                await AuditOverrideAsync(overridden, quote.TargetHostname, session.Id,
                    user?.Username);
            if (plan.Overrun is { } overrun)
                await AuditOverrunAsync(overrun, quote.TargetHostname, session.Id, session.EndUtc ?? session.BalanceEndUtc, user?.Username, "A moved session");
            await tx.CommitAsync();
        }

        // Old PC: lock; new PC: the session end, then unlock (a paused session stays locked)
        _devices.EnqueueCommand(fromDeviceId, new EnqueueCommandRequest(CommandTypes.SessionSet, new { endUtc = now }));
        _devices.EnqueueCommand(fromDeviceId, new EnqueueCommandRequest(CommandTypes.Lock, null));
        if (!paused)
        {
            // From the balance: the new zone may have other prices
            var agentEnd = session.LimitToBalance ? await RefreshBalanceEndAsync(session, now, send: false) ?? session.BalanceEndUtc : session.EndUtc;
            _devices.EnqueueCommand(req.TargetDeviceId, new EnqueueCommandRequest(CommandTypes.SessionSet, new { endUtc = agentEnd }));
            _devices.EnqueueCommand(req.TargetDeviceId, new EnqueueCommandRequest(CommandTypes.Unlock, null));
        }
        return BillingResult<(SessionEntity, TransferQuote)>.Success((session, quote));
    }

    private sealed record TransferPlan(TransferQuote Quote, string FromHostname, HoldOverride? Held, Overrun? Overrun);

    /// <summary>
    /// Everything a move decides before it changes anything, the same for the quote and the move: the target PC, the price
    /// difference, and the holds of the target PC like a start (held now: refused or overridden; the hold of a later
    /// reservation before the end of the moved session: refused with the latest end, or overridden with a reason).
    /// </summary>
    private async Task<BillingResult<TransferPlan>> PlanTransferAsync(SessionEntity session, TransferSessionRequest req, DateTimeOffset now, bool quote)
    {
        var targetDeviceId = req.TargetDeviceId;
        if (session.Status != "active") return BillingErrors.SessionNotActive;
        if (IsDue(session, now)) return BillingErrors.SessionExpired;
        if (session.DeviceId == targetDeviceId) return BillingErrors.SameDevice;
        var target = await _db.Devices.AsNoTracking().FirstOrDefaultAsync(d => d.Id == targetDeviceId);
        if (target == null) return BillingErrors.DeviceNotFound;
        if (target.Status != DeviceStatuses.Approved) return BillingErrors.DeviceNotApproved;
        var busy = await _db.Sessions.AsNoTracking().Where(s => s.DeviceId == targetDeviceId && s.Status == "active").ToListAsync();
        if (busy.Any(s => !IsDue(s, now))) return BillingErrors.DeviceBusy;
        var source = await _db.Devices.AsNoTracking().FirstOrDefaultAsync(d => d.Id == session.DeviceId);
        var sameZone = source?.ZoneId == target.ZoneId;

        // Remaining paid time (prepaid and packages)
        var remaining = TimeSpan.Zero;
        if (session.IsPrepaid && session.EndUtc.HasValue)
            remaining = session.EndUtc.Value - (session.PausedUtc ?? now);
        if (remaining < TimeSpan.Zero) remaining = TimeSpan.Zero;
        var remainingMinutes = (int)Math.Ceiling(remaining.TotalMinutes);

        var sourceTariff = session.TariffId.HasValue ? await _db.Tariffs.AsNoTracking().FirstOrDefaultAsync(t => t.Id == session.TariffId.Value) : null;
        var targetTariff = sameZone && sourceTariff != null ? sourceTariff : await ZoneTariffAsync(_db, target.ZoneId);
        if (targetTariff == null && !session.IsPrepaid) return BillingErrors.NoTariff;

        decimal surcharge = 0;
        string basis = "none";
        PackageEntity? targetPackage = null;
        if (!session.IsPrepaid)
        {
            basis = "segments"; // billed at the end, each segment at its own tariff
        }
        else if (!sameZone || sourceTariff?.Id != targetTariff?.Id)
        {
            var sourcePackage = session.PackageId.HasValue ? await _db.Packages.AsNoTracking().FirstOrDefaultAsync(p => p.Id == session.PackageId.Value) : null;
            if (sourcePackage != null && !sameZone)
            {
                var zoneName = await _db.Zones.AsNoTracking().Where(z => z.Id == target.ZoneId).Select(z => z.Name).FirstOrDefaultAsync() ?? "—";
                targetPackage = (await _db.Packages.AsNoTracking().Where(p => p.ZoneId == target.ZoneId && p.IsActive).ToListAsync())
                    .Where(p => PackageWindows.SameKind(p, sourcePackage)).OrderBy(p => p.SortOrder).FirstOrDefault();
                if (targetPackage == null) return BillingErrors.PackageNoMatchInZone.With(zoneName);
                var totalMinutes = session.PaidMinutes is > 0 ? session.PaidMinutes.Value
                    : session.EndUtc.HasValue ? (session.EndUtc.Value - session.StartUtc).TotalMinutes : 0;
                var share = totalMinutes > 0 ? Math.Min(1m, (decimal)(remaining.TotalMinutes / totalMinutes)) : 0m;
                surcharge = TariffCalculator.Round(Math.Max(0m, (targetPackage.Price - sourcePackage.Price) * share));
                basis = "package";
            }
            else if (sourceTariff != null && targetTariff != null && remaining > TimeSpan.Zero)
            {
                var end = now + remaining;
                var oldPrice = TariffCalculator.Slice(await PricingAsync(sourceTariff), now, end, _clock.Zone).Sum(s => s.Amount);
                var newPrice = TariffCalculator.Slice(await PricingAsync(targetTariff), now, end, _clock.Zone).Sum(s => s.Amount);
                surcharge = TariffCalculator.Round(Math.Max(0m, newPrice - oldPrice));
                basis = "tariff";
            }
        }

        // The loyalty discount of the start applies to the price difference too
        surcharge = Loyalty.Apply(surcharge, session.DiscountPercent);

        // The holds of the target PC, like a start (review phase 23): the end of the moved session is the rest of the
        // paid time from now, the balance end, or open-ended (looked at 12 hours ahead)
        var held = await CheckHoldAsync(targetDeviceId, req.OverrideReservation);
        if (!held.Ok) return held.Error!;
        var movedEnd = session.IsPrepaid && session.EndUtc.HasValue ? now + remaining : session.LimitToBalance ? session.BalanceEndUtc : null;
        var overrun = await CheckOverrunAsync(targetDeviceId, now, movedEnd, req.OverrideReservation, req.OverrideReason, quote, held.Value, session.Id);
        if (!overrun.Ok) return overrun.Error!;

        return BillingResult<TransferPlan>.Success(new TransferPlan(new TransferQuote(
            session.Id, target.Id, target.Hostname, target.ZoneId,
            targetTariff?.Id, targetTariff?.Name, targetPackage?.Id, targetPackage?.Name,
            surcharge, remainingMinutes, basis), source?.Hostname ?? "?", held.Value, overrun.Value));
    }

    // ===== Expiry =====

    /// <summary>
    /// A prepaid or package session is due to close when its time ran out (not while paused), or
    /// when a paused session reached its cut-off.
    /// </summary>
    public static bool IsDue(SessionEntity s, DateTimeOffset now) =>
        s.Status == "active" && s.IsPrepaid && s.EndUtc.HasValue &&
        (s.PausedUtc == null ? s.EndUtc.Value <= now : s.CutoffUtc.HasValue && s.CutoffUtc.Value <= now);

    /// <summary>Marks due sessions as ended and closes their segments (caller saves). Returns the segments.</summary>
    private async Task<List<SessionSegmentEntity>> CloseAsync(IReadOnlyCollection<SessionEntity> sessions, DateTimeOffset now)
    {
        var ids = sessions.Select(s => s.Id).ToList();
        var open = await _db.SessionSegments.Where(s => ids.Contains(s.SessionId) && s.EndUtc == null).ToListAsync();
        foreach (var session in sessions)
        {
            if (session.PausedUtc.HasValue) session.EndUtc = session.CutoffUtc;
            session.PausedUtc = null;
            session.Status = "ended";
            var end = session.EndUtc.HasValue && session.EndUtc.Value < now ? session.EndUtc.Value : now;
            foreach (var segment in open.Where(s => s.SessionId == session.Id)) segment.EndUtc = end;
        }
        return open;
    }

    /// <summary>
    /// Closes due prepaid sessions one by one (a session that staff change at this moment is skipped
    /// and checked again next time) and locks their PCs. Returns the number closed.
    /// </summary>
    public async Task<int> CloseExpiredAsync(CancellationToken ct = default)
    {
        var now = _clock.UtcNow;
        var candidates = await _db.Sessions.Where(s => s.Status == "active" && s.IsPrepaid && s.EndUtc != null).ToListAsync(ct);
        var closed = 0;
        foreach (var session in candidates.Where(s => IsDue(s, now)))
        {
            var segments = await CloseAsync(new[] { session }, now);
            try
            {
                await _db.SaveChangesAsync(ct);
            }
            catch (DbUpdateConcurrencyException)
            {
                // Changed by staff at the same moment (for example extended); checked again later
                _db.Entry(session).State = EntityState.Detached;
                foreach (var segment in segments) _db.Entry(segment).State = EntityState.Detached;
                continue;
            }
            closed++;
            await Cms.Server.Accounts.GameAccountService.EndForSessionAsync(_db, session.Id, now, "session_end", ct: ct);
            _devices.EnqueueCommand(session.DeviceId, new EnqueueCommandRequest(CommandTypes.SessionSet, new { endUtc = now }));
            _devices.EnqueueCommand(session.DeviceId, new EnqueueCommandRequest(CommandTypes.Lock, null));
        }
        return closed + await CheckBalanceLimitsAsync(now, ct);
    }

    // ===== Sessions from the balance (player login) =====

    /// <summary>A session from the balance must buy at least this many minutes at the start.</summary>
    public const int MinBalanceMinutes = 1;
    /// <summary>The projection looks at most this far ahead (it is re-computed every 5 s anyway).</summary>
    public const int MaxBalanceMinutes = 24 * 60;
    /// <summary>A new end time goes to the agent when it moved by this much (a top-up, a bar purchase from the balance).</summary>
    public static readonly TimeSpan BalanceEndResend = TimeSpan.FromSeconds(30);

    /// <summary>
    /// The latest moment, in whole minutes from now (at most 24 h), at which the played time costs no
    /// more than the available money. The cost is the exact post-paid price (rules, step rounding,
    /// minimum charge), which never decreases with time, so a binary search finds it.
    /// </summary>
    public static DateTimeOffset ProjectEnd(Func<DateTimeOffset, decimal> cost, decimal available, DateTimeOffset now)
    {
        if (cost(now) > available) return now;
        if (cost(now.AddMinutes(MaxBalanceMinutes)) <= available) return now.AddMinutes(MaxBalanceMinutes);
        int lo = 0, hi = MaxBalanceMinutes;
        while (lo < hi)
        {
            var mid = (lo + hi + 1) / 2;
            if (cost(now.AddMinutes(mid)) <= available) lo = mid;
            else hi = mid - 1;
        }
        return now.AddMinutes(lo);
    }

    /// <summary>When the balances of the player run out for this session (null: no tariff or no player); KeepBonus: the real balance only.</summary>
    public async Task<DateTimeOffset?> ProjectBalanceEndAsync(SessionEntity session, DateTimeOffset now)
    {
        if (!session.UserId.HasValue) return null;
        var accounts = await Wallet.GetAccountsAsync(_db, session.UserId.Value);
        if (accounts == null) return null;
        var segments = await _db.SessionSegments.AsNoTracking().Where(s => s.SessionId == session.Id).ToListAsync();
        var ids = segments.Where(s => s.TariffId.HasValue).Select(s => s.TariffId!.Value).Append(session.TariffId ?? Guid.Empty).Distinct().ToList();
        var pricing = await PricingAsync(ids);
        if (!session.TariffId.HasValue || !pricing.TryGetValue(session.TariffId.Value, out var billing)) return null;
        decimal Cost(DateTimeOffset until) => Loyalty.Apply(TariffCalculator.QuotePlayed(
            segments.Select(s => (s.TariffId.HasValue && pricing.TryGetValue(s.TariffId.Value, out var p) ? p : billing, s.StartUtc, s.EndUtc ?? until)),
            billing, _clock.Zone).Total, session.DiscountPercent);
        return ProjectEnd(Cost, accounts.Balance + (session.KeepBonus ? 0m : accounts.Bonus), now);
    }

    /// <summary>
    /// The end of a session from the balance: when the balances run out, but never past the hold of a later reservation or
    /// event of the PC, so a top-up, a resume or a move does not take it into that hold (review phase 23, audit item 5). A
    /// hold or overrun that the owner or a manager allowed for this session (audited) does not stop it. Hold: the
    /// reservation or event that sets the end, else null. Null: no tariff or no player.
    /// </summary>
    private async Task<(DateTimeOffset End, NextHold? Hold)?> BalanceEndAsync(SessionEntity session, DateTimeOffset now)
    {
        var end = await ProjectBalanceEndAsync(session, now);
        if (end == null) return null;
        if (end.Value <= now) return (end.Value, null); // the balances are used up
        var (allowed, allowedEvents) = (new List<long>(), new List<long>());
        while (await NextHoldAsync(session.DeviceId, end.Value, allowed, allowedEvents) is { } next)
        {
            if (!await OverriddenForAsync(next, session.Id)) return (next.HoldUtc > now ? next.HoldUtc : now, next);
            (next.IsEvent ? allowedEvents : allowed).Add(next.Id);
        }
        return (end.Value, null);
    }

    /// <summary>True when the audit log has the override of the hold or of the overrun of this reservation or event for this session.</summary>
    private async Task<bool> OverriddenForAsync(NextHold hold, Guid sessionId)
    {
        var target = hold.Id.ToString(System.Globalization.CultureInfo.InvariantCulture);
        var (overrun, holdNow) = hold.IsEvent
            ? (AuditActions.EventOverrunOverridden, AuditActions.EventHoldOverridden)
            : (AuditActions.ReservationOverrunOverridden, AuditActions.ReservationHoldOverridden);
        var details = await _db.AuditLog.AsNoTracking()
            .Where(a => (a.Action == overrun || a.Action == holdNow) && a.TargetId == target)
            .Select(a => a.DetailsJson).ToListAsync();
        var id = sessionId.ToString();
        return details.Any(d => d != null && d.Contains(id, StringComparison.OrdinalIgnoreCase));
    }

    /// <summary>Stores a new balance end (and sends it to the agent when send is true and it moved). Returns it.</summary>
    private async Task<DateTimeOffset?> RefreshBalanceEndAsync(SessionEntity session, DateTimeOffset now, bool send)
    {
        var limit = await BalanceEndAsync(session, now);
        return limit == null ? null : await StoreBalanceEndAsync(session, limit.Value.End, send);
    }

    private async Task<DateTimeOffset?> StoreBalanceEndAsync(SessionEntity session, DateTimeOffset? end, bool send)
    {
        if (end == null) return null;
        var moved = session.BalanceEndUtc is not { } before || (before - end.Value).Duration() >= BalanceEndResend;
        if (!moved) return session.BalanceEndUtc;
        session.BalanceEndUtc = end;
        await _db.SaveChangesAsync();
        if (send) _devices.EnqueueCommand(session.DeviceId, new EnqueueCommandRequest(CommandTypes.SessionSet, new { endUtc = end }));
        return end;
    }

    /// <summary>
    /// Every 5 s: a running session from the balance ends when its played time reaches the balances
    /// (billed from them; a rest, after a bar purchase from the balance, becomes debt) or when the hold of a
    /// later reservation of the PC begins (BalanceEndAsync), else its end is moved when a top-up or a
    /// purchase changed it. Returns the number ended.
    /// </summary>
    private async Task<int> CheckBalanceLimitsAsync(DateTimeOffset now, CancellationToken ct)
    {
        var limited = await _db.Sessions.Where(s => s.Status == "active" && s.LimitToBalance && s.PausedUtc == null).ToListAsync(ct);
        var ended = 0;
        foreach (var session in limited)
        {
            try
            {
                var limit = await BalanceEndAsync(session, now);
                if (limit is not { } l) continue;
                if (l.End <= now)
                {
                    var result = await EndAsync(session.Id, new EndSessionRequest(PaymentMethods.Balance, true, PaymentMethods.Debt),
                        l.Hold is { } hold ? $"the hold of {(hold.IsEvent ? "event" : "reservation")} #{hold.Id} begins" : "balance used up");
                    if (result.Ok) ended++;
                    continue;
                }
                await StoreBalanceEndAsync(session, l.End, send: true);
            }
            catch (DbUpdateConcurrencyException)
            {
                _db.Entry(session).State = EntityState.Detached; // changed by staff at the same moment; next time
            }
        }
        return ended;
    }

    // ===== Helpers =====

    private static SessionSegmentEntity NewSegment(SessionEntity session, DateTimeOffset now) => new()
    {
        Id = Guid.NewGuid(), SessionId = session.Id, DeviceId = session.DeviceId, TariffId = session.TariffId, StartUtc = now
    };

    private static BillingResult<string> ResolveMethod(string? requested, UserEntity? user)
    {
        var method = PaymentMethods.Normalize(requested);
        if (method == string.Empty) return BillingErrors.BadPaymentMethod;
        method ??= user != null ? PaymentMethods.Balance : PaymentMethods.Cash;
        if (method == PaymentMethods.Balance && user == null) return BillingErrors.GuestNeedsDesk;
        return BillingResult<string>.Success(method);
    }

    private static string PaidText(string? method) => method switch
    {
        PaymentMethods.Free => "free (no payment)",
        PaymentMethods.Balance => "from the balance",
        PaymentMethods.Card => "paid by card at the desk",
        PaymentMethods.Cash => "paid in cash at the desk",
        _ => ""
    };

    /// <summary>Takes the price from the balances (bonus first) or records a desk payment; one ledger row.</summary>
    private async Task<BillingResult<Charge>> PayAsync(UserEntity? user, string method, decimal amount, bool useBonus, string type,
        SessionEntity session, DateTimeOffset now, string description, decimal? happyHour = null, TextMessage? message = null)
    {
        var entry = new LedgerEntryEntity
        {
            UserId = user?.Id, Type = type, Method = method, Amount = amount, HappyHourAmount = happyHour,
            SessionId = session.Id, PackageId = session.PackageId, DeviceId = session.DeviceId, Description = description
        }.Say(message);
        var charge = Charge.None;
        if (method == PaymentMethods.Balance)
        {
            var taken = await Wallet.TryChargeAsync(_db, user!.Id, amount, SpendPurpose.PcTime, useBonus);
            if (taken == null)
            {
                var have = await Wallet.GetAsync(_db, user.Id);
                return BillingErrors.InsufficientBalance.With(amount, have?.Balance ?? 0m, have?.Bonus ?? 0m);
            }
            charge = taken;
            entry.BalanceDelta = -charge.FromBalance;
            entry.BonusDelta = -charge.FromBonus;
        }
        else
        {
            entry.DeskAmount = amount;
        }
        await Ledger.AppendAsync(_db, entry, _actor, now);
        return BillingResult<Charge>.Success(charge);
    }

    /// <summary>Tariff of a zone (its default one first), else the club default tariff.</summary>
    public static async Task<TariffEntity?> ZoneTariffAsync(CmsDbContext db, Guid? zoneId)
    {
        if (zoneId.HasValue)
        {
            var inZone = (await db.Tariffs.AsNoTracking().Where(t => t.ZoneId == zoneId).ToListAsync())
                .OrderByDescending(t => t.IsDefault).ThenBy(t => t.Name).FirstOrDefault();
            if (inZone != null) return inZone;
        }
        return (await db.Tariffs.AsNoTracking().Where(t => t.IsDefault).ToListAsync())
            .OrderBy(t => t.ZoneId.HasValue).FirstOrDefault();
    }

    private async Task<TariffPricing> PricingAsync(TariffEntity tariff)
    {
        var rules = await _db.TariffRules.AsNoTracking().Where(r => r.TariffId == tariff.Id).ToListAsync();
        return TariffPricing.From(tariff, rules);
    }

    private async Task<Dictionary<Guid, TariffPricing>> PricingAsync(IReadOnlyCollection<Guid> tariffIds)
    {
        var tariffs = await _db.Tariffs.AsNoTracking().Where(t => tariffIds.Contains(t.Id)).ToListAsync();
        var rules = await _db.TariffRules.AsNoTracking().Where(r => tariffIds.Contains(r.TariffId)).ToListAsync();
        return tariffs.ToDictionary(t => t.Id, t => TariffPricing.From(t, rules));
    }
}
