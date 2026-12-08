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

    /// <summary>Moves the queue time of the commands of a PC into the past (the time that staff clicked).</summary>
    private async Task AgeAsync(Guid deviceId, TimeSpan age)
    {
        using var scope = _factory.Services.CreateScope();
        var db = scope.ServiceProvider.GetRequiredService<CmsDbContext>();
        foreach (var command in await db.Commands.Where(c => c.DeviceId == deviceId).ToListAsync())
            command.CreatedUtc = command.CreatedUtc - age;
        await db.SaveChangesAsync();
    }

    [Fact]
    public async Task An_old_restart_shutdown_or_log_off_never_runs_when_the_pc_comes_back()
    {
        var owner = await _factory.LoginOwnerAsync();
        var a = await TestPc.AddAsync(_factory);
        var b = await TestPc.AddAsync(_factory);
        var c = await TestPc.AddAsync(_factory);

        // A is off; staff click Shutdown, and somebody starts A by hand 20 minutes later: it does not shut down at once
        await JsonAsync(await owner.PostAsJsonAsync($"/api/devices/{a.Id}/power", new { action = "shutdown" }));
        await AgeAsync(a.Id, TimeSpan.FromMinutes(20));
        Assert.Empty(await a.PollAsync());
        Assert.Equal("expired", await StatusAsync(a.Id, CommandTypes.Shutdown));

        // B hangs; staff click Reboot and Log off 2 minutes before somebody restarts B by hand: B started after the clicks
        await b.HeartbeatAsync(uptime: "05:00:00");
        await JsonAsync(await owner.PostAsJsonAsync($"/api/devices/{b.Id}/power", new { action = "reboot" }));
        await JsonAsync(await owner.PostAsJsonAsync($"/api/devices/{b.Id}/commands", new { type = "logoff" }));
        await AgeAsync(b.Id, TimeSpan.FromMinutes(2));
        await b.HeartbeatAsync(uptime: "00:00:40"); // the agent sends a heartbeat before its first poll
        Assert.Empty(await b.PollAsync());
        Assert.Equal("superseded", await StatusAsync(b.Id, CommandTypes.Restart));
        Assert.Equal("superseded", await StatusAsync(b.Id, CommandTypes.Logoff));

        // C is online: a reboot runs at once, as before
        await c.HeartbeatAsync();
        await JsonAsync(await owner.PostAsJsonAsync($"/api/devices/{c.Id}/power", new { action = "reboot" }));
        Assert.Equal(new[] { CommandTypes.Restart }, Types(await c.PollAsync()));
    }
}

/// <summary>The delivery rules of the command queue (EfDeviceRepository.PollCommands) on SQLite and PostgreSQL.</summary>
public abstract class StaleCommandDbTestsBase : IDisposable
{
    private readonly Lazy<IParallelDb> _db;
    /// <summary>Whole seconds, so PostgreSQL (microseconds) and SQLite (text) store the same order.</summary>
    private readonly DateTimeOffset _t0 = new(DateTimeOffset.UtcNow.AddMinutes(-20).UtcTicks / TimeSpan.TicksPerSecond * TimeSpan.TicksPerSecond, TimeSpan.Zero);

    /// <summary>The in-memory state of the server process (the start time of Windows from the heartbeat).</summary>
    private readonly DeviceRuntimeState _runtime = new();
    private readonly Dictionary<Guid, string> _keys = new();

    protected StaleCommandDbTestsBase(Func<IParallelDb> create) => _db = new Lazy<IParallelDb>(create);

    public void Dispose()
    {
        if (_db.IsValueCreated) _db.Value.Dispose();
    }

    private async Task<Guid> AddPcAsync(bool session)
    {
        await using var db = _db.Value.NewContext();
        var key = DeviceKeys.Generate();
        var device = new DeviceEntity { Id = Guid.NewGuid(), Hostname = "PC-" + Guid.NewGuid().ToString("N")[..6], DeviceKey = DeviceKeys.Hash(key), Status = DeviceStatuses.Approved };
        _keys[device.Id] = key;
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
        var repo = new EfDeviceRepository(db, _runtime);
        var commands = repo.PollCommands(deviceId, max).ToList();
        foreach (var c in commands) repo.AckCommand(deviceId, c.Id, new Cms.Server.Controllers.AckCommandRequest("done", null));
        return commands.Select(c => c.Type).ToList();
    }

    private async Task<string> StatusAsync(Guid id)
    {
        await using var db = _db.Value.NewContext();
        return (await db.Commands.AsNoTracking().SingleAsync(c => c.Id == id)).Status;
    }

    /// <summary>A heartbeat of the agent; uptime = the time since Windows started (Environment.TickCount64 in the agent).</summary>
    private async Task HeartbeatAsync(Guid deviceId, TimeSpan uptime)
    {
        await using var db = _db.Value.NewContext();
        Assert.Equal(DeviceStatuses.Approved, new EfDeviceRepository(db, _runtime).Heartbeat(_keys[deviceId],
            new Cms.Server.Controllers.DeviceHeartbeatRequest(5, 20, "kiosk", "10.3.3.150", uptime)));
    }

