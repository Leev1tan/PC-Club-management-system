using System.Net.Http.Json;
using System.Text.Json;
using Cms.Server.Auth;
using Cms.Server.Data;
using Cms.Server.Repositories;
using Cms.Shared;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using Xunit;

namespace Cms.Server.Tests;

/// <summary>
/// A PC that was offline must not run an old "unlock" when it comes back (Windows test 2026-12-03, LOW 8): the agent ran
/// the 4 commands queued while it was off ("Session end set", "Unlocked for the session", "Session end set", "Locked by
/// the server"), so the PC was unlocked for 23 ms for a session that had moved to another PC 22 minutes before.
/// </summary>
public sealed class StaleCommandApiTests : ApiTestBase, IClassFixture<CmsFactory>
{
    public StaleCommandApiTests(CmsFactory factory) : base(factory) { }

    private static IEnumerable<string?> Types(List<JsonElement> commands) => commands.Select(c => c.GetProperty("type").GetString());

    private async Task<string> StatusAsync(Guid deviceId, string type)
    {
        using var scope = _factory.Services.CreateScope();
        var db = scope.ServiceProvider.GetRequiredService<CmsDbContext>();
        return (await db.Commands.AsNoTracking().Where(c => c.DeviceId == deviceId && c.Type == type).ToListAsync()).OrderBy(c => c.CreatedUtc).First().Status;
    }

    [Fact]
    public async Task An_offline_pc_never_runs_the_unlock_of_a_session_that_moved_away_or_ended()
    {
        var owner = await _factory.LoginOwnerAsync();
        var zone = await JsonAsync(await owner.PostAsJsonAsync("/api/zones", new { name = "Stale " + Guid.NewGuid().ToString("N")[..4] }));
        var zoneId = Guid.Parse(zone.GetProperty("id").GetString()!);
        await JsonAsync(await owner.PostAsJsonAsync("/api/tariffs", new { name = "Stale tariff", pricePerHour = 60, isDefault = false, zoneId }));
        var a = await TestPc.AddAsync(_factory, zoneId);
        var b = await TestPc.AddAsync(_factory, zoneId);
        var c = await TestPc.AddAsync(_factory, zoneId);

        // A is offline: a session starts on it and moves to B (the bench: 17:15:50)
        var session = await JsonAsync(await owner.PostAsJsonAsync("/api/sessions", new { deviceId = a.Id, durationMinutes = 120, paymentMethod = "cash" }));
        var id = session.GetProperty("id").GetString();
        await JsonAsync(await owner.PostAsJsonAsync($"/api/sessions/{id}/transfer", new { targetDeviceId = b.Id }));

        // A comes back: only the newest session end and the lock run; the old unlock and its end never reach the agent
        var onA = await a.PollAsync();
        Assert.Equal(new[] { CommandTypes.SessionSet, CommandTypes.Lock }, Types(onA));
        Assert.True(onA[0].GetProperty("payload").GetProperty("endUtc").GetDateTimeOffset() <= DateTimeOffset.UtcNow);
        Assert.Equal("superseded", await StatusAsync(a.Id, CommandTypes.Unlock));
        Assert.Equal("superseded", await StatusAsync(a.Id, CommandTypes.SessionSet));
        // B runs the moved session as before
        Assert.Equal(new[] { CommandTypes.SessionSet, CommandTypes.Unlock }, Types(await b.PollAsync()));

        // C is offline: a session starts and ends on it
        var other = await JsonAsync(await owner.PostAsJsonAsync("/api/sessions", new { deviceId = c.Id, durationMinutes = 60, paymentMethod = "cash" }));
        await JsonAsync(await owner.PostAsync($"/api/sessions/{other.GetProperty("id").GetString()}/end", null));
        Assert.Equal(new[] { CommandTypes.SessionSet, CommandTypes.Lock }, Types(await c.PollAsync()));
        Assert.Equal("superseded", await StatusAsync(c.Id, CommandTypes.Unlock));
    }
}

