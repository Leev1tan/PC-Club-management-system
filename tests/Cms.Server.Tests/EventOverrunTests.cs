using Cms.Server.Auth;
using Cms.Server.Billing;
using Cms.Server.Controllers;
using Cms.Server.Data;
using Cms.Server.Events;
using Cms.Server.Repositories;
using Cms.Server.Reservations;
using Microsoft.AspNetCore.Http;
using Microsoft.EntityFrameworkCore;
using Xunit;
using static Cms.Server.Tests.BillingTestKit;

namespace Cms.Server.Tests;

/// <summary>
/// An event holds its PCs like a reservation (audit item 5): a session, an extension, a resume or a move may not run into
/// the hold of a later event of the PC. The server refuses it with the latest end and the most minutes (session_into_event);
/// the owner or a manager overrides it with a reason (audited event.overrun_overridden). Monday 10:00 (UTC+2), hold 15 minutes.
/// </summary>
public sealed class EventOverrunTests : IDisposable
{
    private readonly TestDb _testDb = new();
    private readonly ClubClock _clock = Clock(Local(0, 10));
    private readonly Guid _pc1, _pc2, _package;
    private const string Monday = "2026-11-23";
    private const string Name = "Кубок Ромашки";
    private const string Overridden = "event.overrun_overridden";

    public EventOverrunTests()
    {
        using var db = _testDb.NewContext();
        var zone = Guid.NewGuid();
        db.Zones.Add(new ZoneEntity { Id = zone, Name = "Standard" });
        var std = Standard(zone);
        std.Tariff.IsDefault = true;
        db.Tariffs.Add(std.Tariff);
        db.TariffRules.AddRange(std.Rules);
        _package = Guid.NewGuid();
        db.Packages.Add(new PackageEntity { Id = _package, Name = "3 години", ZoneId = zone, Price = 150m, DurationMinutes = 180 });
        DeviceEntity Pc(string name) => new() { Id = Guid.NewGuid(), Hostname = name, DeviceKey = "k-" + name, Status = "approved", ZoneId = zone };
        var pcs = new[] { Pc("STD-01"), Pc("STD-02") };
        (_pc1, _pc2) = (pcs[0].Id, pcs[1].Id);
        db.Devices.AddRange(pcs);
        db.SaveChanges();
    }

    public void Dispose() => _testDb.Dispose();

    private void At(DateTimeOffset utc) => _clock.Time().UtcNow = utc;

    private SessionService Sessions(CmsDbContext db, bool manager = false) =>
        new(db, new EfDeviceRepository(db), _clock, new AuditLogger(db, new HttpContextAccessor())) { CanOverrideReservation = manager };

    private async Task<long> EventAsync(Guid pc, string time, int minutes = 60)
    {
        await using var db = _testDb.NewContext();
        var e = await new EventService(db, new EfDeviceRepository(db), _clock, new AuditLogger(db, new HttpContextAccessor()), new StaffActor(null, "manager"))
            .CreateAsync(new CreateEventRequest(Name, null, new[] { pc }, Monday, time, minutes));
        Assert.True(e.Ok, e.Error?.Message);
        return e.Value!.Id;
    }

    private async Task<BillingResult<SessionEntity>> StartAsync(StartSessionRequest req, bool manager = false)
    {
        await using var db = _testDb.NewContext();
        return await Sessions(db, manager).StartAsync(req);
    }

    private async Task<List<AuditLogEntity>> OverridesAsync()
    {
        await using var db = _testDb.NewContext();
        Assert.True((await AuditChain.VerifyAsync(db)).Ok);
        return await db.AuditLog.AsNoTracking().Where(a => a.Action == Overridden).ToListAsync();
    }

