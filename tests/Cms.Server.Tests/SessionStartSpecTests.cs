using System.Globalization;
using System.Text;
using Cms.Server.Auth;
using Cms.Server.Billing;
using Cms.Server.Controllers;
using Cms.Server.Data;
using Cms.Server.Repositories;
using Cms.Server.Reservations;
using Microsoft.AspNetCore.Http;
using Microsoft.EntityFrameworkCore;
using Xunit;
using Xunit.Abstractions;
using static Cms.Server.Tests.BillingTestKit;

namespace Cms.Server.Tests;

/// <summary>
/// The start of a session, as a specification. Club time is Monday 10:00 (UTC+2); the Standard tariff costs 45/h.
/// A start (SessionService.StartAsync) and its price quote (QuoteStartAsync) check these rules in this order and
/// return the first rule that fails, with its code and its arguments:
///  1. the PC exists (device_not_found);
///  2. the PC is approved (device_not_approved);
///  3. the duration is 0 to 1440 minutes (bad_duration);
///  4. the player exists (user_not_found);
///  5. the PC is not held now for a reservation or an event (pc_reserved, pc_event, override_needs_manager);
///  6. what is sold exists: the event is not over, the package or the tariff fits the zone, the zone has a tariff;
///  7. a player with a debt plays only prepaid time (player_has_debt);
///  8. the promo code: a player, not free time, a valid code, a zone tariff for bonus minutes;
///  9. a percent code must be higher than the discount of the tier (promo_not_better);
/// 10. time from the balance: a player, open-ended, paid from the balance, one such session, money for 1 minute;
/// 11. the session ends before the hold of a later reservation, or a manager overrides it with a reason;
/// 12. the payment: free time needs prepaid time, a manager and a reason; a known method; a guest pays at the desk.
/// The quote differs from the start in three ways only: it needs no free-time reason, it needs no override reason,
/// and a check-in quote puts the held deposit back onto the balance. The ledger rows and the audit rows that a start
/// writes are stored data: their order and their text must not change.
/// </summary>
public sealed class SessionStartSpecTests : IAsyncLifetime
{
    private static Guid Id(int n) => Guid.Parse($"00000000-0000-0000-0000-{n:D12}");

    private static readonly Guid StdZone = Id(101), BareZone = Id(102);
    private static readonly Guid StdTariff = Id(201), ClubTariff = Id(202), UnknownTariff = Id(299);
    private static readonly Guid Pack3h = Id(301), PackZero = Id(302), UnknownPackage = Id(399);
    private static readonly Guid Pc1 = Id(401), Held = Id(403), Later = Id(404), BarePc = Id(405), PendingPc = Id(406), UnknownPc = Id(499);
    private static readonly Guid Gold = Id(501), Plain = Id(502), Debtor = Id(503), PoorGold = Id(504), UnknownPlayer = Id(599);

    private static readonly LoyaltySettings Tiers = new(30, new[] { new LoyaltyTier("Bronze", 0m, 0m, 0m), new LoyaltyTier("Gold", 300m, 0m, 10m) });

    private readonly TestDb _testDb = new();
    private readonly ClubClock _clock = Clock(Local(0, 10));
    private readonly ITestOutputHelper _output;

    public SessionStartSpecTests(ITestOutputHelper output) => _output = output;