/// <summary>The delivery rules of the command queue (EfDeviceRepository.PollCommands) on SQLite and PostgreSQL.</summary>
public abstract class StaleCommandDbTestsBase : IDisposable
{
    private readonly Lazy<IParallelDb> _db;
    /// <summary>Whole seconds, so PostgreSQL (microseconds) and SQLite (text) store the same order.</summary>
    private readonly DateTimeOffset _t0 = new(DateTimeOffset.UtcNow.AddMinutes(-20).UtcTicks / TimeSpan.TicksPerSecond * TimeSpan.TicksPerSecond, TimeSpan.Zero);

    protected StaleCommandDbTestsBase(Func<IParallelDb> create) => _db = new Lazy<IParallelDb>(create);

    public void Dispose()
    {
        if (_db.IsValueCreated) _db.Value.Dispose();
    }

    private async Task<Guid> AddPcAsync(bool session)
    {
        await using var db = _db.Value.NewContext();
        var device = new DeviceEntity { Id = Guid.NewGuid(), Hostname = "PC-" + Guid.NewGuid().ToString("N")[..6], DeviceKey = "sha256:" + Guid.NewGuid(), Status = DeviceStatuses.Approved };
        db.Devices.Add(device);
        if (session) db.Sessions.Add(new SessionEntity { Id = Guid.NewGuid(), DeviceId = device.Id, StartUtc = _t0.AddMinutes(-5), Status = "active" });
        await db.SaveChangesAsync();
        return device.Id;
    }

    /// <summary>Queues commands (type, payload JSON, seconds after t0, status) in the given order of insertion.</summary>
    private async Task<List<Guid>> QueueAsync(Guid deviceId, params (string Type, string? Payload, int Second, string Status)[] commands)
    {
        await using var db = _db.Value.NewContext();
        var ids = new List<Guid>();
        foreach (var (type, payload, second, status) in commands)
        {
            var id = Guid.NewGuid();
            db.Commands.Add(new CommandEntity { Id = id, DeviceId = deviceId, Type = type, PayloadJson = payload, CreatedUtc = _t0.AddSeconds(second), Status = status });
            ids.Add(id);
        }
        await db.SaveChangesAsync();
        return ids;
    }

    private static string End(int minutes) => $"{{\"endUtc\":\"{DateTimeOffset.UtcNow.AddMinutes(minutes):O}\"}}";

    /// <summary>Polls and acknowledges each command like the agent (an old unacknowledged command is sent again).</summary>
    private async Task<List<string>> PollAsync(Guid deviceId, int max = 10)
    {
        await using var db = _db.Value.NewContext();
        var repo = new EfDeviceRepository(db);
        var commands = repo.PollCommands(deviceId, max).ToList();
        foreach (var c in commands) repo.AckCommand(deviceId, c.Id, new Cms.Server.Controllers.AckCommandRequest("done", null));
        return commands.Select(c => c.Type).ToList();
    }

    private async Task<string> StatusAsync(Guid id)
    {
        await using var db = _db.Value.NewContext();
        return (await db.Commands.AsNoTracking().SingleAsync(c => c.Id == id)).Status;
    }

    protected async Task The_unlock_of_a_moved_session_never_runs()
    {
        var pc = await AddPcAsync(session: false);
        var ids = await QueueAsync(pc,
            (CommandTypes.SessionSet, End(120), 0, "pending"), (CommandTypes.Unlock, null, 1, "pending"),
            (CommandTypes.SessionSet, End(0), 2, "pending"), (CommandTypes.Lock, null, 3, "pending"));

        Assert.Equal(new[] { CommandTypes.SessionSet, CommandTypes.Lock }, await PollAsync(pc));
        var statuses = new List<string>();
        foreach (var id in ids) statuses.Add(await StatusAsync(id));
        Assert.Equal(new[] { "superseded", "superseded", "done", "done" }, statuses);
        Assert.Empty(await PollAsync(pc)); // nothing comes later
    }

