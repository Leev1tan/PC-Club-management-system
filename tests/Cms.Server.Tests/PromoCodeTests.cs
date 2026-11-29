using System.Net;
using System.Net.Http.Json;
using System.Text.Json;
using Cms.Server.Auth;
using Cms.Server.Billing;
using Cms.Server.Controllers;
using Cms.Server.Data;
using Cms.Server.Repositories;
using Cms.Server.Shifts;
using Microsoft.AspNetCore.Http;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using Xunit;
using static Cms.Server.Tests.BillingTestKit;

namespace Cms.Server.Tests;

/// <summary>Promo codes (spec area 2) at the session start, with a fixed club clock (Monday 10:00, UTC+2: Standard 45/h, VIP 90/h).</summary>
public sealed class PromoCodeTests : IDisposable
{
    private readonly TestDb _testDb = new();
    private readonly ClubClock _clock = Clock(Local(0, 10));
    private readonly Guid _std, _vip, _std1, _std2, _vip1;

    public PromoCodeTests()
    {
        using var db = _testDb.NewContext();
        (_std, _vip) = (Guid.NewGuid(), Guid.NewGuid());
        db.Zones.AddRange(new ZoneEntity { Id = _std, Name = "Standard" }, new ZoneEntity { Id = _vip, Name = "VIP", SortOrder = 1 });
        var std = Standard(_std);
        std.Tariff.IsDefault = true;
        var vip = Vip(_vip);
        db.Tariffs.AddRange(std.Tariff, vip.Tariff);
        db.TariffRules.AddRange(std.Rules.Concat(vip.Rules));
        DeviceEntity Pc(string name, Guid zone) => new() { Id = Guid.NewGuid(), Hostname = name, DeviceKey = "k-" + name, Status = "approved", ZoneId = zone };
        var pcs = new[] { Pc("STD-01", _std), Pc("STD-02", _std), Pc("VIP-01", _vip) };
        (_std1, _std2, _vip1) = (pcs[0].Id, pcs[1].Id, pcs[2].Id);
        db.Devices.AddRange(pcs);
        db.SaveChanges();
    }

    public void Dispose() => _testDb.Dispose();

    private SessionService Sessions(CmsDbContext db) => new(db, new EfDeviceRepository(db), _clock, new AuditLogger(db, new HttpContextAccessor()));

    private DateOnly Today => DateOnly.FromDateTime(_clock.ToLocal(_clock.UtcNow).DateTime);

    private async Task<PromoCodeEntity> NewCodeAsync(PromoCodeInput input)
    {
        await using var db = _testDb.NewContext();
        var result = await PromoCodes.CreateAsync(db, input, "manager", _clock.UtcNow);
        Assert.True(result.Ok, result.Error?.Message);
        return result.Value!;
    }

    private async Task<UserEntity> PlayerAsync(decimal balance)
    {
        await using var db = _testDb.NewContext();
        var user = new UserEntity { Id = Guid.NewGuid(), Username = "p" + Guid.NewGuid().ToString("N")[..8], DisplayName = "P" };
        db.Users.Add(user);
        await db.SaveChangesAsync();
        if (balance > 0)
        {
            await Wallet.CreditAsync(db, user.Id, balance);
            await Ledger.AppendAsync(db, new LedgerEntryEntity { UserId = user.Id, Type = LedgerTypes.TopUp, Method = PaymentMethods.None, Amount = balance, BalanceDelta = balance },
                null, _clock.UtcNow.AddDays(-1));
        }
        return user;
    }

    private async Task<BillingResult<SessionEntity>> StartAsync(Guid device, Guid? user, int? minutes, string? code, string? method = null)
    {
        await using var db = _testDb.NewContext();
        return await Sessions(db).StartAsync(new StartSessionRequest(device, null, user, minutes, PaymentMethod: method, PromoCode: code));
    }

    private async Task AssertReconciledAsync()
    {
        await using var db = _testDb.NewContext();
        Assert.Empty(await Ledger.ReconcileAsync(db));
        Assert.True(LedgerTotals.Of(await db.Ledger.AsNoTracking().ToListAsync()).Reconciled);
        Assert.True((await AuditChain.VerifyAsync(db)).Ok);
    }