    public async Task InitializeAsync()
    {
        await using (var db = _testDb.NewContext())
        {
            db.Zones.AddRange(new ZoneEntity { Id = StdZone, Name = "Standard" }, new ZoneEntity { Id = BareZone, Name = "Bare" });
            var std = Standard(StdZone);
            std.Tariff.Id = StdTariff;
            std.Tariff.IsDefault = false; // no club default tariff: the Bare zone has no tariff at all
            foreach (var rule in std.Rules) rule.TariffId = StdTariff;
            db.Tariffs.Add(std.Tariff);
            db.TariffRules.AddRange(std.Rules);
            db.Tariffs.Add(new TariffEntity { Id = ClubTariff, Name = "Клуб", PricePerHour = 60m, ZoneId = null, IsDefault = false });
            db.Packages.AddRange(
                new PackageEntity { Id = Pack3h, Name = "3 години", ZoneId = StdZone, Price = 150m, DurationMinutes = 180 },
                new PackageEntity { Id = PackZero, Name = "Нуль", ZoneId = StdZone, Price = 0m, DurationMinutes = 60 });
            DeviceEntity Pc(Guid id, string name, Guid zone, string status = DeviceStatuses.Approved) =>
                new() { Id = id, Hostname = name, DeviceKey = "k-" + name, Status = status, ZoneId = zone };
            db.Devices.AddRange(Pc(Pc1, "STD-01", StdZone), Pc(Held, "STD-HELD", StdZone), Pc(Later, "STD-LATER", StdZone),
                Pc(BarePc, "BARE-01", BareZone), Pc(PendingPc, "NEW-01", StdZone, DeviceStatuses.Pending));
            await db.SaveChangesAsync();
            await Loyalty.SaveAsync(db, Tiers, "owner", _clock.UtcNow);
            foreach (var (code, kind, value) in new[] { ("PCT20", PromoKinds.Percent, 20m), ("PCT5", PromoKinds.Percent, 5m),
                         ("BONUS25", PromoKinds.BonusMoney, 25m), ("MIN30", PromoKinds.BonusMinutes, 30m) })
                Assert.True((await PromoCodes.CreateAsync(db, new PromoCodeInput(code, kind, value), "manager", _clock.UtcNow)).Ok, code);
        }
        await PlayerAsync(Gold, "gold", balance: 1000m, spent: 400m);
        await PlayerAsync(Plain, "plain", balance: 100m);
        await PlayerAsync(Debtor, "debtor", balance: 0m, debt: 20m);
        await PlayerAsync(PoorGold, "poorgold", balance: 0.10m, spent: 400m);
        // STD-HELD is held now (10:10, hold from 9:55) and booked again at 11:30; STD-LATER is booked at 10:45 (hold 10:30)
        await ReserveAsync(Held, "10:10");
        await ReserveAsync(Held, "11:30");
        await ReserveAsync(Later, "10:45");
    }

    public Task DisposeAsync()
    {
        _testDb.Dispose();
        return Task.CompletedTask;
    }

    private async Task PlayerAsync(Guid id, string name, decimal balance, decimal spent = 0m, decimal debt = 0m)
    {
        await using var db = _testDb.NewContext();
        db.Users.Add(new UserEntity { Id = id, Username = name, DisplayName = name, Debt = debt });
        await db.SaveChangesAsync();
        if (balance + spent <= 0) return;
        await Wallet.CreditAsync(db, id, balance + spent);
        await Ledger.AppendAsync(db, new LedgerEntryEntity
        {
            UserId = id, Type = LedgerTypes.TopUp, Method = PaymentMethods.None, Amount = balance + spent, BalanceDelta = balance + spent
        }, null, _clock.UtcNow.AddDays(-3));
        if (spent <= 0) return;
        await Wallet.TryTakeAsync(db, id, spent, 0m); // money spent on PC time two days ago: the tier of the player
        await Ledger.AppendAsync(db, new LedgerEntryEntity
        {
            UserId = id, Type = LedgerTypes.SessionCharge, Method = PaymentMethods.Balance, Amount = spent, BalanceDelta = -spent
        }, null, _clock.UtcNow.AddDays(-2));
    }

    private async Task ReserveAsync(Guid pc, string time)
    {
        await using var db = _testDb.NewContext();
        var reservations = new ReservationService(db, new EfDeviceRepository(db), _clock, new AuditLogger(db, new HttpContextAccessor()),
            new StaffActor(null, "cashier"));
        var made = await reservations.CreateAsync(new CreateReservationRequest(pc, null, "2026-11-23", time, 60, GuestName: "Олег"));
        Assert.True(made.Ok, made.Error?.Message);
    }

    /// <summary>A cashier: no free time, no override of a reservation.</summary>
    private SessionService Cashier(CmsDbContext db) => new(db, new EfDeviceRepository(db), _clock, new AuditLogger(db, new HttpContextAccessor()));

    /// <summary>The owner or a manager: may give free time and override the hold of a reservation.</summary>
    private SessionService Manager(CmsDbContext db) =>
        new(db, new EfDeviceRepository(db), _clock, new AuditLogger(db, new HttpContextAccessor())) { CanGiveFreeTime = true, CanOverrideReservation = true };

    /// <summary>The session of a player of event #7, which ends at 12:00 (or at <paramref name="endHour"/>).</summary>
    private Func<CmsDbContext, SessionService> EventSession(decimal price = 40m, int endHour = 12) => db =>
        new(db, new EfDeviceRepository(db), _clock, new AuditLogger(db, new HttpContextAccessor())) { Event = new EventTerms(7, Local(0, endHour), Free: false, Price: price) };

