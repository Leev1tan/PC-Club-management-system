using Cms.Server.Auth;
using Cms.Server.Controllers;
using Cms.Server.Data;
using Cms.Server.Repositories;
using Microsoft.EntityFrameworkCore;
using Xunit;

namespace Cms.Server.Tests;

/// <summary>
/// A re-enrollment with the token takes the record of the host name that the PC used last (Windows test 2026-12-01, LOW 6:
/// CLUB-PC1 moved from 9562f8e7, used until that morning, to c02e4150, offline for 4 days: the oldest approved record).
/// On SQLite and PostgreSQL.
/// </summary>
public abstract class ReEnrollmentTestsBase : IDisposable
{
    private const string Token = "re-enrollment-token-0123456789";
    private readonly Lazy<IParallelDb> _db;
    private readonly DateTimeOffset _now = new(DateTimeOffset.UtcNow.UtcTicks / TimeSpan.TicksPerSecond * TimeSpan.TicksPerSecond, TimeSpan.Zero);

    protected ReEnrollmentTestsBase(Func<IParallelDb> create) => _db = new Lazy<IParallelDb>(create);

    public void Dispose()
    {
        if (_db.IsValueCreated) _db.Value.Dispose();
    }

    /// <summary>Adds the records in this order of insertion (a scan without an order returns them so on a new table).</summary>
    private async Task AddAsync(params DeviceEntity[] devices)
    {
        foreach (var device in devices)
        {
            await using var db = _db.Value.NewContext();
            db.Devices.Add(device);
            await db.SaveChangesAsync();
        }
    }

    private DeviceEntity Pc(string hostname, string status, double? seenHoursAgo, double registeredDaysAgo) => new()
    {
        Id = Guid.NewGuid(), Hostname = hostname, Status = status, DeviceKey = DeviceKeys.Hash(DeviceKeys.Generate()),
        RegisteredUtc = _now.AddDays(-registeredDaysAgo), LastSeenUtc = seenHoursAgo is { } h ? _now.AddHours(-h) : null
    };

    private async Task<DeviceRegistrationResult> ReEnrollAsync(string hostname)
    {
        await using var db = _db.Value.NewContext();
        return new EfDeviceRepository(db, enrollment: new DeviceEnrollmentOptions { EnrollmentToken = Token })
            .Register(new DeviceRegistrationRequest(hostname, "Windows 11", "1.0.0", Token));
    }

    private async Task<DeviceEntity> GetAsync(Guid id)
    {
        await using var db = _db.Value.NewContext();
        return await db.Devices.AsNoTracking().SingleAsync(d => d.Id == id);
    }

    protected async Task The_record_seen_last_is_taken_whatever_the_order_of_insertion()
    {
        // As on the bench: the stale record came first
        var stale = Pc("CLUB-PC1", DeviceStatuses.Approved, seenHoursAgo: 4 * 24, registeredDaysAgo: 30);
        var recent = Pc("CLUB-PC1", DeviceStatuses.Approved, seenHoursAgo: 1, registeredDaysAgo: 7);
        await AddAsync(stale, recent);

        var result = await ReEnrollAsync("CLUB-PC1");
        Assert.Equal((DeviceRegistrationKind.ReEnrolled, recent.Id), (result.Kind, result.Response!.DeviceId));
        Assert.Equal(stale.DeviceKey, (await GetAsync(stale.Id)).DeviceKey); // the other record keeps its key and status
        Assert.Equal(DeviceStatuses.Approved, (await GetAsync(stale.Id)).Status);

        // The other order of insertion gives the same record
        var recent2 = Pc("CLUB-PC2", DeviceStatuses.Approved, seenHoursAgo: 1, registeredDaysAgo: 30);
        var stale2 = Pc("CLUB-PC2", DeviceStatuses.Approved, seenHoursAgo: 4 * 24, registeredDaysAgo: 7);
        await AddAsync(recent2, stale2);
        Assert.Equal(recent2.Id, (await ReEnrollAsync("CLUB-PC2")).Response!.DeviceId);
    }

    protected async Task An_approved_record_comes_first_then_the_last_contact_then_the_newest_registration()
    {
        // A pending record seen a minute ago does not win over an approved one (only staff approve a PC)
        var pending = Pc("CLUB-PC3", DeviceStatuses.Pending, seenHoursAgo: 0.02, registeredDaysAgo: 1);
        var approved = Pc("CLUB-PC3", DeviceStatuses.Approved, seenHoursAgo: 48, registeredDaysAgo: 20);
        await AddAsync(pending, approved);
        Assert.Equal(approved.Id, (await ReEnrollAsync("CLUB-PC3")).Response!.DeviceId);

        // Never seen: a record with a last contact comes first; without one, the newest registration
        var never = Pc("CLUB-PC4", DeviceStatuses.Approved, seenHoursAgo: null, registeredDaysAgo: 1);
        var seen = Pc("CLUB-PC4", DeviceStatuses.Approved, seenHoursAgo: 72, registeredDaysAgo: 10);
        await AddAsync(never, seen);
        Assert.Equal(seen.Id, (await ReEnrollAsync("CLUB-PC4")).Response!.DeviceId);

        var older = Pc("CLUB-PC5", DeviceStatuses.Approved, seenHoursAgo: null, registeredDaysAgo: 10);
        var newer = Pc("CLUB-PC5", DeviceStatuses.Approved, seenHoursAgo: null, registeredDaysAgo: 2);
        await AddAsync(older, newer);
        Assert.Equal(newer.Id, (await ReEnrollAsync("CLUB-PC5")).Response!.DeviceId);
    }
}

public sealed class SqliteReEnrollmentTests : ReEnrollmentTestsBase
{
    public SqliteReEnrollmentTests() : base(() => new SqliteFileDb()) { }

    [Fact] public Task Seen_last() => The_record_seen_last_is_taken_whatever_the_order_of_insertion();
    [Fact] public Task Order_of_records() => An_approved_record_comes_first_then_the_last_contact_then_the_newest_registration();
}

public sealed class PostgresReEnrollmentTests : ReEnrollmentTestsBase
{
    public PostgresReEnrollmentTests() : base(() => new PostgresDb()) { }

    [PostgresFact] public Task Seen_last() => The_record_seen_last_is_taken_whatever_the_order_of_insertion();
    [PostgresFact] public Task Order_of_records() => An_approved_record_comes_first_then_the_last_contact_then_the_newest_registration();
}