    [Fact]
    public async Task A_percent_code_lowers_the_price_of_the_session_and_writes_the_ledger_and_the_audit_log()
    {
        await NewCodeAsync(new PromoCodeInput("summer20", PromoKinds.Percent, 20m, MaxUses: 100));
        var player = await PlayerAsync(100m);

        var start = await StartAsync(_std1, player.Id, 60, " Summer20 ");

        Assert.True(start.Ok, start.Error?.Message);
        Assert.Equal(36m, start.Value!.TotalCost); // 45.00 - 20 %
        Assert.Equal(20m, start.Value.DiscountPercent);
        await using var db = _testDb.NewContext();
        var rows = await db.Ledger.AsNoTracking().Where(l => l.UserId == player.Id).OrderBy(l => l.Id).ToListAsync();
        var use = Assert.Single(rows, r => r.Type == LedgerTypes.PromoUse);
        Assert.Equal((0m, 0m, 9m), (use.BalanceDelta, use.BonusDelta, use.Amount));
        Assert.Equal(start.Value.Id, use.SessionId);
        Assert.Contains("SUMMER20", use.Description);
        Assert.Equal(-36m, rows.Single(r => r.Type == LedgerTypes.SessionCharge).BalanceDelta);
        var redemption = Assert.Single(await db.PromoRedemptions.AsNoTracking().ToListAsync());
        Assert.Equal((player.Id, start.Value.Id, use.Id, 9m), (redemption.UserId, redemption.SessionId, redemption.LedgerEntryId, redemption.Discount));
        Assert.Equal(1, (await db.PromoCodes.AsNoTracking().SingleAsync()).UsedCount);
        var audit = await db.AuditLog.AsNoTracking().ToListAsync();
        Assert.Contains(audit, a => a.Action == AuditActions.PromoRedeemed && a.Summary!.Contains("SUMMER20"));
        Assert.Contains(audit, a => a.Action == AuditActions.SessionStarted && a.Summary!.Contains("promo SUMMER20 -20%"));
        await AssertReconciledAsync();
    }

    [Fact]
    public async Task The_percent_of_a_code_applies_to_an_extension_and_to_open_ended_time_at_the_end()
    {
        await NewCodeAsync(new PromoCodeInput("HALF", PromoKinds.Percent, 50m));
        var a = await PlayerAsync(200m);
        var b = await PlayerAsync(200m);

        var prepaid = await StartAsync(_std1, a.Id, 60, "HALF");
        Assert.True(prepaid.Ok, prepaid.Error?.Message);
        await using (var db = _testDb.NewContext())
        {
            var extended = await Sessions(db).ExtendAsync(prepaid.Value!.Id, new ExtendSessionRequest(60));
            Assert.True(extended.Ok, extended.Error?.Message);
            Assert.Equal(45m, extended.Value!.TotalCost); // 22.50 + 22.50
        }

        var open = await StartAsync(_std2, b.Id, null, "half");
        Assert.True(open.Ok, open.Error?.Message);
        _clock.Time().Advance(TimeSpan.FromMinutes(60));
        await using (var db = _testDb.NewContext())
        {
            var ended = await Sessions(db).EndAsync(open.Value!.Id);
            Assert.True(ended.Ok, ended.Error?.Message);
            Assert.Equal(22.5m, ended.Value!.Session.TotalCost);
            // Open-ended time is priced at the end: the use row of the start holds no amount
            Assert.Equal(0m, (await db.Ledger.AsNoTracking().SingleAsync(l => l.UserId == b.Id && l.Type == LedgerTypes.PromoUse)).Amount);
        }
        await AssertReconciledAsync();
    }