    [Fact]
    public async Task A_start_that_runs_into_the_hold_of_an_event_is_refused_with_the_latest_end_and_the_most_minutes()
    {
        var ev = await EventAsync(_pc1, "12:00"); // held from 11:45

        var refused = await StartAsync(new StartSessionRequest(_pc1, null, null, 120, PaymentMethod: PaymentMethods.Cash));
        Assert.Equal("session_into_event", refused.Error?.Code);
        Assert.Equal(StatusCodes.Status409Conflict, refused.Error!.Status);
        Assert.Equal(new[] { Name, "12:00", "11:45", "105", ev.ToString() }, refused.Error.Args);

        // A package and open-ended time run into it too; the quote says the same
        Assert.Equal("session_into_event", (await StartAsync(new StartSessionRequest(_pc1, null, null, null, _package, PaymentMethods.Cash))).Error?.Code);
        Assert.Equal("session_into_event", (await StartAsync(new StartSessionRequest(_pc1, null, null, null))).Error?.Code);
        await using (var db = _testDb.NewContext())
            Assert.Equal("105", (await Sessions(db).QuoteStartAsync(new StartSessionRequest(_pc1, null, null, 120, PaymentMethod: PaymentMethods.Cash))).Error?.Args[3]);

        // Up to the hold is fine; another PC is not affected
        Assert.True((await StartAsync(new StartSessionRequest(_pc1, null, null, 105, PaymentMethod: PaymentMethods.Cash))).Ok);
        Assert.True((await StartAsync(new StartSessionRequest(_pc2, null, null, 300, PaymentMethod: PaymentMethods.Cash))).Ok);

        // The admin UI shows the refusal in both languages (it translates errors.<code>)
        var i18n = File.ReadAllText(MessageKeyTests.RepoFile("admin-ui/app/i18n.ts"));
        var en = i18n.IndexOf("export const en", StringComparison.Ordinal);
        Assert.Contains("session_into_event:", i18n[..en]);
        Assert.Contains("session_into_event:", i18n[en..]);
    }

    [Fact]
    public async Task A_start_with_a_manager_override_and_a_reason_is_audited_without_the_name_of_the_event()
    {
        var ev = await EventAsync(_pc1, "12:00");
        var req = new StartSessionRequest(_pc1, null, null, 180, PaymentMethod: PaymentMethods.Cash, OverrideReservation: true, OverrideReason: "турнір перенесуть");
        Assert.Equal("override_needs_manager", (await StartAsync(req)).Error?.Code);
        Assert.Equal("reason_required", (await StartAsync(req with { OverrideReason = null }, manager: true)).Error?.Code);
        var started = await StartAsync(req, manager: true);
        Assert.True(started.Ok, started.Error?.Message);
        Assert.Equal(Local(0, 13), started.Value!.EndUtc);

        var audit = Assert.Single(await OverridesAsync());
        Assert.Equal(("event", ev.ToString()), (audit.TargetType, audit.TargetId));
        Assert.Contains("турнір перенесуть", audit.Summary);
        Assert.Contains(started.Value.Id.ToString(), audit.DetailsJson);
        Assert.DoesNotContain(Name, audit.Summary + audit.DetailsJson); // audit rows of events never name the event
    }

    [Fact]
    public async Task An_extension_into_the_hold_of_an_event_is_refused_and_a_manager_overrides_it_with_a_reason()
    {
        var ev = await EventAsync(_pc1, "12:00");
        var session = (await StartAsync(new StartSessionRequest(_pc1, null, null, 60, PaymentMethod: PaymentMethods.Cash))).Value!; // until 11:00

        await using (var db = _testDb.NewContext())
        {
            var refused = await Sessions(db).ExtendAsync(session.Id, new ExtendSessionRequest(60, PaymentMethods.Cash));
            Assert.Equal("session_into_event", refused.Error?.Code);
            Assert.Equal(new[] { Name, "12:00", "11:45", "45" }, refused.Error!.Args.Take(4));
            // A cashier cannot override; a manager needs a reason
            Assert.Equal("override_needs_manager", (await Sessions(db).ExtendAsync(session.Id,
                new ExtendSessionRequest(60, PaymentMethods.Cash, OverrideReservation: true, OverrideReason: "гравець просив"))).Error?.Code);
            Assert.Equal("reason_required", (await Sessions(db, manager: true).ExtendAsync(session.Id,
                new ExtendSessionRequest(60, PaymentMethods.Cash, OverrideReservation: true))).Error?.Code);
        }
        await using (var db = _testDb.NewContext())
            Assert.True((await Sessions(db).ExtendAsync(session.Id, new ExtendSessionRequest(45, PaymentMethods.Cash))).Ok); // until 11:45

        await using (var db = _testDb.NewContext())
        {
            var overridden = await Sessions(db, manager: true).ExtendAsync(session.Id,
                new ExtendSessionRequest(30, PaymentMethods.Cash, OverrideReservation: true, OverrideReason: "турнір перенесуть"));
            Assert.True(overridden.Ok, overridden.Error?.Message);
            Assert.Equal(Local(0, 12, 15), overridden.Value!.EndUtc);
        }
        var audit = Assert.Single(await OverridesAsync());
        Assert.Equal(("event", ev.ToString()), (audit.TargetType, audit.TargetId));
        Assert.Contains("турнір перенесуть", audit.Summary);
    }