    /// <summary>Seconds after t0 (20 minutes ago) for a time this many seconds before now.</summary>
    private int Ago(int seconds) => (int)(DateTimeOffset.UtcNow.AddSeconds(-seconds) - _t0).TotalSeconds;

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

    protected async Task A_power_command_runs_only_soon_after_staff_sent_it()
    {
        var pc = await AddPcAsync(session: false);
        var ids = await QueueAsync(pc,
            (CommandTypes.Lock, null, Ago(20 * 60), "pending"), (CommandTypes.Shutdown, null, Ago(20 * 60), "pending"),
            (CommandTypes.Logoff, null, Ago(4 * 60), "pending"), (CommandTypes.Restart, null, Ago(60), "pending"));

        // Retention:PowerCommandExpireMinutes (3): the restart of a minute ago runs; a lock is not a power command
        Assert.Equal(new[] { CommandTypes.Lock, CommandTypes.Restart }, await PollAsync(pc));
        Assert.Equal(("expired", "expired"), (await StatusAsync(ids[1]), await StatusAsync(ids[2])));
    }

    protected async Task A_pc_that_started_after_the_power_command_does_not_run_it()
    {
        var pc = await AddPcAsync(session: false);
        var ids = await QueueAsync(pc,
            (CommandTypes.Restart, null, Ago(60), "pending"), (CommandTypes.Logoff, null, Ago(60), "pending"),
            (CommandTypes.Lock, null, Ago(60), "pending"), (CommandTypes.Shutdown, null, Ago(5), "pending"));
        await HeartbeatAsync(pc, TimeSpan.FromSeconds(30)); // Windows started 30 s ago

        // Sent before the start: not run. The lock runs as before; the shutdown sent after the start runs
        Assert.Equal(new[] { CommandTypes.Lock, CommandTypes.Shutdown }, await PollAsync(pc));
        Assert.Equal(("superseded", "superseded"), (await StatusAsync(ids[0]), await StatusAsync(ids[1])));

        // A delivered restart that was never acknowledged is not sent again after the PC restarted (no restart loop)
        var again = await QueueAsync(pc, (CommandTypes.Restart, null, Ago(40), "delivered")); // due to be sent again (30 s)
        await HeartbeatAsync(pc, TimeSpan.FromSeconds(10));
        Assert.Empty(await PollAsync(pc));
        Assert.Equal("superseded", await StatusAsync(again[0]));
    }

    protected async Task Without_a_known_start_only_the_time_limit_decides()
    {
        var silent = await AddPcAsync(session: false); // no heartbeat since the server started
        await QueueAsync(silent, (CommandTypes.Restart, null, Ago(60), "pending"));
        Assert.Equal(new[] { CommandTypes.Restart }, await PollAsync(silent));

        var noUptime = await AddPcAsync(session: false); // a heartbeat without the uptime field (0)
        await QueueAsync(noUptime, (CommandTypes.Restart, null, Ago(60), "pending"));
        await HeartbeatAsync(noUptime, TimeSpan.Zero);
        Assert.Equal(new[] { CommandTypes.Restart }, await PollAsync(noUptime));

        var online = await AddPcAsync(session: false); // Windows runs for 5 hours: a click of now runs
        await HeartbeatAsync(online, TimeSpan.FromHours(5));
        await QueueAsync(online, (CommandTypes.Shutdown, null, Ago(1), "pending"));
        Assert.Equal(new[] { CommandTypes.Shutdown }, await PollAsync(online));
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
    [Fact] public Task Power_time_limit() => A_power_command_runs_only_soon_after_staff_sent_it();
    [Fact] public Task Power_after_start() => A_pc_that_started_after_the_power_command_does_not_run_it();
    [Fact] public Task Power_no_start() => Without_a_known_start_only_the_time_limit_decides();
}

public sealed class PostgresStaleCommandTests : StaleCommandDbTestsBase
{
    public PostgresStaleCommandTests() : base(() => new PostgresDb()) { }

    [PostgresFact] public Task Moved_session() => The_unlock_of_a_moved_session_never_runs();
    [PostgresFact] public Task Lock_wins_a_tie() => A_lock_wins_over_an_unlock_of_the_same_time();
    [PostgresFact] public Task Unlock_needs_a_session() => An_unlock_for_a_session_runs_only_while_a_session_runs_on_the_pc();
    [PostgresFact] public Task Running_session() => A_running_session_gets_its_unlock_and_every_end_after_it();
    [PostgresFact] public Task Delivered_unlock() => A_delivered_unlock_is_not_sent_again_after_a_newer_lock();
    [PostgresFact] public Task Power_time_limit() => A_power_command_runs_only_soon_after_staff_sent_it();
    [PostgresFact] public Task Power_after_start() => A_pc_that_started_after_the_power_command_does_not_run_it();
    [PostgresFact] public Task Power_no_start() => Without_a_known_start_only_the_time_limit_decides();
}
