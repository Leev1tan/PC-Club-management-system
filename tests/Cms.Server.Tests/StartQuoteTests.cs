using Cms.Server.Auth;
using Cms.Server.Billing;
using Cms.Server.Controllers;
using Cms.Server.Data;
using Cms.Server.Repositories;
using Cms.Server.Reservations;
using Microsoft.AspNetCore.Http;
using Microsoft.EntityFrameworkCore;
using Xunit;
using static Cms.Server.Tests.BillingTestKit;

namespace Cms.Server.Tests;

/// <summary>
/// The price before the start (UX review open 1): the quote of a start or a check-in runs the same pricing code as the
/// start itself and changes nothing. Monday 13:30 (UTC+2): Standard 45/h until 14:00, happy hour 30/h 14-16.
/// </summary>
public sealed class StartQuoteTests : IDisposable
{
    private readonly TestDb _testDb = new();
    private readonly ClubClock _clock = Clock(Local(0, 13, 30));
    private readonly Guid _zone, _pc1, _pc2, _package;
    private const string Monday = "2026-11-23";

    public StartQuoteTests()
    {
        using var db = _testDb.NewContext();
        _zone = Guid.NewGuid();
        db.Zones.Add(new ZoneEntity { Id = _zone, Name = "Standard" });
        var std = Standard(_zone);
        std.Tariff.IsDefault = true;
        foreach (var r in std.Rules) r.SortOrder++;
        var happy = Rule(std.Tariff, 0, "Happy hour", MonThu | 16, 14 * 60, 16 * 60, 30m);
        happy.IsHappyHour = true;
        std.Rules.Insert(0, happy);
        db.Tariffs.Add(std.Tariff);
        db.TariffRules.AddRange(std.Rules);
        _package = Guid.NewGuid();
        db.Packages.Add(new PackageEntity { Id = _package, Name = "3 години", ZoneId = _zone, Price = 150m, DurationMinutes = 180 });
        DeviceEntity Pc(string name) => new() { Id = Guid.NewGuid(), Hostname = name, DeviceKey = "k-" + name, Status = "approved", ZoneId = _zone };
        var pcs = new[] { Pc("STD-01"), Pc("STD-02") };
        (_pc1, _pc2) = (pcs[0].Id, pcs[1].Id);
        db.Devices.AddRange(pcs);
        db.SaveChanges();
    }

    public void Dispose() => _testDb.Dispose();

    private void At(DateTimeOffset utc) => _clock.Time().UtcNow = utc;

    private SessionService Sessions(CmsDbContext db) => new(db, new EfDeviceRepository(db), _clock, new AuditLogger(db, new HttpContextAccessor()));

    private ReservationService Reservations(CmsDbContext db) =>
        new(db, new EfDeviceRepository(db), _clock, new AuditLogger(db, new HttpContextAccessor()), new StaffActor(null, "cashier"));

    private async Task<UserEntity> PlayerAsync(decimal balance, decimal bonus = 0m)
    {
        await using var db = _testDb.NewContext();
        var user = new UserEntity { Id = Guid.NewGuid(), Username = "p" + Guid.NewGuid().ToString("N")[..8], DisplayName = "Тарас" };
        db.Users.Add(user);
        await db.SaveChangesAsync();
        await Wallet.CreditAsync(db, user.Id, balance, bonus);
        await Ledger.AppendAsync(db, new LedgerEntryEntity
        {
            UserId = user.Id, Type = LedgerTypes.TopUp, Method = PaymentMethods.None, Amount = balance + bonus, BalanceDelta = balance, BonusDelta = bonus
        }, null, _clock.UtcNow.AddDays(-1));
        return user;
    }

    private async Task<(decimal Balance, decimal Bonus)> BalancesAsync(Guid user)
    {
        await using var db = _testDb.NewContext();
        var u = await db.Users.AsNoTracking().SingleAsync(x => x.Id == user);
        return (u.Balance, u.BonusPoints);
    }