    [Fact]
    public async Task A_resume_that_moves_the_end_into_the_hold_of_an_event_is_refused()
    {
        await EventAsync(_pc1, "12:00");
        var session = (await StartAsync(new StartSessionRequest(_pc1, null, null, 90, PaymentMethod: PaymentMethods.Cash))).Value!; // until 11:30
        At(Local(0, 10, 30));
        await using (var db = _testDb.NewContext()) Assert.True((await Sessions(db).PauseAsync(session.Id)).Ok);
        At(Local(0, 11));
        await using (var db = _testDb.NewContext())
        {
            var refused = await Sessions(db, manager: true).ResumeAsync(session.Id);
            Assert.Equal("session_into_event", refused.Error?.Code);
            Assert.Equal(new[] { Name, "12:00", "11:45", "45" }, refused.Error!.Args.Take(4));
        }
        await using (var db = _testDb.NewContext())
        {
            var still = await db.Sessions.AsNoTracking().SingleAsync(s => s.Id == session.Id);
            Assert.Equal((Local(0, 10, 30), Local(0, 11, 30)), (still.PausedUtc, still.EndUtc));
        }
        // A manager allows it with a reason
        await using (var db = _testDb.NewContext())
            Assert.True((await Sessions(db, manager: true).ResumeAsync(session.Id, new ResumeSessionRequest(true, "турнір перенесуть"))).Ok);
        Assert.Single(await OverridesAsync());
    }

    [Fact]
    public async Task A_transfer_to_a_pc_whose_event_hold_begins_before_the_end_of_the_session_is_refused()
    {
        await EventAsync(_pc2, "10:35"); // held from 10:20
        var session = (await StartAsync(new StartSessionRequest(_pc1, null, null, 90, PaymentMethod: PaymentMethods.Cash))).Value!; // until 11:30
        await using (var db = _testDb.NewContext())
        {
            var quoted = await Sessions(db).QuoteTransferAsync(session.Id, _pc2);
            Assert.Equal("session_into_event", quoted.Error?.Code);
            Assert.Equal(new[] { Name, "10:35", "10:20", "20" }, quoted.Error!.Args.Take(4));
            Assert.Equal("session_into_event", (await Sessions(db).TransferAsync(session.Id, new TransferSessionRequest(_pc2))).Error?.Code);
            Assert.Equal("override_needs_manager", (await Sessions(db).TransferAsync(session.Id, new TransferSessionRequest(_pc2, OverrideReservation: true))).Error?.Code);
            // The quote of a manager needs no reason; the move does
            Assert.True((await Sessions(db, manager: true).QuoteTransferAsync(session.Id, _pc2, overrideReservation: true)).Ok);
            Assert.Equal("reason_required", (await Sessions(db, manager: true).TransferAsync(session.Id,
                new TransferSessionRequest(_pc2, OverrideReservation: true))).Error?.Code);
        }
        await using (var db = _testDb.NewContext())
        {
            var moved = await Sessions(db, manager: true).TransferAsync(session.Id,
                new TransferSessionRequest(_pc2, OverrideReservation: true, OverrideReason: "турнір перенесуть"));
            Assert.True(moved.Ok, moved.Error?.Message);
        }
        Assert.Single(await OverridesAsync());
    }

    [Fact]
    public async Task The_earlier_hold_of_a_reservation_or_an_event_sets_the_latest_end()
    {
        await EventAsync(_pc1, "12:00"); // held from 11:45
        await using (var db = _testDb.NewContext())
        {
            var booked = await new ReservationService(db, new EfDeviceRepository(db), _clock, new AuditLogger(db, new HttpContextAccessor()), new StaffActor(null, "cashier"))
                .CreateAsync(new CreateReservationRequest(_pc1, null, Monday, "11:00", 30, GuestName: "Ірина")); // held from 10:45
            Assert.True(booked.Ok, booked.Error?.Message);
        }
        var refused = await StartAsync(new StartSessionRequest(_pc1, null, null, 120, PaymentMethod: PaymentMethods.Cash));
        Assert.Equal(("session_into_reservation", "45"), (refused.Error?.Code, refused.Error?.Args[3]));
    }