    [Fact]
    public async Task A_bonus_money_code_puts_the_bonus_on_the_bonus_balance_before_the_charge()
    {
        await NewCodeAsync(new PromoCodeInput("WELCOME50", PromoKinds.BonusMoney, 50m));
        var player = await PlayerAsync(100m);

        var start = await StartAsync(_std1, player.Id, 60, "WELCOME50");

        Assert.True(start.Ok, start.Error?.Message);
        await using var db = _testDb.NewContext();
        var user = await db.Users.AsNoTracking().SingleAsync(u => u.Id == player.Id);
        Assert.Equal((100m, 5m), (user.Balance, user.BonusPoints)); // the bonus paid the 45.00
        var rows = await db.Ledger.AsNoTracking().Where(l => l.UserId == player.Id).OrderBy(l => l.Id).ToListAsync();
        Assert.Equal(new[] { LedgerTypes.TopUp, LedgerTypes.PromoUse, LedgerTypes.SessionCharge }, rows.Select(r => r.Type));
        Assert.Equal((50m, 50m), (rows[1].BonusDelta, rows[1].Amount));
        Assert.Equal(-45m, rows[2].BonusDelta);
        var totals = LedgerTotals.Of(rows);
        Assert.Equal((1, 50m), (totals.PromoUses, totals.PromoBonus));
        await AssertReconciledAsync();
    }

    [Fact]
    public async Task A_bonus_minutes_code_gives_the_list_price_of_the_minutes_in_its_zone_only()
    {
        await NewCodeAsync(new PromoCodeInput("VIP60", PromoKinds.BonusMinutes, 60m, ZoneId: _vip));
        var player = await PlayerAsync(0m);

        var wrongZone = await StartAsync(_std1, player.Id, null, "VIP60");
        Assert.Equal("promo_other_zone", wrongZone.Error?.Code);
        Assert.Equal(new[] { "VIP" }, wrongZone.Error!.Args);

        var start = await StartAsync(_vip1, player.Id, 60, "VIP60", "balance");
        Assert.True(start.Ok, start.Error?.Message);
        await using var db = _testDb.NewContext();
        var user = await db.Users.AsNoTracking().SingleAsync(u => u.Id == player.Id);
        Assert.Equal((0m, 0m), (user.Balance, user.BonusPoints)); // 60 VIP minutes at 90/h = 90.00 bonus, all spent on the hour
        Assert.Equal(90m, (await db.PromoRedemptions.AsNoTracking().SingleAsync()).Bonus);
        await AssertReconciledAsync();
    }

    [Fact]
    public async Task Bonus_minutes_have_the_price_of_the_zone_tariff_whatever_tariff_the_start_names()
    {
        // A tariff without a zone can be picked on any PC: it must not raise the value of the bonus minutes
        var dear = new TariffEntity { Id = Guid.NewGuid(), Name = "Dear", PricePerHour = 300m };
        await using (var setup = _testDb.NewContext())
        {
            setup.Tariffs.Add(dear);
            await setup.SaveChangesAsync();
        }
        await NewCodeAsync(new PromoCodeInput("MIN60", PromoKinds.BonusMinutes, 60m));
        var player = await PlayerAsync(500m);

        await using var db = _testDb.NewContext();
        var start = await Sessions(db).StartAsync(new StartSessionRequest(_std1, dear.Id, player.Id, 60, PromoCode: "MIN60"));

        Assert.True(start.Ok, start.Error?.Message);
        Assert.Equal(45m, (await db.PromoRedemptions.AsNoTracking().SingleAsync()).Bonus); // 60 Standard minutes at 45/h
        await AssertReconciledAsync();
    }

    [Fact]
    public async Task An_account_uses_a_code_once_and_a_used_up_code_is_refused()
    {
        await NewCodeAsync(new PromoCodeInput("TWICE", PromoKinds.BonusMoney, 10m, MaxUses: 2));
        var a = await PlayerAsync(100m);
        var b = await PlayerAsync(100m);
        var c = await PlayerAsync(100m);

        Assert.True((await StartAsync(_std1, a.Id, 60, "TWICE")).Ok);
        await using (var db = _testDb.NewContext())
            Assert.True((await Sessions(db).EndAsync((await db.Sessions.SingleAsync()).Id)).Ok);
        Assert.Equal("promo_already_used", (await StartAsync(_std1, a.Id, 60, "TWICE")).Error?.Code);
        Assert.True((await StartAsync(_std2, b.Id, 60, "TWICE")).Ok);
        var usedUp = await StartAsync(_vip1, c.Id, 60, "TWICE");
        Assert.Equal("promo_used_up", usedUp.Error?.Code);

        await using var check = _testDb.NewContext();
        Assert.Equal(2, (await check.PromoCodes.AsNoTracking().SingleAsync()).UsedCount);
        Assert.Equal(100m, (await check.Users.AsNoTracking().SingleAsync(u => u.Id == c.Id)).Balance);
        Assert.False(await check.Sessions.AnyAsync(s => s.UserId == c.Id));
        await AssertReconciledAsync();
    }