    protected async Task A_lock_wins_over_an_unlock_of_the_same_time()
    {
        var pc = await AddPcAsync(session: true);
        var ids = await QueueAsync(pc, (CommandTypes.Lock, null, 5, "pending"), (CommandTypes.Unlock, null, 5, "pending"));

        Assert.Equal(new[] { CommandTypes.Lock }, await PollAsync(pc));
        Assert.Equal("superseded", await StatusAsync(ids[1]));
    }

    protected async Task An_unlock_for_a_session_runs_only_while_a_session_runs_on_the_pc()
    {
        var pc = await AddPcAsync(session: false);
        var ids = await QueueAsync(pc, (CommandTypes.SessionSet, End(60), 0, "pending"), (CommandTypes.Unlock, null, 1, "pending"));

        Assert.Equal(new[] { CommandTypes.SessionSet }, await PollAsync(pc));
        Assert.Equal("superseded", await StatusAsync(ids[1]));

        // A staff unlock without a session is still an unlock that staff asked for (audited as such)
        await QueueAsync(pc, (CommandTypes.Unlock, "{\"reason\":\"staff\"}", 2, "pending"));
        Assert.Equal(new[] { CommandTypes.Unlock }, await PollAsync(pc));
    }

    protected async Task A_running_session_gets_its_unlock_and_every_end_after_it()
    {
        var pc = await AddPcAsync(session: true);
        await QueueAsync(pc,
            (CommandTypes.Lock, null, 0, "pending"), (CommandTypes.SessionSet, End(-10), 1, "pending"),
            (CommandTypes.SessionSet, End(60), 2, "pending"), (CommandTypes.Unlock, null, 3, "pending"),
            (CommandTypes.SessionSet, End(90), 4, "pending"));

        // The lock stays (a lock always runs); the end before the unlock and the newest end run; the older end does not
        Assert.Equal(new[] { CommandTypes.Lock, CommandTypes.SessionSet, CommandTypes.Unlock, CommandTypes.SessionSet }, await PollAsync(pc));
    }

    protected async Task A_delivered_unlock_is_not_sent_again_after_a_newer_lock()
    {
        var pc = await AddPcAsync(session: true);
        // Delivered 20 minutes ago and never acknowledged: it would be sent again (30 s), but a lock came after it
        var ids = await QueueAsync(pc, (CommandTypes.Unlock, null, 0, "delivered"), (CommandTypes.Lock, null, 1, "pending"));

        Assert.Equal(new[] { CommandTypes.Lock }, await PollAsync(pc, max: 1));
        Assert.Equal("superseded", await StatusAsync(ids[0]));
    }
}

public sealed class SqliteStaleCommandTests : StaleCommandDbTestsBase
{
    public SqliteStaleCommandTests() : base(() => new SqliteFileDb()) { }

    [Fact] public Task Moved_session() => The_unlock_of_a_moved_session_never_runs();
    [Fact] public Task Lock_wins_a_tie() => A_lock_wins_over_an_unlock_of_the_same_time();
    [Fact] public Task Unlock_needs_a_session() => An_unlock_for_a_session_runs_only_while_a_session_runs_on_the_pc();
    [Fact] public Task Running_session() => A_running_session_gets_its_unlock_and_every_end_after_it();
    [Fact] public Task Delivered_unlock() => A_delivered_unlock_is_not_sent_again_after_a_newer_lock();
}

public sealed class PostgresStaleCommandTests : StaleCommandDbTestsBase
{
    public PostgresStaleCommandTests() : base(() => new PostgresDb()) { }

    [PostgresFact] public Task Moved_session() => The_unlock_of_a_moved_session_never_runs();
    [PostgresFact] public Task Lock_wins_a_tie() => A_lock_wins_over_an_unlock_of_the_same_time();
    [PostgresFact] public Task Unlock_needs_a_session() => An_unlock_for_a_session_runs_only_while_a_session_runs_on_the_pc();
    [PostgresFact] public Task Running_session() => A_running_session_gets_its_unlock_and_every_end_after_it();
    [PostgresFact] public Task Delivered_unlock() => A_delivered_unlock_is_not_sent_again_after_a_newer_lock();
}