    [Fact]
    public async Task The_session_of_a_player_of_the_event_is_not_stopped_by_its_own_event()
    {
        var ev = await EventAsync(_pc1, "12:00");
        Guid player;
        await using (var db = _testDb.NewContext())
        {
            var user = new UserEntity { Id = Guid.NewGuid(), Username = "p" + Guid.NewGuid().ToString("N")[..8], DisplayName = "P" };
            db.Users.Add(user);
            await db.SaveChangesAsync();
            player = user.Id;
        }
        await using (var db = _testDb.NewContext())
        {
            var events = new EventService(db, new EfDeviceRepository(db), _clock, new AuditLogger(db, new HttpContextAccessor()), new StaffActor(null, "cashier"));
            Assert.True((await events.RegisterAsync(ev, new RegisterTeamRequest(null, new[] { player }))).Ok);
        }
        At(Local(0, 12, 0, 5));
        await using (var db = _testDb.NewContext())
            Assert.Equal(1, (await new EventService(db, new EfDeviceRepository(db), _clock, new AuditLogger(db, new HttpContextAccessor()), new StaffActor(null, "manager")).RunJobsAsync()).Started);
        Guid id;
        await using (var db = _testDb.NewContext())
            id = (await db.EventPlayers.AsNoTracking().SingleAsync(p => p.EventId == ev)).SessionId!.Value;

        // Pause and resume during the event, then an extension after its end: the own event does not refuse them
        At(Local(0, 12, 10));
        await using (var db = _testDb.NewContext()) Assert.True((await Sessions(db).PauseAsync(id)).Ok);
        At(Local(0, 12, 20));
        await using (var db = _testDb.NewContext())
        {
            var resumed = await Sessions(db).ResumeAsync(id);
            Assert.True(resumed.Ok, resumed.Error?.Message);
        }
        await using (var db = _testDb.NewContext())
        {
            var extended = await Sessions(db).ExtendAsync(id, new ExtendSessionRequest(30, PaymentMethods.Cash));
            Assert.True(extended.Ok, extended.Error?.Message);
        }
    }

    [Fact]
    public async Task A_session_from_the_balance_ends_at_the_hold_of_an_event()
    {
        // 45 ₴ pay until 11:00, the hold begins 11:45; a top-up of 90 ₴ would pay until 13:00
        var ev = await EventAsync(_pc1, "12:00");
        Guid player;
        await using (var db = _testDb.NewContext())
        {
            var user = new UserEntity { Id = Guid.NewGuid(), Username = "p" + Guid.NewGuid().ToString("N")[..8], DisplayName = "P", Balance = 45m };
            db.Users.Add(user);
            await db.SaveChangesAsync();
            await Ledger.AppendAsync(db, new LedgerEntryEntity { UserId = user.Id, Type = LedgerTypes.OpeningBalance, Method = "none", Amount = 45m, BalanceDelta = 45m },
                null, _clock.UtcNow);
            player = user.Id;
        }
        var id = (await StartAsync(new StartSessionRequest(_pc1, null, player, null, PaymentMethod: PaymentMethods.Balance, LimitToBalance: true))).Value!.Id;

        At(Local(0, 10, 30));
        await using (var db = _testDb.NewContext())
        {
            await using var tx = await db.Database.BeginTransactionAsync();
            await Wallet.CreditAsync(db, player, 90m);
            await Ledger.AppendAsync(db, new LedgerEntryEntity { UserId = player, Type = LedgerTypes.TopUp, Method = PaymentMethods.Cash, Amount = 90m, BalanceDelta = 90m, DeskAmount = 90m },
                null, _clock.UtcNow);
            await tx.CommitAsync();
        }
        await using (var db = _testDb.NewContext()) Assert.Equal(0, await Sessions(db).CloseExpiredAsync());
        await using (var db = _testDb.NewContext())
            Assert.Equal(Local(0, 11, 45), (await db.Sessions.AsNoTracking().SingleAsync(s => s.Id == id)).BalanceEndUtc);

        At(Local(0, 11, 45));
        await using (var db = _testDb.NewContext()) Assert.Equal(1, await Sessions(db).CloseExpiredAsync());
        await using (var db = _testDb.NewContext())
        {
            var ended = await db.Sessions.AsNoTracking().SingleAsync(s => s.Id == id);
            Assert.Equal(("ended", 78.75m), (ended.Status, ended.TotalCost));
            var audit = await db.AuditLog.AsNoTracking().Where(a => a.Action == AuditActions.SessionEnded).ToListAsync();
            Assert.Contains(audit, a => a.Summary!.Contains($"event #{ev}"));
        }
    }
}
