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
/// A session or an extension may not run into the hold of a later reservation of the same PC (UX review open 3). The
/// server refuses it with the latest end and the most minutes; the owner or a manager overrides it with a reason
/// (audited). Monday 10:00 (UTC+2), hold 15 minutes.
/// </summary>
public sealed class ReservationOverrunTests : IDisposable
{
    private readonly TestDb _testDb = new();
    private readonly ClubClock _clock = Clock(Local(0, 10));
    private readonly Guid _zone, _pc1, _pc2, _package;
    private const string Monday = "2026-11-23";

    public ReservationOverrunTests()
    {
        using var db = _testDb.NewContext();
        _zone = Guid.NewGuid();
        db.Zones.Add(new ZoneEntity { Id = _zone, Name = "Standard" });
        var std = Standard(_zone);
        std.Tariff.IsDefault = true;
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

    private SessionService Sessions(CmsDbContext db, bool manager = false) =>
        new(db, new EfDeviceRepository(db), _clock, new AuditLogger(db, new HttpContextAccessor())) { CanOverrideReservation = manager };

    private ReservationService Reservations(CmsDbContext db, bool manager = false) =>
        new(db, new EfDeviceRepository(db), _clock, new AuditLogger(db, new HttpContextAccessor()), new StaffActor(null, "cashier")) { CanOverrideReservation = manager };

    private async Task<long> BookAsync(Guid pc, string time, int minutes = 60, string date = Monday)
    {
        await using var db = _testDb.NewContext();
        var r = await Reservations(db).CreateAsync(new CreateReservationRequest(pc, null, date, time, minutes, GuestName: "Ірина"));
        Assert.True(r.Ok, r.Error?.Message);
        return r.Value!.Id;
    }

    private async Task<BillingResult<SessionEntity>> StartAsync(StartSessionRequest req, bool manager = false)
    {
        await using var db = _testDb.NewContext();
        return await Sessions(db, manager).StartAsync(req);
    }

    [Fact]
    public async Task A_start_that_runs_into_the_hold_is_refused_with_the_latest_end_and_the_most_minutes()
    {
        await BookAsync(_pc1, "12:00"); // held from 11:45

        var refused = await StartAsync(new StartSessionRequest(_pc1, null, null, 120, PaymentMethod: PaymentMethods.Cash));
        Assert.Equal("session_into_reservation", refused.Error!.Code);
        Assert.Equal(StatusCodes.Status409Conflict, refused.Error.Status);
        Assert.Equal(new[] { "Ірина", "12:00", "11:45", "105" }, refused.Error.Args.Take(4));

        // A package and open-ended time run into it too; the quote says the same
        Assert.Equal("session_into_reservation", (await StartAsync(new StartSessionRequest(_pc1, null, null, null, _package, PaymentMethods.Cash))).Error!.Code);
        Assert.Equal("session_into_reservation", (await StartAsync(new StartSessionRequest(_pc1, null, null, null))).Error!.Code);
        await using (var db = _testDb.NewContext())
            Assert.Equal("105", (await Sessions(db).QuoteStartAsync(new StartSessionRequest(_pc1, null, null, 120, PaymentMethod: PaymentMethods.Cash))).Error!.Args[3]);

        // Up to the hold is fine; another PC is not affected
        Assert.True((await StartAsync(new StartSessionRequest(_pc1, null, null, 105, PaymentMethod: PaymentMethods.Cash))).Ok);
        Assert.True((await StartAsync(new StartSessionRequest(_pc2, null, null, 300, PaymentMethod: PaymentMethods.Cash))).Ok);
    }

    [Fact]
    public async Task Open_ended_time_looks_12_hours_ahead_and_a_far_reservation_does_not_block()
    {
        await BookAsync(_pc1, "23:00"); // 13 hours ahead: held from 22:45
        Assert.True((await StartAsync(new StartSessionRequest(_pc1, null, null, null))).Ok);
    }

    [Fact]
    public async Task An_extension_into_the_hold_is_refused_and_a_manager_overrides_it_with_a_reason()
    {
        var reservation = await BookAsync(_pc1, "12:00");
        var session = (await StartAsync(new StartSessionRequest(_pc1, null, null, 60, PaymentMethod: PaymentMethods.Cash))).Value!; // until 11:00

        await using (var db = _testDb.NewContext())
        {
            var refused = await Sessions(db).ExtendAsync(session.Id, new ExtendSessionRequest(60, PaymentMethods.Cash));
            Assert.Equal("session_into_reservation", refused.Error!.Code);
            Assert.Equal(new[] { "Ірина", "12:00", "11:45", "45" }, refused.Error.Args.Take(4));
            // A cashier cannot override; a manager needs a reason
            Assert.Equal("override_needs_manager", (await Sessions(db).ExtendAsync(session.Id,
                new ExtendSessionRequest(60, PaymentMethods.Cash, OverrideReservation: true, OverrideReason: "гравець просив"))).Error!.Code);
            Assert.Equal("reason_required", (await Sessions(db, manager: true).ExtendAsync(session.Id,
                new ExtendSessionRequest(60, PaymentMethods.Cash, OverrideReservation: true))).Error!.Code);
        }
        await using (var db = _testDb.NewContext())
            Assert.True((await Sessions(db).ExtendAsync(session.Id, new ExtendSessionRequest(45, PaymentMethods.Cash))).Ok); // until 11:45

        await using (var db = _testDb.NewContext())
        {
            var overridden = await Sessions(db, manager: true).ExtendAsync(session.Id,
                new ExtendSessionRequest(30, PaymentMethods.Cash, OverrideReservation: true, OverrideReason: "бронь перенесуть"));
            Assert.True(overridden.Ok, overridden.Error?.Message);
            Assert.Equal(Local(0, 12, 15), overridden.Value!.EndUtc);
        }
        await using (var db = _testDb.NewContext())
        {
            var audit = await db.AuditLog.AsNoTracking().SingleAsync(a => a.Action == AuditActions.ReservationOverrunOverridden);
            Assert.Equal(("reservation", reservation.ToString()), (audit.TargetType, audit.TargetId));
            Assert.Contains("бронь перенесуть", audit.Summary);
            Assert.True((await AuditChain.VerifyAsync(db)).Ok);
        }
    }

    [Fact]
    public async Task A_start_with_a_manager_override_and_a_reason_is_audited()
    {
        var reservation = await BookAsync(_pc1, "12:00");
        Assert.Equal("override_needs_manager", (await StartAsync(new StartSessionRequest(_pc1, null, null, 180, PaymentMethod: PaymentMethods.Cash,
            OverrideReservation: true, OverrideReason: "постійний гість"))).Error!.Code);
        var started = await StartAsync(new StartSessionRequest(_pc1, null, null, 180, PaymentMethod: PaymentMethods.Cash,
            OverrideReservation: true, OverrideReason: "постійний гість"), manager: true);
        Assert.True(started.Ok, started.Error?.Message);
        await using var db = _testDb.NewContext();
        var audit = await db.AuditLog.AsNoTracking().SingleAsync(a => a.Action == AuditActions.ReservationOverrunOverridden);
        Assert.Equal(reservation.ToString(), audit.TargetId);
    }

    [Fact]
    public async Task The_check_in_of_a_reservation_ends_before_the_hold_of_the_next_reservation()
    {
        // Review phase 23, finding 5: the own booked end (13:00) must not win over the hold of the next reservation (12:55)
        var first = await BookAsync(_pc1, "12:00", 60);  // 12:00-13:00
        await BookAsync(_pc1, "13:10", 60);              // held from 12:55
        At(Local(0, 11, 50));
        await using (var db = _testDb.NewContext())
        {
            // 11:50 + 70 min = 13:00: inside the own booked time, but into the next hold; the quote shows the shorter time
            var quoted = await Reservations(db).QuoteCheckInAsync(first, new CheckInRequest(Minutes: 70, PaymentMethod: PaymentMethods.Cash));
            Assert.Equal("session_into_reservation", quoted.Error?.Code);
            Assert.Equal(new[] { "12:55", "65" }, quoted.Error!.Args.Skip(2).Take(2));
            var refused = await Reservations(db).CheckInAsync(first, new CheckInRequest(Minutes: 70, PaymentMethod: PaymentMethods.Cash));
            Assert.Equal("session_into_reservation", refused.Error?.Code);
            Assert.Equal("65", refused.Error!.Args[3]);
        }
        await using (var db = _testDb.NewContext())
        {
            var checkedIn = await Reservations(db).CheckInAsync(first, new CheckInRequest(Minutes: 65, PaymentMethod: PaymentMethods.Cash));
            Assert.True(checkedIn.Ok, checkedIn.Error?.Message);
            Assert.Equal(Local(0, 12, 55), checkedIn.Value.Session.EndUtc);
        }
    }

    [Fact]
    public async Task The_check_in_of_a_reservation_may_use_its_own_time_when_the_next_hold_begins_after_it()
    {
        var first = await BookAsync(_pc1, "12:00", 60);  // 12:00-13:00
        await BookAsync(_pc1, "13:15", 60);              // held from 13:00
        At(Local(0, 11, 50));
        await using var db = _testDb.NewContext();
        var checkedIn = await Reservations(db).CheckInAsync(first, new CheckInRequest(Minutes: 70, PaymentMethod: PaymentMethods.Cash));
        Assert.True(checkedIn.Ok, checkedIn.Error?.Message);
        Assert.Equal(Local(0, 13), checkedIn.Value.Session.EndUtc);
    }

    // ===== Review phase 23: resume, transfer, top-up =====

    [Fact]
    public async Task A_resume_that_moves_the_end_into_the_hold_is_refused()
    {
        // Review phase 23, finding 1: 90 min until 11:30, 30 min pause: the end would move to 12:00, into the hold of 11:45
        await BookAsync(_pc1, "12:00");
        var session = (await StartAsync(new StartSessionRequest(_pc1, null, null, 90, PaymentMethod: PaymentMethods.Cash))).Value!;
        At(Local(0, 10, 30));
        await using (var db = _testDb.NewContext()) Assert.True((await Sessions(db).PauseAsync(session.Id)).Ok);
        At(Local(0, 11));
        await using (var db = _testDb.NewContext())
        {
            var refused = await Sessions(db, manager: true).ResumeAsync(session.Id);
            Assert.Equal("session_into_reservation", refused.Error?.Code);
            Assert.Equal(new[] { "Ірина", "12:00", "11:45", "45" }, refused.Error!.Args.Take(4));
        }
        // Nothing changed: still paused, the same end, no new segment, nothing sent to the PC
        await using (var db = _testDb.NewContext())
        {
            var still = await db.Sessions.AsNoTracking().SingleAsync(s => s.Id == session.Id);
            Assert.Equal((Local(0, 10, 30), Local(0, 11, 30)), (still.PausedUtc, still.EndUtc));
            Assert.Equal(1, await db.SessionSegments.CountAsync(s => s.SessionId == session.Id));
        }
    }

    [Fact]
    public async Task A_resume_that_stays_before_the_hold_works()
    {
        await BookAsync(_pc1, "12:00");
        var session = (await StartAsync(new StartSessionRequest(_pc1, null, null, 90, PaymentMethod: PaymentMethods.Cash))).Value!; // until 11:30
        At(Local(0, 10, 30));
        await using (var db = _testDb.NewContext()) Assert.True((await Sessions(db).PauseAsync(session.Id)).Ok);
        At(Local(0, 10, 45));
        await using (var db = _testDb.NewContext())
        {
            var resumed = await Sessions(db).ResumeAsync(session.Id);
            Assert.True(resumed.Ok, resumed.Error?.Message);
            Assert.Equal(Local(0, 11, 45), resumed.Value!.EndUtc); // exactly at the hold
        }
    }

    [Fact]
    public async Task A_transfer_to_a_pc_whose_hold_begins_before_the_end_of_the_session_is_refused()
    {
        // Review phase 23, finding 2: 90 min left, the hold of PC 2 begins in 20 min (reservation 10:35, hold 10:20)
        await BookAsync(_pc2, "10:35");
        var session = (await StartAsync(new StartSessionRequest(_pc1, null, null, 90, PaymentMethod: PaymentMethods.Cash))).Value!; // until 11:30
        await using (var db = _testDb.NewContext())
        {
            var quoted = await Sessions(db).QuoteTransferAsync(session.Id, _pc2);
            Assert.Equal("session_into_reservation", quoted.Error?.Code);
            Assert.Equal(new[] { "Ірина", "10:35", "10:20", "20" }, quoted.Error!.Args.Take(4));
            var refused = await Sessions(db).TransferAsync(session.Id, new TransferSessionRequest(_pc2));
            Assert.Equal("session_into_reservation", refused.Error?.Code);
            // A cashier cannot override it
            Assert.Equal("override_needs_manager", (await Sessions(db).TransferAsync(session.Id, new TransferSessionRequest(_pc2, OverrideReservation: true))).Error?.Code);
        }
        await using (var db = _testDb.NewContext())
            Assert.Equal(_pc1, (await db.Sessions.AsNoTracking().SingleAsync(s => s.Id == session.Id)).DeviceId);
    }

    [Fact]
    public async Task A_transfer_of_open_ended_time_looks_12_hours_ahead()
    {
        await BookAsync(_pc2, "14:00"); // held from 13:45
        var session = (await StartAsync(new StartSessionRequest(_pc1, null, null, null))).Value!;
        await using var db = _testDb.NewContext();
        Assert.Equal("session_into_reservation", (await Sessions(db).TransferAsync(session.Id, new TransferSessionRequest(_pc2))).Error?.Code);
    }

    [Fact]
    public async Task A_transfer_of_a_session_that_ends_before_the_hold_works()
    {
        await BookAsync(_pc2, "10:35"); // held from 10:20
        var session = (await StartAsync(new StartSessionRequest(_pc1, null, null, 20, PaymentMethod: PaymentMethods.Cash))).Value!; // until 10:20
        await using var db = _testDb.NewContext();
        var moved = await Sessions(db).TransferAsync(session.Id, new TransferSessionRequest(_pc2));
        Assert.True(moved.Ok, moved.Error?.Message);
    }

    [Fact]
    public async Task The_transfer_quote_with_the_override_of_a_manager_gives_the_price_and_the_move_needs_the_reason()
    {
        // Phase 25: the admin UI shows the price of an overridden move before the move, so the quote takes the override
        await BookAsync(_pc2, "10:35"); // held from 10:20
        var session = (await StartAsync(new StartSessionRequest(_pc1, null, null, 90, PaymentMethod: PaymentMethods.Cash))).Value!; // until 11:30
        await using (var db = _testDb.NewContext())
        {
            Assert.Equal("override_needs_manager", (await Sessions(db).QuoteTransferAsync(session.Id, _pc2, overrideReservation: true)).Error?.Code);
            var quoted = await Sessions(db, manager: true).QuoteTransferAsync(session.Id, _pc2, overrideReservation: true);
            Assert.True(quoted.Ok, quoted.Error?.Message);
            Assert.Equal((_pc2, 0m), (quoted.Value!.TargetDeviceId, quoted.Value.Surcharge));
            // The quote needs no reason; the move does
            Assert.Equal("reason_required", (await Sessions(db, manager: true).TransferAsync(session.Id,
                new TransferSessionRequest(_pc2, OverrideReservation: true))).Error?.Code);
        }
        await using (var db = _testDb.NewContext())
        {
            var moved = await Sessions(db, manager: true).TransferAsync(session.Id,
                new TransferSessionRequest(_pc2, OverrideReservation: true, OverrideReason: "бронь перенесуть"));
            Assert.True(moved.Ok, moved.Error?.Message);
        }
    }

    private async Task<Guid> PlayerAsync(decimal balance)
    {
        await using var db = _testDb.NewContext();
        var user = new UserEntity { Id = Guid.NewGuid(), Username = "p" + Guid.NewGuid().ToString("N")[..8], DisplayName = "P", Balance = balance };
        db.Users.Add(user);
        await db.SaveChangesAsync();
        await Ledger.AppendAsync(db, new LedgerEntryEntity { UserId = user.Id, Type = LedgerTypes.OpeningBalance, Method = "none", Amount = balance, BalanceDelta = balance },
            null, _clock.UtcNow);
        return user.Id;
    }

    private async Task TopUpAsync(Guid player, decimal amount)
    {
        await using var db = _testDb.NewContext();
        await using var tx = await db.Database.BeginTransactionAsync();
        await Wallet.CreditAsync(db, player, amount);
        await Ledger.AppendAsync(db, new LedgerEntryEntity { UserId = player, Type = LedgerTypes.TopUp, Method = PaymentMethods.Cash, Amount = amount, BalanceDelta = amount, DeskAmount = amount },
            null, _clock.UtcNow);
        await tx.CommitAsync();
    }

    private async Task<int> TickAsync()
    {
        await using var db = _testDb.NewContext();
        return await Sessions(db).CloseExpiredAsync();
    }

    private async Task<string?> LastSessionSetAsync(Guid pc)
    {
        await using var db = _testDb.NewContext();
        return (await db.Commands.AsNoTracking().Where(c => c.DeviceId == pc && c.Type == Cms.Shared.CommandTypes.SessionSet).ToListAsync())
            .OrderBy(c => c.CreatedUtc).Last().PayloadJson;
    }

    [Fact]
    public async Task A_top_up_never_moves_the_end_of_a_session_from_the_balance_into_the_hold()
    {
        // Review phase 23, finding 1 (from the balance): 45 ₴ pay until 11:00, the hold begins 11:45; a top-up of 90 ₴ would pay until 13:00
        var reservation = await BookAsync(_pc1, "12:00");
        var player = await PlayerAsync(45m);
        Guid id;
        await using (var db = _testDb.NewContext())
        {
            var started = await Sessions(db).StartAsync(new StartSessionRequest(_pc1, null, player, null, PaymentMethod: PaymentMethods.Balance, LimitToBalance: true));
            Assert.True(started.Ok, started.Error?.Message);
            Assert.Equal(Local(0, 11), started.Value!.BalanceEndUtc);
            id = started.Value.Id;
        }
        At(Local(0, 10, 30));
        await TopUpAsync(player, 90m);
        Assert.Equal(0, await TickAsync());
        await using (var db = _testDb.NewContext())
            Assert.Equal(Local(0, 11, 45), (await db.Sessions.AsNoTracking().SingleAsync(s => s.Id == id)).BalanceEndUtc);
        Assert.Contains(Local(0, 11, 45).ToString("yyyy-MM-ddTHH:mm:ss"), await LastSessionSetAsync(_pc1));

        // The session stops at the hold: billed for the played time only (105 min x 45 ₴/h), the rest stays on the balance
        At(Local(0, 11, 45));
        Assert.Equal(1, await TickAsync());
        await using (var db = _testDb.NewContext())
        {
            var ended = await db.Sessions.AsNoTracking().SingleAsync(s => s.Id == id);
            Assert.Equal(("ended", 78.75m), (ended.Status, ended.TotalCost));
            Assert.Equal(56.25m, (await db.Users.AsNoTracking().SingleAsync(u => u.Id == player)).Balance);
            var audit = await db.AuditLog.AsNoTracking().Where(a => a.Action == AuditActions.SessionEnded).ToListAsync();
            Assert.Contains(audit, a => a.Summary!.Contains($"reservation #{reservation}"));
            Assert.Empty(await Ledger.ReconcileAsync(db));
        }
    }
}