    private async Task<(int Sessions, int Ledger, int Audit, int PromoUses)> CountsAsync()
    {
        await using var db = _testDb.NewContext();
        return (await db.Sessions.CountAsync(), await db.Ledger.CountAsync(), await db.AuditLog.CountAsync(), await db.PromoRedemptions.CountAsync());
    }

    [Fact]
    public async Task The_quote_of_a_start_is_the_price_the_start_takes_and_changes_nothing()
    {
        await using (var db = _testDb.NewContext())
            Assert.True((await PromoCodes.CreateAsync(db, new PromoCodeInput("PCT20", PromoKinds.Percent, 20m), "manager", _clock.UtcNow)).Ok);
        var player = await PlayerAsync(100m, 10m);
        var request = new StartSessionRequest(_pc1, null, player.Id, 60, PaymentMethod: PaymentMethods.Balance, PromoCode: "pct20");
        var before = await CountsAsync();

        StartQuote quote;
        await using (var db = _testDb.NewContext())
        {
            var result = await Sessions(db).QuoteStartAsync(request);
            Assert.True(result.Ok, result.Error?.Message);
            quote = result.Value!;
        }
        // 13:30-14:00 at 45 = 22.50, 14:00-14:30 happy hour at 30 = 15.00; the code takes 20 %
        Assert.Equal(("minutes", 60, 37.50m), (quote.Kind, quote.Minutes, quote.ListPrice));
        Assert.Equal((7.50m, 20m, "promo", "PCT20"), (quote.Discount, quote.DiscountPercent, quote.DiscountKind, quote.DiscountName));
        Assert.Equal(30.00m, quote.Price);
        Assert.Equal((10m, 20m, 0m, false), (quote.FromBonus, quote.FromBalance, quote.AtDesk, quote.Insufficient));
        Assert.Equal((100m, 10m, 80m, 0m), (quote.BalanceBefore, quote.BonusBefore, quote.BalanceAfter, quote.BonusAfter));
        Assert.Equal(Local(0, 14, 30), quote.EndUtc);
        Assert.Equal(2, quote.Slices.Count);
        Assert.True(quote.HappyHourAmount > 0);
        Assert.Equal(before, await CountsAsync()); // a quote writes nothing: no session, ledger, audit or promo use

        SessionEntity session;
        await using (var db = _testDb.NewContext())
        {
            var started = await Sessions(db).StartAsync(request);
            Assert.True(started.Ok, started.Error?.Message);
            session = started.Value!;
        }
        Assert.Equal(quote.Price, session.TotalCost);
        Assert.Equal(quote.EndUtc, session.EndUtc);
        Assert.Equal((quote.BalanceAfter!.Value, quote.BonusAfter!.Value), await BalancesAsync(player.Id));
        await using (var db = _testDb.NewContext())
        {
            var charge = await db.Ledger.AsNoTracking().SingleAsync(l => l.SessionId == session.Id && l.Type == LedgerTypes.SessionCharge);
            Assert.Equal(quote.HappyHourAmount, charge.HappyHourAmount);
        }
    }

    [Fact]
    public async Task Packages_guests_open_time_and_a_low_balance_are_quoted_like_the_start()
    {
        await using var db = _testDb.NewContext();
        var service = Sessions(db);

        // A guest pays a package at the desk
        var guest = (await service.QuoteStartAsync(new StartSessionRequest(_pc1, null, null, null, _package, PaymentMethods.Cash))).Value!;
        Assert.Equal(("package", "3 години", 150m, 150m), (guest.Kind, guest.PackageName, guest.Price, guest.AtDesk));
        Assert.Equal(Local(0, 16, 30), guest.EndUtc);
        Assert.Null(guest.BalanceBefore);

        // A player with too little money: the quote says so, the start refuses
        var poor = await PlayerAsync(100m);
        var request = new StartSessionRequest(_pc1, null, poor.Id, null, _package, PaymentMethods.Balance);
        var low = (await service.QuoteStartAsync(request)).Value!;
        Assert.True(low.Insufficient);
        Assert.Equal(100m, low.BalanceBefore);
        Assert.Equal("insufficient_balance", (await service.StartAsync(request)).Error!.Code);

        // Open-ended time: nothing to pay now, the price per hour of now
        var open = (await service.QuoteStartAsync(new StartSessionRequest(_pc2, null, poor.Id, null))).Value!;
        Assert.Equal(("open", 0m, 45m), (open.Kind, open.Price, open.PricePerHourNow));
        Assert.Null(open.EndUtc);

        // Time from the balance: open-ended, the end when the balance is used up (45/h then 30/h: 100 lasts past 16:00)
        var balance = (await service.QuoteStartAsync(new StartSessionRequest(_pc2, null, poor.Id, null, PaymentMethod: PaymentMethods.Balance, LimitToBalance: true))).Value!;
        Assert.Equal("balance", balance.Kind);
        Assert.True(balance.EndUtc > Local(0, 16));
    }