    private static string Outcome(BillingError? error) =>
        error == null ? "ok" : error.Args.Count == 0 ? error.Code : $"{error.Code} {string.Join("|", error.Args)}";

    /// <summary>The outcome of the quote and of the start of the same request, each in a new context.</summary>
    private async Task<(string Quote, string Start)> QuoteAndStartAsync(StartSessionRequest request, Func<CmsDbContext, SessionService>? service = null)
    {
        service ??= Cashier;
        string quote, start;
        await using (var db = _testDb.NewContext()) quote = Outcome((await service(db).QuoteStartAsync(request)).Error);
        await using (var db = _testDb.NewContext()) start = Outcome((await service(db).StartAsync(request)).Error);
        _output.WriteLine($"quote: {quote}\nstart: {start}");
        return (quote, start);
    }

    private static StartSessionRequest Request(Guid pc, Guid? player = null, int? minutes = null, Guid? package = null, string? method = null,
        Guid? tariff = null, string? reason = null, bool fromBalance = false, bool overrideReservation = false, string? promo = null,
        string? overrideReason = null) =>
        new(pc, tariff, player, minutes, package, method, Reason: reason, LimitToBalance: fromBalance,
            OverrideReservation: overrideReservation, PromoCode: promo, OverrideReason: overrideReason);

    // ===== The order of the rules =====

    /// <summary>Each request breaks two rules: the start and the quote return the earlier rule.</summary>
    private static StartSessionRequest OrderCase(string rules) => rules switch
    {
        "2 before 3: a PC that is not approved, a bad duration" => Request(PendingPc, minutes: 2000),
        "3 before 4: a bad duration, an unknown player" => Request(Pc1, UnknownPlayer, minutes: 2000),
        "4 before 5: an unknown player, a held PC" => Request(Held, UnknownPlayer, minutes: 60),
        "5 before 6: a held PC, an unknown package" => Request(Held, package: UnknownPackage),
        "6 before 7: an unknown tariff, open-ended time with a debt" => Request(Pc1, Debtor, tariff: UnknownTariff),
        "7 before 8: open-ended time with a debt, an unknown promo code" => Request(Pc1, Debtor, promo: "NOPE"),
        "8 before 10: a promo code for a guest, time from the balance" => Request(Pc1, promo: "NOPE", fromBalance: true),
        "8 before 12: a promo code with free time, free open-ended time" => Request(Pc1, Plain, method: "free", reason: "Турнір", promo: "NOPE"),
        "9 before 10: a percent code under the tier, time from the balance with a duration" =>
            Request(Pc1, Gold, minutes: 60, method: "balance", promo: "PCT5", fromBalance: true),
        "10 before 11: time from the balance for a guest, a later reservation" => Request(Later, fromBalance: true),
        "11 before 12: a session into a later reservation, a guest who pays from the balance" => Request(Later, minutes: 60, method: "balance"),
        _ => throw new ArgumentOutOfRangeException(nameof(rules), rules)
    };

    [Theory]
    [InlineData("2 before 3: a PC that is not approved, a bad duration", "device_not_approved")]
    [InlineData("3 before 4: a bad duration, an unknown player", "bad_duration")]
    [InlineData("4 before 5: an unknown player, a held PC", "user_not_found")]
    [InlineData("5 before 6: a held PC, an unknown package", "pc_reserved Олег|10:10|1")]
    [InlineData("6 before 7: an unknown tariff, open-ended time with a debt", "tariff_not_found")]
    [InlineData("7 before 8: open-ended time with a debt, an unknown promo code", "player_has_debt 20")]
    [InlineData("8 before 10: a promo code for a guest, time from the balance", "promo_needs_player")]
    [InlineData("8 before 12: a promo code with free time, free open-ended time", "promo_free_time")]
    [InlineData("9 before 10: a percent code under the tier, time from the balance with a duration", "promo_not_better 10")]
    [InlineData("10 before 11: time from the balance for a guest, a later reservation", "balance_limit_needs_player")]
    [InlineData("11 before 12: a session into a later reservation, a guest who pays from the balance", "session_into_reservation Олег|10:45|10:30|30|3")]
    public async Task The_start_checks_its_rules_in_this_order(string rules, string expected)
    {
        Assert.Equal((expected, expected), await QuoteAndStartAsync(OrderCase(rules)));
    }

    // ===== Each rule that refuses a start =====

