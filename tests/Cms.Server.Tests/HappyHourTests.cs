using System.Net.Http.Json;
using Cms.Server.Analytics;
using Cms.Server.Auth;
using Cms.Server.Billing;
using Cms.Server.Controllers;
using Cms.Server.Data;
using Cms.Server.Repositories;
using Cms.Server.Shifts;
using Microsoft.AspNetCore.Http;
using Microsoft.EntityFrameworkCore;
using Xunit;
using static Cms.Server.Tests.BillingTestKit;

namespace Cms.Server.Tests;

/// <summary>
/// Happy hours (spec area 2): a flag on a time-of-day rule. The rules price it as before; the flag gives the label and
/// the window (PC map, lock screen) and the happy-hour part of the PC time revenue (analytics).
/// Standard here: base 60; Mon-Fri 14-16 happy hour 30; Mon-Thu 08-17 45; every day 17-22 70; every night 22-08 40.
/// </summary>
public sealed class HappyHourTests : IDisposable
{
    private readonly TestDb _testDb = new();
    private readonly ClubClock _clock = Clock(Local(0, 13, 30)); // Monday 13:30
    private readonly Guid _zone, _pc1, _pc2;
    private readonly TariffPricing _pricing;

    public HappyHourTests()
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
        (_pc1, _pc2) = (Guid.NewGuid(), Guid.NewGuid());
        db.Devices.AddRange(
            new DeviceEntity { Id = _pc1, Hostname = "STD-01", DeviceKey = "k1", Status = "approved", ZoneId = _zone },
            new DeviceEntity { Id = _pc2, Hostname = "STD-02", DeviceKey = "k2", Status = "approved", ZoneId = _zone });
        db.SaveChanges();
        _pricing = TariffPricing.From(std.Tariff, std.Rules);
    }

    public void Dispose() => _testDb.Dispose();

    private SessionService Sessions(CmsDbContext db) => new(db, new EfDeviceRepository(db), _clock, new AuditLogger(db, new HttpContextAccessor()));

    [Fact]
    public void The_slices_of_a_happy_hour_rule_carry_the_flag_and_the_price_of_the_rule()
    {
        var slices = TariffCalculator.Slice(_pricing, Local(0, 13, 30), Local(0, 16, 30), Zone);
        Assert.Equal(new[] { (45m, false), (30m, true), (45m, false) }, slices.Select(s => (s.PricePerHour, s.HappyHour)));
        Assert.Equal((Local(0, 14), Local(0, 16)), (slices[1].StartUtc, slices[1].EndUtc));

        // Saturday has no happy hour: the base price
        Assert.DoesNotContain(TariffCalculator.Slice(_pricing, Local(5, 13), Local(5, 17), Zone), s => s.HappyHour);
    }

    [Fact]
    public void The_happy_hour_of_now_or_the_next_one_today_is_found()
    {
        var next = HappyHours.Find(_pricing, Local(0, 13, 30), Zone);
        Assert.NotNull(next);
        Assert.Equal((false, "Happy hour", "14:00", "16:00", 30m, 45m), (next!.Active, next.Name, next.Start, next.End, next.PricePerHour, next.NormalPricePerHour));
        Assert.Equal((Local(0, 14), Local(0, 16)), (next.FromUtc, next.UntilUtc));

        var now = HappyHours.Find(_pricing, Local(0, 15, 10), Zone);
        Assert.True(now!.Active);
        Assert.Equal(Local(0, 16), now.UntilUtc);

        // Friday evening: the next happy hour is on Monday, more than a day away
        Assert.Null(HappyHours.Find(_pricing, Local(4, 18), Zone));
        // A tariff without a happy-hour rule
        Assert.Null(HappyHours.Find(TariffPricing.From(new TariffEntity { Id = Guid.NewGuid(), PricePerHour = 60m }, Array.Empty<TariffRuleEntity>()), Local(0, 15), Zone));
    }

    [Fact]
    public void The_happy_hour_part_of_a_charge_follows_the_list_price_of_its_slices()
    {
        var quote = TariffCalculator.QuoteFixed(_pricing, Local(0, 13, 30), 60, Zone); // 30 min at 45 + 30 min at 30 = 37.50
        Assert.Equal(37.5m, quote.Total);
        Assert.Equal(15m, HappyHours.Part(quote, 37.5m));
        Assert.Equal(12m, HappyHours.Part(quote, 30m)); // a 20 % discount scales the part
        Assert.Null(HappyHours.PartOrNull(TariffCalculator.QuoteFixed(_pricing, Local(0, 10), 60, Zone), 45m));
    }

    [Fact]
    public async Task Prepaid_extended_and_open_ended_time_write_the_happy_hour_part_and_the_analytics_split_it()
    {
        var player = new UserEntity { Id = Guid.NewGuid(), Username = "hh", DisplayName = "HH" };
        await using (var db = _testDb.NewContext())
        {
            db.Users.Add(player);
            await db.SaveChangesAsync();
            await Wallet.CreditAsync(db, player.Id, 500m);
            await Ledger.AppendAsync(db, new LedgerEntryEntity { UserId = player.Id, Type = LedgerTypes.TopUp, Method = PaymentMethods.None, Amount = 500m, BalanceDelta = 500m },
                null, _clock.UtcNow.AddHours(-1));
        }

        SessionEntity prepaid, open;
        await using (var db = _testDb.NewContext())
        {
            // 13:30-14:30 prepaid: 22.50 + 15.00 (happy)
            prepaid = (await Sessions(db).StartAsync(new StartSessionRequest(_pc1, null, player.Id, 60, PaymentMethod: "balance"))).Value!;
            // 14:30-15:00 extension: all happy (15.00)
            Assert.True((await Sessions(db).ExtendAsync(prepaid.Id, new ExtendSessionRequest(30))).Ok);
            // A guest, open-ended from 13:30, ends at 16:30: 30 min 45 + 2 h 30 + 30 min 45 = 105.00, of it 60.00 happy
            open = (await Sessions(db).StartAsync(new StartSessionRequest(_pc2, null, null, null))).Value!;
        }
        _clock.Time().UtcNow = Local(0, 16, 30);
        await using (var db = _testDb.NewContext())
            Assert.True((await Sessions(db).EndAsync(open.Id, new EndSessionRequest(PaymentMethod: "cash"))).Ok);

        await using var check = _testDb.NewContext();
        var time = await check.Ledger.AsNoTracking().Where(l => l.Type == LedgerTypes.SessionCharge).OrderBy(l => l.Id).ToListAsync();
        Assert.Equal(new decimal?[] { 15m, 15m, 60m }, time.Select(r => r.HappyHourAmount));
        Assert.Equal(new[] { 37.5m, 15m, 105m }, time.Select(r => r.Amount));
        var totals = LedgerTotals.Of(await check.Ledger.AsNoTracking().ToListAsync());
        Assert.Equal(90m, totals.HappyHourTime);

        _clock.Time().UtcNow = Local(0, 16, 31); // the period of today ends now: the row of 16:30 is inside
        var report = await AnalyticsService.BuildAsync(check, AnalyticsPeriod.Resolve("today", null, null, _clock)!, _clock);
        Assert.Equal((90m, 57.1m), (report.HappyHour.Time, report.HappyHour.Share)); // 90 of 157.50
        var rule = Assert.Single(report.HappyHour.Rules);
        Assert.Equal(("Happy hour", "14:00", "16:00", 30m), (rule.Name, rule.Start, rule.End, rule.PricePerHour));
        Assert.Equal(new[] { 1, 2, 3, 4, 5 }, rule.Days);
        var csv = System.Text.Encoding.UTF8.GetString(AnalyticsCsv.Build(report, await check.CurrencyAsync(), "en", null));
        Assert.Contains("Of it PC time in happy hours", csv);
    }
}