    [Fact]
    public async Task A_code_that_is_off_out_of_its_days_or_unknown_is_refused_and_nothing_changes()
    {
        await NewCodeAsync(new PromoCodeInput("OFF", PromoKinds.Percent, 10m, Enabled: false));
        await NewCodeAsync(new PromoCodeInput("OLD", PromoKinds.Percent, 10m, ValidTo: Today.AddDays(-1)));
        await NewCodeAsync(new PromoCodeInput("SOON", PromoKinds.Percent, 10m, ValidFrom: Today.AddDays(1)));
        await NewCodeAsync(new PromoCodeInput("TODAY", PromoKinds.Percent, 10m, ValidFrom: Today, ValidTo: Today));
        var player = await PlayerAsync(100m);

        Assert.Equal("promo_disabled", (await StartAsync(_std1, player.Id, 60, "off")).Error?.Code);
        var old = await StartAsync(_std1, player.Id, 60, "OLD");
        Assert.Equal(("promo_expired", Today.AddDays(-1).ToString("yyyy-MM-dd")), (old.Error?.Code, old.Error?.Args.Single()));
        Assert.Equal("promo_not_started", (await StartAsync(_std1, player.Id, 60, "SOON")).Error?.Code);
        Assert.Equal("promo_not_found", (await StartAsync(_std1, player.Id, 60, "NOPE")).Error?.Code);
        Assert.Equal("promo_needs_player", (await StartAsync(_std1, null, 60, "TODAY", "cash")).Error?.Code);

        await using (var db = _testDb.NewContext())
        {
            Assert.False(await db.Sessions.AnyAsync());
            Assert.Equal(1, await db.Ledger.CountAsync());
            Assert.All(await db.PromoCodes.AsNoTracking().ToListAsync(), p => Assert.Equal(0, p.UsedCount));
        }
        Assert.True((await StartAsync(_std1, player.Id, 60, "TODAY")).Ok); // the last valid day counts
    }

    [Fact]
    public async Task A_percent_code_does_not_add_to_a_higher_loyalty_discount()
    {
        await NewCodeAsync(new PromoCodeInput("TEN", PromoKinds.Percent, 10m));
        await NewCodeAsync(new PromoCodeInput("THIRTY", PromoKinds.Percent, 30m));
        await using (var db = _testDb.NewContext())
            await Loyalty.SaveAsync(db, new LoyaltySettings(30, new[] { new LoyaltyTier("Gold", 0m, 0m, 25m) }), "owner", _clock.UtcNow);
        var player = await PlayerAsync(100m);

        var refused = await StartAsync(_std1, player.Id, 60, "TEN");
        Assert.Equal(("promo_not_better", "25"), (refused.Error?.Code, refused.Error?.Args.Single()));

        var start = await StartAsync(_std1, player.Id, 60, "THIRTY");
        Assert.True(start.Ok, start.Error?.Message);
        Assert.Equal((30m, 31.5m), (start.Value!.DiscountPercent, start.Value.TotalCost));
    }