    private (StartSessionRequest Request, Func<CmsDbContext, SessionService>? Service) RefusalCase(string rule) => rule switch
    {
        "the PC is not approved" => (Request(PendingPc, minutes: 60, method: "cash"), null),
        "the event is over" => (Request(Pc1, Plain, method: "balance"), EventSession(endHour: 9)),
        "the package does not exist" => (Request(Pc1, package: UnknownPackage, method: "cash"), null),
        "the tariff does not exist" => (Request(Pc1, minutes: 60, tariff: UnknownTariff, method: "cash"), null),
        "the zone has no tariff and the club has no default tariff" => (Request(BarePc, minutes: 60, method: "cash"), null),
        "a promo code for the session of an event" => (Request(Pc1, Plain, method: "balance", promo: "NOPE"), EventSession()),
        "bonus minutes when the zone of the PC has no tariff" => (Request(BarePc, Plain, minutes: 60, tariff: ClubTariff, promo: "MIN30"), null),
        "an unknown payment method" => (Request(Pc1, Plain, minutes: 60, method: "bitcoin"), null),
        "open-ended time of a player with a debt" => (Request(Pc1, Debtor), null),
        "too little money for 1 minute from the balance, after the tier discount" =>
            (Request(Pc1, PoorGold, method: "balance", fromBalance: true), null),
        _ => throw new ArgumentOutOfRangeException(nameof(rule), rule)
    };

    [Theory]
    [InlineData("the PC is not approved", "device_not_approved")]
    [InlineData("the event is over", "event_over")]
    [InlineData("the package does not exist", "package_not_found")]
    [InlineData("the tariff does not exist", "tariff_not_found")]
    [InlineData("the zone has no tariff and the club has no default tariff", "no_tariff")]
    [InlineData("a promo code for the session of an event", "promo_free_time")]
    [InlineData("bonus minutes when the zone of the PC has no tariff", "promo_no_tariff")]
    [InlineData("an unknown payment method", "bad_payment_method")]
    [InlineData("open-ended time of a player with a debt", "player_has_debt 20")]
    [InlineData("too little money for 1 minute from the balance, after the tier discount", "insufficient_balance 0.67|0.1|0")]
    public async Task The_quote_and_the_start_refuse_with_the_same_error(string rule, string expected)
    {
        var (request, service) = RefusalCase(rule);
        Assert.Equal((expected, expected), await QuoteAndStartAsync(request, service));
    }

    [Fact]
    public async Task The_deposit_of_a_check_in_quote_counts_as_balance_in_the_refusal()
    {
        await using var db = _testDb.NewContext();
        var quote = await Cashier(db).QuoteStartAsync(Request(Pc1, PoorGold, method: "balance", fromBalance: true), deposit: 0.20m);
        // 1 minute at 45/h less 10 % costs 0.67; the balance is 0.10 plus the deposit 0.20
        Assert.Equal("insufficient_balance 0.67|0.30|0", Outcome(quote.Error));
    }

    // ===== The three intended differences of the quote =====

    [Fact]
    public async Task The_quote_needs_no_reason_and_the_start_does()
    {
        // Free time by a manager without a reason: the quote shows it, the start asks for the reason
        var free = Request(Pc1, Plain, minutes: 60, method: "free");
        Assert.Equal(("ok", "reason_required"), await QuoteAndStartAsync(free, Manager));
        await using (var db = _testDb.NewContext())
        {
            var quote = (await Manager(db).QuoteStartAsync(free)).Value!;
            Assert.Equal((PaymentMethods.Free, true, 0m, 45m), (quote.PaymentMethod, quote.Free, quote.Price, quote.ListPrice));
        }

        // A session into the hold of a later reservation, overridden by a manager without a reason
        var overrun = Request(Later, minutes: 60, method: "cash", overrideReservation: true);
        Assert.Equal(("ok", "reason_required"), await QuoteAndStartAsync(overrun, Manager));
        await using (var db = _testDb.NewContext())
        {
            var later = await db.Reservations.AsNoTracking().SingleAsync(r => r.DeviceId == Later);
            Assert.Equal(later.Id, (await Manager(db).QuoteStartAsync(overrun)).Value!.OverrunReservationId);
        }

        // A cashier may not give free time: the quote refuses it like the start
        Assert.Equal(("free_needs_manager", "free_needs_manager"),
            await QuoteAndStartAsync(Request(Pc1, Plain, minutes: 60, method: "free", reason: "Турнір")));
    }

