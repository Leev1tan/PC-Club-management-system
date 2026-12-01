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
    public async Task The_check_in_of_a_reservation_may_use_its_own_time_even_with_a_reservation_right_after_it()
    {
        var first = await BookAsync(_pc1, "12:00", 60);  // 12:00-13:00
        await BookAsync(_pc1, "13:00", 60);              // held from 12:45
        At(Local(0, 11, 50));
        await using (var db = _testDb.NewContext())
        {
            // 11:50 + 130 min = 14:00: past the own end (13:00), into the next hold
            var refused = await Reservations(db).CheckInAsync(first, new CheckInRequest(Minutes: 130, PaymentMethod: PaymentMethods.Cash));
            Assert.Equal("session_into_reservation", refused.Error!.Code);
            Assert.Equal("70", refused.Error.Args[3]); // until 13:00, the end of the own reservation
        }
        await using (var db = _testDb.NewContext())
        {
            var checkedIn = await Reservations(db).CheckInAsync(first, new CheckInRequest(Minutes: 70, PaymentMethod: PaymentMethods.Cash));
            Assert.True(checkedIn.Ok, checkedIn.Error?.Message);
            Assert.Equal(Local(0, 13), checkedIn.Value.Session.EndUtc);
        }
    }
}