    [Fact]
    public async Task Wrong_values_of_a_new_code_are_refused()
    {
        await using var db = _testDb.NewContext();
        async Task<string?> Code(PromoCodeInput input) => (await PromoCodes.CreateAsync(db, input, "m", _clock.UtcNow)).Error?.Code;
        Assert.Equal("bad_promo", await Code(new PromoCodeInput("ab", PromoKinds.Percent, 10m)));
        Assert.Equal("bad_promo", await Code(new PromoCodeInput("WITH SPACE", PromoKinds.Percent, 10m)));
        Assert.Equal("bad_promo", await Code(new PromoCodeInput("KIND", "cashback", 10m)));
        Assert.Equal("bad_promo", await Code(new PromoCodeInput("PCT", PromoKinds.Percent, 101m)));
        Assert.Equal("bad_promo", await Code(new PromoCodeInput("MIN", PromoKinds.BonusMinutes, 30.5m)));
        Assert.Equal("bad_promo", await Code(new PromoCodeInput("MONEY", PromoKinds.BonusMoney, 0m)));
        Assert.Equal("bad_promo", await Code(new PromoCodeInput("DAYS", PromoKinds.Percent, 10m, Today, Today.AddDays(-1))));
        Assert.Equal("bad_promo", await Code(new PromoCodeInput("USES", PromoKinds.Percent, 10m, MaxUses: 0)));
        Assert.Equal("bad_promo", await Code(new PromoCodeInput("ZONE", PromoKinds.Percent, 10m, ZoneId: Guid.NewGuid())));
        Assert.Null(await Code(new PromoCodeInput("Spring-2026", PromoKinds.Percent, 10m)));
        Assert.Equal("promo_code_exists", await Code(new PromoCodeInput("SPRING-2026", PromoKinds.BonusMoney, 10m)));
    }
}

/// <summary>The promo code API: who may manage codes, the start with a code at the desk, the audit rows.</summary>
public sealed class PromoCodeApiTests : ApiTestBase, IClassFixture<CmsFactory>
{
    public PromoCodeApiTests(CmsFactory factory) : base(factory) { }

    [Fact]
    public async Task The_manager_creates_and_turns_off_a_code_and_the_cashier_applies_it_at_the_start()
    {
        var cashier = await StaffAsync(StaffRoles.Cashier);
        var manager = await StaffAsync(StaffRoles.Manager);
        var code = "API" + Guid.NewGuid().ToString("N")[..8].ToUpperInvariant();
        var body = new { code, kind = "bonus_money", value = 25m, maxUses = 10 };

        Assert.Equal(HttpStatusCode.Forbidden, (await cashier.PostAsJsonAsync("/api/promo-codes", body)).StatusCode);
        Assert.Equal(HttpStatusCode.Forbidden, (await cashier.GetAsync("/api/promo-codes")).StatusCode);
        var created = await JsonAsync(await manager.PostAsJsonAsync("/api/promo-codes", body));
        Assert.Equal(("active", 0), (created.GetProperty("state").GetString(), created.GetProperty("usedCount").GetInt32()));
        var id = created.GetProperty("id").GetInt64();
        var again = await manager.PostAsJsonAsync("/api/promo-codes", body);
        Assert.Equal((HttpStatusCode.Conflict, "promo_code_exists"), (again.StatusCode, await CodeAsync(again)));

        var player = await PlayerAsync(cashier);
        var pc = await AddDeviceAsync(null);
        await using (var scope = _factory.Services.CreateAsyncScope())
        {
            var db = scope.ServiceProvider.GetRequiredService<CmsDbContext>();
            if (!await db.Tariffs.AnyAsync(t => t.IsDefault))
            {
                db.Tariffs.Add(new TariffEntity { Id = Guid.NewGuid(), Name = "Std", PricePerHour = 60m, IsDefault = true });
                await db.SaveChangesAsync();
            }
        }
        var start = await JsonAsync(await cashier.PostAsJsonAsync("/api/sessions",
            new { deviceId = pc, userId = player, durationMinutes = 15, paymentMethod = "cash", promoCode = code.ToLowerInvariant() }));
        var sessionId = start.GetProperty("id").GetString();
        var bonus = await JsonAsync(await cashier.GetAsync($"/api/users/{player}"));
        Assert.Equal(25m, Dec(bonus, "bonusPoints"));

        var uses = await JsonAsync(await manager.GetAsync($"/api/promo-codes/{id}/uses"));
        var use = Assert.Single(uses.EnumerateArray());
        Assert.Equal((sessionId, 25m), (use.GetProperty("sessionId").GetString(), Dec(use, "bonus")));

        var off = await JsonAsync(await manager.PutAsJsonAsync($"/api/promo-codes/{id}", new { enabled = false, maxUses = 10 }));
        Assert.Equal("disabled", off.GetProperty("state").GetString());
        var other = await PlayerAsync(cashier);
        var refused = await cashier.PostAsJsonAsync("/api/sessions",
            new { deviceId = await AddDeviceAsync(null), userId = other, durationMinutes = 15, paymentMethod = "cash", promoCode = code });
        Assert.Equal((HttpStatusCode.Conflict, "promo_disabled"), (refused.StatusCode, await CodeAsync(refused)));

        var audit = await JsonAsync(await (await _factory.LoginOwnerAsync()).GetAsync("/api/audit?take=500&action=promo."));
        var actions = audit.EnumerateArray().Where(a => a.GetProperty("targetId").GetString() == id.ToString())
            .Select(a => a.GetProperty("action").GetString()).ToList();
        Assert.Contains(AuditActions.PromoCreated, actions);
        Assert.Contains(AuditActions.PromoRedeemed, actions);
        Assert.Contains(AuditActions.PromoUpdated, actions);
    }
}