    [Fact]
    public async Task The_quote_names_the_kind_of_start_and_the_discount()
    {
        await using var db = _testDb.NewContext();
        var ev = (await EventSession()(db).QuoteStartAsync(Request(Pc1, Plain, method: "balance"))).Value!;
        Assert.Equal(("event", 40m, (string?)null, (DateTimeOffset?)Local(0, 12)), (ev.Kind, ev.Price, ev.DiscountKind, ev.EndUtc));

        var tier = (await Cashier(db).QuoteStartAsync(Request(Pc1, Gold, minutes: 60))).Value!;
        Assert.Equal(("minutes", "tier", "Gold", 10m), (tier.Kind, tier.DiscountKind, tier.DiscountName, tier.DiscountPercent));
        Assert.Equal((45m, 4.50m, 40.50m), (tier.ListPrice, tier.Discount, tier.Price));
    }

    // ===== The rows a start writes (stored data) =====

    private async Task<(long Ledger, long Audit)> MarkAsync()
    {
        await using var db = _testDb.NewContext();
        return (await db.Ledger.MaxAsync(l => (long?)l.Id) ?? 0, await db.AuditLog.MaxAsync(a => (long?)a.Id) ?? 0);
    }

    private static string Num(decimal? value) => value?.ToString(CultureInfo.InvariantCulture) ?? "-";

    /// <summary>The ledger rows, then the audit rows, written after the mark, in the order of writing.</summary>
    private async Task<string> RowsSinceAsync((long Ledger, long Audit) mark, Guid sessionId)
    {
        await using var db = _testDb.NewContext();
        var text = new StringBuilder();
        foreach (var l in await db.Ledger.AsNoTracking().Where(l => l.Id > mark.Ledger).OrderBy(l => l.Id).ToListAsync())
            text.AppendJoin(" | ", "ledger", l.Type, l.Method, Num(l.Amount), Num(l.BalanceDelta), Num(l.BonusDelta), Num(l.DeskAmount),
                Num(l.HappyHourAmount), l.Description, l.MessageKey, l.MessageArgs).Append('\n');
        foreach (var a in await db.AuditLog.AsNoTracking().Where(a => a.Id > mark.Audit).OrderBy(a => a.Id).ToListAsync())
            text.AppendJoin(" | ", "audit", a.Action, a.TargetType, a.TargetId, a.Summary, a.MessageKey, a.MessageArgs, a.DetailsJson).Append('\n');
        return text.ToString().Replace(sessionId.ToString(), "{session}");
    }

    /// <summary>Starts the session and returns the rows it wrote.</summary>
    private async Task<string> StartRowsAsync(StartSessionRequest request, Func<CmsDbContext, SessionService>? service = null)
    {
        var mark = await MarkAsync();
        await using var db = _testDb.NewContext();
        var started = await (service ?? Cashier)(db).StartAsync(request);
        Assert.True(started.Ok, started.Error?.Message);
        var rows = await RowsSinceAsync(mark, started.Value!.Id);
        _output.WriteLine(rows);
        return rows;
    }

    private static string Rows(string expected) => expected.ReplaceLineEndings("\n").Trim() + "\n";

    [Fact]
    public async Task Prepaid_minutes_with_the_discount_of_the_tier_write_these_rows()
    {
        Assert.Equal(Rows("""
            ledger | session_charge | balance | 40.5 | -40.5 | 0 | 0 | - | Сесія на STD-01 (60 хв, Стандарт) — 40.50 ₴ (знижка Gold 10%: -4.50 ₴) | l.session+l.p.discount_tier | {"host":"STD-01","minutes":60,"tariff":"Стандарт","amount":40.5,"tier":"Gold","code":null,"percent":10,"discount":4.5}
            audit | session.started | session | {session} | Session on STD-01 for @gold: 60 min, 40.50 ₴ from the balance, tier Gold -10% (4.50 ₴ off 45.00 ₴) | a.session.started+a.p.paid+a.p.discount | {"host":"STD-01","player":"gold","kind":"minutes","minutes":60,"package":null,"eventId":null,"endUtc":"2026-11-23T09:00:00+00:00","price":40.5,"method":"balance","percent":10,"discount":4.5,"promo":null,"promoBonus":0} | {"hostname":"STD-01","deviceId":"00000000-0000-0000-0000-000000000401","tariff":"Стандарт","package":null,"minutes":60,"cost":40.5,"prepaid":true,"player":"gold","paymentMethod":"balance","endUtc":"2026-11-23T09:00:00+00:00","cutoffUtc":null,"limitToBalance":false,"balanceEndUtc":null,"eventId":null,"tier":"Gold","discountPercent":10,"discount":4.5,"promo":null,"promoBonus":0}
            """), await StartRowsAsync(Request(Pc1, Gold, minutes: 60)));
    }