/// <summary>The happy hour in the tariff API, in the quote and in the lock screen data (login offers).</summary>
public sealed class HappyHourApiTests : ApiTestBase, IClassFixture<CmsFactory>
{
    public HappyHourApiTests(CmsFactory factory) : base(factory) { }

    [Fact]
    public async Task A_rule_marked_as_happy_hour_shows_in_the_tariffs_the_quote_and_the_login_offers()
    {
        var owner = await _factory.LoginOwnerAsync();
        var zone = (await JsonAsync(await owner.PostAsJsonAsync("/api/zones", new { name = "HH " + Guid.NewGuid().ToString("N")[..6] }))).GetProperty("id").GetString()!;
        var rules = new[] { new { name = "All-day happy hour", days = new[] { 1, 2, 3, 4, 5, 6, 7 }, start = "00:00", end = "24:00", pricePerHour = 25m, happyHour = true } };
        var tariff = await JsonAsync(await owner.PostAsJsonAsync("/api/tariffs", new { name = "HH tariff", pricePerHour = 60m, zoneId = zone, rules }));
        Assert.True(tariff.GetProperty("rules")[0].GetProperty("happyHour").GetBoolean());
        var happy = tariff.GetProperty("happyHour");
        Assert.True(happy.GetProperty("active").GetBoolean());
        Assert.Equal(("All-day happy hour", 25m), (happy.GetProperty("name").GetString(), Dec(happy, "pricePerHour")));

        var quote = await JsonAsync(await owner.PostAsJsonAsync("/api/tariffs/quote", new { minutes = 60, tariffId = tariff.GetProperty("id").GetString() }));
        Assert.All(quote.GetProperty("slices").EnumerateArray(), s => Assert.True(s.GetProperty("happyHour").GetBoolean()));

        var pc = await TestPc.AddAsync(_factory, Guid.Parse(zone));
        var offers = await JsonAsync(await pc.GetAsync($"/api/devices/{pc.Id}/login-offers"));
        var offer = offers.GetProperty("tariff");
        Assert.Equal(25m, Dec(offer, "pricePerHourNow"));
        Assert.True(offer.GetProperty("happyHour").GetProperty("active").GetBoolean());
        Assert.Equal("24:00", offer.GetProperty("happyHour").GetProperty("end").GetString());
    }
}