    [Fact]
    public async Task The_check_in_quote_applies_the_deposit_and_shows_the_balance_after()
    {
        var player = await PlayerAsync(100m);
        ReservationEntity r;
        await using (var db = _testDb.NewContext())
            r = (await Reservations(db).CreateAsync(new CreateReservationRequest(_pc1, null, Monday, "14:00", 60, player.Id, Deposit: 40m))).Value!;
        Assert.Equal(60m, (await BalancesAsync(player.Id)).Balance);

        At(Local(0, 13, 50));
        StartQuote quote;
        await using (var db = _testDb.NewContext())
        {
            var result = await Reservations(db).QuoteCheckInAsync(r.Id, new CheckInRequest(Minutes: 60, PaymentMethod: PaymentMethods.Balance));
            Assert.True(result.Ok, result.Error?.Message);
            quote = result.Value!;
        }
        // 13:50-14:00 at 45 = 7.50, 14:00-14:50 at 30 = 25.00; the deposit goes back onto the balance first
        Assert.Equal((32.50m, 40m), (quote.Price, quote.Deposit));
        Assert.Equal((60m, 32.50m, 67.50m), (quote.BalanceBefore, quote.FromBalance, quote.BalanceAfter));
        Assert.Equal(_pc1, quote.DeviceId);
        Assert.Equal(DepositStatuses.Held, (await GetAsync(r.Id)).DepositStatus); // nothing changed

        await using (var db = _testDb.NewContext())
        {
            var checkedIn = await Reservations(db).CheckInAsync(r.Id, new CheckInRequest(Minutes: 60, PaymentMethod: PaymentMethods.Balance));
            Assert.True(checkedIn.Ok, checkedIn.Error?.Message);
            Assert.Equal(quote.Price, checkedIn.Value.Session.TotalCost);
        }
        Assert.Equal(quote.BalanceAfter, (await BalancesAsync(player.Id)).Balance);
    }

    [Fact]
    public async Task The_quote_refuses_what_the_start_refuses()
    {
        var player = await PlayerAsync(100m);
        await using (var db = _testDb.NewContext())
            Assert.True((await Reservations(db).CreateAsync(new CreateReservationRequest(_pc1, null, Monday, "13:40", 60, player.Id))).Ok);
        await using var db2 = _testDb.NewContext();
        var service = Sessions(db2);
        Assert.Equal("pc_reserved", (await service.QuoteStartAsync(new StartSessionRequest(_pc1, null, null, 60, PaymentMethod: PaymentMethods.Cash))).Error!.Code);
        Assert.Equal("promo_not_found", (await service.QuoteStartAsync(new StartSessionRequest(_pc2, null, player.Id, 60, PromoCode: "NOPE"))).Error!.Code);
        Assert.Equal("user_not_found", (await service.QuoteStartAsync(new StartSessionRequest(_pc2, null, Guid.NewGuid(), 60))).Error!.Code);
    }

    private async Task<ReservationEntity> GetAsync(long id)
    {
        await using var db = _testDb.NewContext();
        return await db.Reservations.AsNoTracking().SingleAsync(x => x.Id == id);
    }
}