    [Fact]
    public async Task A_package_with_a_percent_code_writes_the_promo_use_first()
    {
        Assert.Equal(Rows("""
            ledger | promo_use | none | 30 | 0 | 0 | 0 | - | Промокод PCT20: знижка 20% на час ПК (STD-01) -30.00 ₴ | l.promo_percent+l.p.on_host+l.p.minus | {"code":"PCT20","percent":20,"host":"STD-01","discount":30}
            ledger | package_purchase | balance | 120 | -120 | 0 | 0 | - | Пакет «3 години» на STD-01 — 120.00 ₴ (знижка промокод PCT20 20%: -30.00 ₴) | l.package+l.p.discount_promo | {"package":"3 години","host":"STD-01","amount":120,"tier":null,"code":"PCT20","percent":20,"discount":30}
            audit | promo.redeemed | promo_code | 1 | Promo code PCT20 used for @gold at the session start on STD-01: -20% on PC time (-30.00 ₴) | a.promo.redeemed |  | {"code":"PCT20","kind":"percent","value":20,"bonus":0,"discount":30,"sessionId":"{session}","player":"gold","device":"STD-01"}
            audit | session.started | session | {session} | Session on STD-01 for @gold: package '3 години' until 13:00, 120.00 ₴ from the balance, promo PCT20 -20% (30.00 ₴ off 150.00 ₴) | a.session.started+a.p.paid+a.p.discount | {"host":"STD-01","player":"gold","kind":"package","minutes":180,"package":"3 години","eventId":null,"endUtc":"2026-11-23T11:00:00+00:00","price":120,"method":"balance","percent":20,"discount":30,"promo":"PCT20","promoBonus":0} | {"hostname":"STD-01","deviceId":"00000000-0000-0000-0000-000000000401","tariff":"Стандарт","package":"3 години","minutes":180,"cost":120,"prepaid":true,"player":"gold","paymentMethod":"balance","endUtc":"2026-11-23T11:00:00+00:00","cutoffUtc":null,"limitToBalance":false,"balanceEndUtc":null,"eventId":null,"tier":"Gold","discountPercent":20,"discount":30,"promo":"PCT20","promoBonus":0}
            """), await StartRowsAsync(Request(Pc1, Gold, package: Pack3h, method: "balance", promo: "PCT20")));
    }

    [Fact]
    public async Task The_session_of_a_paid_event_writes_these_rows()
    {
        Assert.Equal(Rows("""
            ledger | session_charge | balance | 40 | -40 | 0 | 0 | - | Подія №7 на STD-01 (до 12:00) — 40.00 ₴ | l.event_session | {"eventId":7,"host":"STD-01","until":"12:00","amount":40}
            audit | session.started | session | {session} | Session on STD-01 for @plain: event #7 until 12:00, 40.00 ₴ from the balance | a.session.started+a.p.paid | {"host":"STD-01","player":"plain","kind":"event","minutes":120,"package":null,"eventId":7,"endUtc":"2026-11-23T10:00:00+00:00","price":40,"method":"balance","percent":0,"discount":0,"promo":null,"promoBonus":0} | {"hostname":"STD-01","deviceId":"00000000-0000-0000-0000-000000000401","tariff":"Стандарт","package":null,"minutes":120,"cost":40,"prepaid":true,"player":"plain","paymentMethod":"balance","endUtc":"2026-11-23T10:00:00+00:00","cutoffUtc":null,"limitToBalance":false,"balanceEndUtc":null,"eventId":7,"tier":null,"discountPercent":0,"discount":0,"promo":null,"promoBonus":0}
            """), await StartRowsAsync(Request(Pc1, Plain, method: "balance"), EventSession()));
    }