/// <summary>Uses of one promo code at the same moment on PostgreSQL: the use count never passes the limit.</summary>
public sealed class PromoCodeConcurrencyTests : IDisposable
{
    private readonly Lazy<PostgresDb> _db = new(() => new PostgresDb());

    public void Dispose()
    {
        if (_db.IsValueCreated) _db.Value.Dispose();
    }

    [PostgresFact]
    public async Task Two_starts_at_the_same_moment_use_a_one_use_code_once()
    {
        Guid[] pcs;
        Guid[] players;
        await using (var db = _db.Value.NewContext())
        {
            db.Tariffs.Add(new TariffEntity { Id = Guid.NewGuid(), Name = "Std", PricePerHour = 60m, IsDefault = true });
            pcs = Enumerable.Range(1, 6).Select(_ => Guid.NewGuid()).ToArray();
            db.Devices.AddRange(pcs.Select((id, i) => new DeviceEntity { Id = id, Hostname = $"PC-{i}", DeviceKey = "k" + id, Status = "approved" }));
            players = Enumerable.Range(1, 4).Select(_ => Guid.NewGuid()).ToArray();
            db.Users.AddRange(players.Select(id => new UserEntity { Id = id, Username = "u" + id.ToString("N")[..8], DisplayName = "U" }));
            await db.SaveChangesAsync();
            Assert.True((await PromoCodes.CreateAsync(db, new PromoCodeInput("ONCE", PromoKinds.BonusMoney, 5m, MaxUses: 1), "m", DateTimeOffset.UtcNow)).Ok);
            Assert.True((await PromoCodes.CreateAsync(db, new PromoCodeInput("MINE", PromoKinds.BonusMoney, 5m), "m", DateTimeOffset.UtcNow)).Ok);
        }

        async Task<string?> Start(Guid pc, Guid player, string code)
        {
            await using var db = _db.Value.NewContext();
            var result = await new SessionService(db, new EfDeviceRepository(db))
                .StartAsync(new StartSessionRequest(pc, null, player, null, PromoCode: code));
            return result.Ok ? "ok" : result.Error!.Code;
        }

        // Four players, one use in total
        var once = await Task.WhenAll(players.Select((p, i) => Start(pcs[i], p, "ONCE")));
        Assert.Equal(1, once.Count(r => r == "ok"));
        Assert.All(once.Where(r => r != "ok"), r => Assert.Equal("promo_used_up", r));
        // One player on two PCs, one use per account
        var mine = await Task.WhenAll(Start(pcs[4], players[0], "MINE"), Start(pcs[5], players[0], "MINE"));
        Assert.Equal(1, mine.Count(r => r == "ok"));

        await using var check = _db.Value.NewContext();
        Assert.Equal(1, (await check.PromoCodes.SingleAsync(p => p.Code == "ONCE")).UsedCount);
        Assert.Equal(1, (await check.PromoCodes.SingleAsync(p => p.Code == "MINE")).UsedCount);
        Assert.Equal(2, await check.PromoRedemptions.CountAsync());
        Assert.Empty(await Ledger.ReconcileAsync(check));
    }
}