    [Fact]
    public async Task Time_from_the_balance_writes_no_ledger_row()
    {
        Assert.Equal(Rows("""
            audit | session.started | session | {session} | Session on STD-01 for @plain: from the balance, until about 12:13 | a.session.started | {"host":"STD-01","player":"plain","kind":"balance","minutes":null,"package":null,"eventId":null,"endUtc":"2026-11-23T10:13:00+00:00","price":0,"method":null,"percent":0,"discount":0,"promo":null,"promoBonus":0} | {"hostname":"STD-01","deviceId":"00000000-0000-0000-0000-000000000401","tariff":"Стандарт","package":null,"minutes":null,"cost":0,"prepaid":false,"player":"plain","paymentMethod":null,"endUtc":null,"cutoffUtc":null,"limitToBalance":true,"balanceEndUtc":"2026-11-23T10:13:00+00:00","eventId":null,"tier":null,"discountPercent":0,"discount":0,"promo":null,"promoBonus":0}
            """), await StartRowsAsync(Request(Pc1, Plain, method: "balance", fromBalance: true)));
    }

    [Fact]
    public async Task Open_ended_time_of_a_tier_player_names_the_percent_without_an_amount()
    {
        Assert.Equal(Rows("""
            audit | session.started | session | {session} | Session on STD-01 for @gold: open-ended, tier Gold -10% | a.session.started+a.p.discount | {"host":"STD-01","player":"gold","kind":"open","minutes":null,"package":null,"eventId":null,"endUtc":null,"price":0,"method":null,"percent":10,"discount":0,"promo":null,"promoBonus":0} | {"hostname":"STD-01","deviceId":"00000000-0000-0000-0000-000000000401","tariff":"Стандарт","package":null,"minutes":null,"cost":0,"prepaid":false,"player":"gold","paymentMethod":null,"endUtc":null,"cutoffUtc":null,"limitToBalance":false,"balanceEndUtc":null,"eventId":null,"tier":"Gold","discountPercent":10,"discount":0,"promo":null,"promoBonus":0}
            """), await StartRowsAsync(Request(Pc1, Gold)));
    }

    [Fact]
    public async Task Free_time_with_a_reason_writes_the_free_time_row()
    {
        Assert.Equal(Rows("""
            audit | session.started | session | {session} | Session on STD-01 for @plain: 60 min | a.session.started | {"host":"STD-01","player":"plain","kind":"minutes","minutes":60,"package":null,"eventId":null,"endUtc":"2026-11-23T09:00:00+00:00","price":0,"method":"free","percent":0,"discount":0,"promo":null,"promoBonus":0} | {"hostname":"STD-01","deviceId":"00000000-0000-0000-0000-000000000401","tariff":"Стандарт","package":null,"minutes":60,"cost":0,"prepaid":true,"player":"plain","paymentMethod":"free","endUtc":"2026-11-23T09:00:00+00:00","cutoffUtc":null,"limitToBalance":false,"balanceEndUtc":null,"eventId":null,"tier":null,"discountPercent":0,"discount":0,"promo":null,"promoBonus":0}
            audit | session.free_time | session | {session} | Free time on STD-01: 60 min, worth 45.00 ₴: Переможець турніру | a.session.free_time+a.p.reason | {"host":"STD-01","minutes":60,"package":null,"value":45,"reason":"Переможець турніру"} | {"hostname":"STD-01","minutes":60,"package":null,"value":45,"reason":"Переможець турніру","player":"plain"}
            """), await StartRowsAsync(Request(Pc1, Plain, minutes: 60, method: "free", reason: "Переможець турніру"), Manager));
    }

    [Fact]
    public async Task A_package_that_costs_nothing_writes_the_free_time_row_with_price_0()
    {
        Assert.Equal(Rows("""
            audit | session.started | session | {session} | Session on STD-01 for a guest: package 'Нуль' until 11:00 | a.session.started | {"host":"STD-01","player":null,"kind":"package","minutes":60,"package":"Нуль","eventId":null,"endUtc":"2026-11-23T09:00:00+00:00","price":0,"method":"cash","percent":0,"discount":0,"promo":null,"promoBonus":0} | {"hostname":"STD-01","deviceId":"00000000-0000-0000-0000-000000000401","tariff":"Стандарт","package":"Нуль","minutes":60,"cost":0,"prepaid":true,"player":null,"paymentMethod":"cash","endUtc":"2026-11-23T09:00:00+00:00","cutoffUtc":null,"limitToBalance":false,"balanceEndUtc":null,"eventId":null,"tier":null,"discountPercent":0,"discount":0,"promo":null,"promoBonus":0}
            audit | session.free_time | session | {session} | Free time on STD-01: package 'Нуль' until 11:00, worth 0.00 ₴ (price 0 ₴) | a.session.free_time+a.p.price_zero | {"host":"STD-01","minutes":60,"package":"Нуль","value":0,"reason":null} | {"hostname":"STD-01","minutes":60,"package":"Нуль","value":0,"reason":null,"player":null}
            """), await StartRowsAsync(Request(Pc1, package: PackZero, method: "cash")));
    }

    [Fact]
    public async Task A_manager_override_of_a_held_pc_and_a_later_reservation_writes_both_audit_rows()
    {
        Assert.Equal(Rows("""
            audit | session.started | session | {session} | Session on STD-HELD for @plain: from the balance, until about 12:13 | a.session.started | {"host":"STD-HELD","player":"plain","kind":"balance","minutes":null,"package":null,"eventId":null,"endUtc":"2026-11-23T10:13:00+00:00","price":0,"method":null,"percent":0,"discount":0,"promo":null,"promoBonus":0} | {"hostname":"STD-HELD","deviceId":"00000000-0000-0000-0000-000000000403","tariff":"Стандарт","package":null,"minutes":null,"cost":0,"prepaid":false,"player":"plain","paymentMethod":null,"endUtc":null,"cutoffUtc":null,"limitToBalance":true,"balanceEndUtc":"2026-11-23T10:13:00+00:00","eventId":null,"tier":null,"discountPercent":0,"discount":0,"promo":null,"promoBonus":0}
            audit | reservation.hold_overridden | reservation | 1 | Hold of reservation #1 (10:10) overridden on STD-HELD: a session for @plain started | a.reservation.hold_overridden |  | {"reservation":1,"device":"STD-HELD","sessionId":"{session}","player":"plain","reservedAt":"2026-11-23T08:10:00+00:00"}
            audit | reservation.overrun_overridden | reservation | 2 | A session on STD-HELD runs into reservation #2 (11:30): until 12:13, the hold begins 11:15; overridden: Турнір о 12:00 | a.overrun.session | {"host":"STD-HELD","reservation":2,"start":"11:30","end":"12:13","limit":"11:15","reason":"Турнір о 12:00"} | {"reservation":2,"device":"STD-HELD","sessionId":"{session}","player":"plain","endUtc":"2026-11-23T10:13:00+00:00","limitUtc":"2026-11-23T09:15:00+00:00","reservedAt":"2026-11-23T09:30:00+00:00","reason":"Турнір о 12:00"}
            """), await StartRowsAsync(
            Request(Held, Plain, method: "balance", fromBalance: true, overrideReservation: true, overrideReason: "Турнір о 12:00"), Manager));
    }

    [Fact]
    public async Task A_bonus_money_code_writes_the_promo_use_before_the_charge()
    {
        Assert.Equal(Rows("""
            ledger | promo_use | none | 25 | 0 | 25 | 0 | - | Промокод BONUS25: +25.00 ₴ бонусу | l.promo_money | {"code":"BONUS25","bonus":25}
            ledger | session_charge | balance | 45 | -20 | -25 | 0 | - | Сесія на STD-01 (60 хв, Стандарт) — 45.00 ₴ | l.session | {"host":"STD-01","minutes":60,"tariff":"Стандарт","amount":45}
            audit | promo.redeemed | promo_code | 3 | Promo code BONUS25 used for @plain at the session start on STD-01: +25.00 ₴ bonus | a.promo.redeemed |  | {"code":"BONUS25","kind":"bonus_money","value":25,"bonus":25,"discount":0,"sessionId":"{session}","player":"plain","device":"STD-01"}
            audit | session.started | session | {session} | Session on STD-01 for @plain: 60 min, 45.00 ₴ from the balance, promo BONUS25 +25.00 ₴ bonus | a.session.started+a.p.paid+a.p.promo_bonus | {"host":"STD-01","player":"plain","kind":"minutes","minutes":60,"package":null,"eventId":null,"endUtc":"2026-11-23T09:00:00+00:00","price":45,"method":"balance","percent":0,"discount":0,"promo":"BONUS25","promoBonus":25} | {"hostname":"STD-01","deviceId":"00000000-0000-0000-0000-000000000401","tariff":"Стандарт","package":null,"minutes":60,"cost":45,"prepaid":true,"player":"plain","paymentMethod":"balance","endUtc":"2026-11-23T09:00:00+00:00","cutoffUtc":null,"limitToBalance":false,"balanceEndUtc":null,"eventId":null,"tier":null,"discountPercent":0,"discount":0,"promo":"BONUS25","promoBonus":25}
            """), await StartRowsAsync(Request(Pc1, Plain, minutes: 60, method: "balance", promo: "BONUS25")));
    }
}
