using System.Net;
using System.Net.Http.Json;
using System.Text.Json;
using Cms.Server.Auth;
using Cms.Server.Controllers;
using Cms.Server.Data;
using Cms.Server.Devices;
using Cms.Server.Repositories;
using Cms.Shared;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using Xunit;

namespace Cms.Server.Tests;

/// <summary>The server waits only 1 s for the PC (the tests of "no answer").</summary>
public sealed class QuickProcessFactory : CmsFactory
{
    protected override IDictionary<string, string?> Settings => new Dictionary<string, string?>(base.Settings)
    {
        ["RemoteProcesses:WaitSeconds"] = "1",
    };
}

/// <summary>Helpers: the test plays the agent of the PC (polls the command, acknowledges it with a result).</summary>
public abstract class RemoteProcessTestBase : ApiTestBase
{
    protected static readonly DateTimeOffset Started = new(2026, 11, 29, 17, 30, 0, TimeSpan.Zero);

    protected RemoteProcessTestBase(CmsFactory factory) : base(factory) { }

    protected async Task<TestPc> OnlinePcAsync()
    {
        var pc = await TestPc.AddAsync(_factory);
        await pc.HeartbeatAsync();
        return pc;
    }

    protected static async Task<JsonElement> NextCommandAsync(TestPc pc, string type)
    {
        for (var i = 0; i < 200; i++)
        {
            var cmd = (await pc.PollAsync()).FirstOrDefault(c => c.GetProperty("type").GetString() == type);
            if (cmd.ValueKind == JsonValueKind.Object) return cmd;
            await Task.Delay(25);
        }
        throw new TimeoutException($"No {type} command for {pc.Hostname}");
    }

    protected static async Task AckAsync(TestPc pc, JsonElement cmd, string status, string? result)
    {
        var res = await pc.PostAsync($"/api/devices/{pc.Id}/commands/{cmd.GetProperty("id").GetString()}/ack", new { status, result });
        Assert.Equal(HttpStatusCode.OK, res.StatusCode);
    }

    protected static string AgentList() => RemoteProcesses.Serialize(new RemoteProcessList(Started.AddHours(1), 1, 3, false, new[]
    {
        new RemoteProcess(4321, "cs2", 1, 4096.5, Started, 41.2, "Counter-Strike 2", false, ProcessKinds.App),
        new RemoteProcess(800, "explorer", 1, 120, Started, 0.1, null, false, ProcessKinds.App), // a wrong flag: the server protects it
        new RemoteProcess(4, "System", 0, 0.1, null, null, null, true, ProcessKinds.System),
    }));

    protected async Task<List<JsonElement>> AuditAsync(TestPc pc)
    {
        var owner = await _factory.LoginOwnerAsync();
        return (await owner.GetFromJsonAsync<JsonElement>("/api/audit?action=device.")).EnumerateArray()
            .Where(a => a.GetProperty("targetId").GetString() == pc.Id.ToString()).ToList();
    }

    protected static JsonElement Details(JsonElement entry) => JsonDocument.Parse(entry.GetProperty("detailsJson").GetString()!).RootElement;

    protected async Task<List<CommandEntity>> CommandsAsync(TestPc pc)
    {
        using var scope = _factory.Services.CreateScope();
        var db = scope.ServiceProvider.GetRequiredService<CmsDbContext>();
        return await db.Commands.AsNoTracking().Where(c => c.DeviceId == pc.Id).ToListAsync();
    }
}

/// <summary>Remote process list and kill (SPEC v1): Owner, Manager and Tech; the PC answers through the command queue.</summary>
public sealed class RemoteProcessTests : RemoteProcessTestBase, IClassFixture<CmsFactory>
{
    public RemoteProcessTests(CmsFactory factory) : base(factory) { }

    [Fact]
    public async Task Owner_manager_and_tech_see_the_list_the_cashier_gets_a_clear_403()
    {
        var pc = await OnlinePcAsync();
        var cashier = await StaffAsync(StaffRoles.Cashier);
        foreach (var res in new[]
                 {
                     await cashier.PostAsync($"/api/devices/{pc.Id}/processes", null),
                     await cashier.PostAsJsonAsync($"/api/devices/{pc.Id}/processes/kill", new { pid = 4321, name = "cs2" }),
                 })
        {
            Assert.Equal(HttpStatusCode.Forbidden, res.StatusCode);
            Assert.Equal("processes_forbidden", await CodeAsync(res));
        }
        // Windows test 2026-11-30 (LOW 3): the refused kill of a signed-in staff member is audited (the list view is not)
        var refused = (await AuditAsync(pc)).Single();
        Assert.Equal(("device.process_kill", $"Process cs2 (pid 4321) on {pc.Hostname}: refused, only the owner, a manager or a technician may end a process",
                "Cashier", "forbidden"),
            (refused.GetProperty("action").GetString(), refused.GetProperty("summary").GetString(), refused.GetProperty("actorRole").GetString(),
                Details(refused).GetProperty("outcome").GetString()));
        Assert.Equal(HttpStatusCode.Forbidden, (await cashier.PostAsJsonAsync($"/api/devices/{Guid.NewGuid()}/processes/kill", new { pid = 1, name = "cs2" })).StatusCode);

        // Only through the own endpoints, never the generic command queue
        var owner = await _factory.LoginOwnerAsync();
        foreach (var type in new[] { "processes", "kill" })
            Assert.Equal(HttpStatusCode.BadRequest, (await owner.PostAsJsonAsync($"/api/devices/{pc.Id}/commands", new { type, payload = new { pid = 4 } })).StatusCode);
        Assert.Empty(await CommandsAsync(pc));

        foreach (var staff in new[] { owner, await StaffAsync(StaffRoles.Manager), await StaffAsync(StaffRoles.Tech) })
        {
            var listing = staff.PostAsync($"/api/devices/{pc.Id}/processes", null);
            await AckAsync(pc, await NextCommandAsync(pc, CommandTypes.Processes), "done", AgentList());
            var list = await JsonAsync(await listing);
            Assert.Equal(3, list.GetProperty("processes").GetArrayLength());
        }
    }

    [Fact]
    public async Task The_list_comes_from_the_pc_is_never_stored_and_never_audited()
    {
        var pc = await OnlinePcAsync();
        var tech = await StaffAsync(StaffRoles.Tech);
        var listing = tech.PostAsync($"/api/devices/{pc.Id}/processes", null);
        var cmd = await NextCommandAsync(pc, CommandTypes.Processes);
        Assert.Equal(JsonValueKind.Null, cmd.GetProperty("payload").ValueKind);
        await AckAsync(pc, cmd, "done", AgentList());
        var list = await JsonAsync(await listing);

        Assert.Equal((pc.Hostname, 1, 3, false, false), (list.GetProperty("hostname").GetString(), list.GetProperty("sessionId").GetInt32(),
            list.GetProperty("total").GetInt32(), list.GetProperty("truncated").GetBoolean(), list.GetProperty("simulated").GetBoolean()));
        var rows = list.GetProperty("processes").EnumerateArray().ToDictionary(r => r.GetProperty("name").GetString()!);
        Assert.Equal(("Counter-Strike 2", 4096.5, 41.2, false, "app"), (rows["cs2"].GetProperty("windowTitle").GetString(), rows["cs2"].GetProperty("memoryMb").GetDouble(),
            rows["cs2"].GetProperty("cpuPercent").GetDouble(), rows["cs2"].GetProperty("protected").GetBoolean(), rows["cs2"].GetProperty("kind").GetString()));
        Assert.Equal(Started, rows["cs2"].GetProperty("startedUtc").GetDateTimeOffset());
        // Defence in depth: a protected name is protected whatever the PC says
        Assert.Equal((true, "system"), (rows["explorer"].GetProperty("protected").GetBoolean(), rows["explorer"].GetProperty("kind").GetString()));
        Assert.Equal(JsonValueKind.Null, rows["System"].GetProperty("startedUtc").ValueKind);

        Assert.DoesNotContain(await CommandsAsync(pc), c => c.Type == CommandTypes.Processes); // the row with the list is gone
        Assert.Empty(await AuditAsync(pc));
    }

    [Fact]
    public async Task An_old_agent_and_a_silent_lock_screen_get_clear_codes()
    {
        var pc = await OnlinePcAsync();
        var owner = await _factory.LoginOwnerAsync();

        var listing = owner.PostAsync($"/api/devices/{pc.Id}/processes", null);
        await AckAsync(pc, await NextCommandAsync(pc, CommandTypes.Processes), "ignored", "Unknown command");
        var old = await listing;
        Assert.Equal((HttpStatusCode.Conflict, "agent_outdated"), (old.StatusCode, await CodeAsync(old)));

        var killing = owner.PostAsJsonAsync($"/api/devices/{pc.Id}/processes/kill", new { pid = 4321, name = "cs2", startedUtc = Started });
        await AckAsync(pc, await NextCommandAsync(pc, CommandTypes.Kill), "ignored", "Unknown command");
        var oldKill = await killing;
        Assert.Equal((HttpStatusCode.Conflict, "agent_outdated"), (oldKill.StatusCode, await CodeAsync(oldKill)));

        listing = owner.PostAsync($"/api/devices/{pc.Id}/processes", null);
        await AckAsync(pc, await NextCommandAsync(pc, CommandTypes.Processes), "failed", RemoteProcesses.Error(RemoteProcessErrors.LockScreenUnavailable));
        var silent = await listing;
        Assert.Equal((HttpStatusCode.ServiceUnavailable, "lock_screen_unavailable"), (silent.StatusCode, await CodeAsync(silent)));

        listing = owner.PostAsync($"/api/devices/{pc.Id}/processes", null);
        await AckAsync(pc, await NextCommandAsync(pc, CommandTypes.Processes), "done", "{\"processes\": 5}");
        var broken = await listing;
        Assert.Equal((HttpStatusCode.BadGateway, "pc_error"), (broken.StatusCode, await CodeAsync(broken)));

        var audit = (await AuditAsync(pc)).Select(a => a.GetProperty("summary").GetString()).ToList();
        Assert.Contains($"Process cs2 (pid 4321) on {pc.Hostname}: not ended, the PC software is too old for this command", audit);
    }

    [Fact]
    public async Task Offline_pending_and_unknown_pcs_answer_at_once()
    {
        var owner = await _factory.LoginOwnerAsync();
        var offline = await TestPc.AddAsync(_factory); // no heartbeat
        foreach (var res in new[]
                 {
                     await owner.PostAsync($"/api/devices/{offline.Id}/processes", null),
                     await owner.PostAsJsonAsync($"/api/devices/{offline.Id}/processes/kill", new { pid = 4321, name = "cs2" }),
                 })
            Assert.Equal((HttpStatusCode.Conflict, "pc_offline"), (res.StatusCode, await CodeAsync(res)));
        Assert.Empty(await CommandsAsync(offline));
        Assert.Empty(await AuditAsync(offline)); // nothing went to the PC: not audited (docs/Architecture.md, storage and audit)

        var pending = await TestPc.AddAsync(_factory, status: DeviceStatuses.Pending);
        await pending.HeartbeatAsync();
        Assert.Equal("device_not_approved", await CodeAsync(await owner.PostAsync($"/api/devices/{pending.Id}/processes", null)));
        Assert.Equal(HttpStatusCode.NotFound, (await owner.PostAsync($"/api/devices/{Guid.NewGuid()}/processes", null)).StatusCode);
    }

    [Fact]
    public async Task One_list_request_per_pc_at_a_time()
    {
        var pc = await OnlinePcAsync();
        var owner = await _factory.LoginOwnerAsync();
        var first = owner.PostAsync($"/api/devices/{pc.Id}/processes", null);
        var cmd = await NextCommandAsync(pc, CommandTypes.Processes);
        var second = await owner.PostAsync($"/api/devices/{pc.Id}/processes", null);
        Assert.Equal((HttpStatusCode.TooManyRequests, "processes_busy"), (second.StatusCode, await CodeAsync(second)));
        await AckAsync(pc, cmd, "done", AgentList());
        await JsonAsync(await first);

        var again = owner.PostAsync($"/api/devices/{pc.Id}/processes", null);
        await AckAsync(pc, await NextCommandAsync(pc, CommandTypes.Processes), "done", AgentList());
        await JsonAsync(await again);
    }

    [Fact]
    public async Task A_kill_goes_to_the_pc_with_the_start_time_and_is_audited_with_the_session()
    {
        var pc = await OnlinePcAsync();
        var owner = await _factory.LoginOwnerAsync();
        await JsonAsync(await owner.PostAsJsonAsync("/api/tariffs", new { name = "Kill " + Guid.NewGuid().ToString("N")[..4], pricePerHour = 60, isDefault = true }));
        await JsonAsync(await owner.PostAsJsonAsync("/api/sessions", new { deviceId = pc.Id, durationMinutes = 30, paymentMethod = "cash" }));
        var tech = await StaffAsync(StaffRoles.Tech);

        var killing = tech.PostAsJsonAsync($"/api/devices/{pc.Id}/processes/kill", new { pid = 4321, name = "cs2.exe", startedUtc = Started });
        var cmd = await NextCommandAsync(pc, CommandTypes.Kill);
        Assert.Equal(new KillTarget(4321, "cs2", Started), RemoteProcesses.ParseTarget(cmd.GetProperty("payload")));
        await AckAsync(pc, cmd, "done", RemoteProcesses.Serialize(new KillResult(KillOutcomes.Killed, 4321, "cs2")));
        var view = await JsonAsync(await killing);
        Assert.Equal(("killed", 4321, "cs2", pc.Hostname, false), (view.GetProperty("outcome").GetString(), view.GetProperty("pid").GetInt32(),
            view.GetProperty("name").GetString(), view.GetProperty("hostname").GetString(), view.GetProperty("simulated").GetBoolean()));

        // The process was gone already: an answer, not an error
        killing = tech.PostAsJsonAsync($"/api/devices/{pc.Id}/processes/kill", new { pid = 4321, name = "cs2", startedUtc = Started });
        await AckAsync(pc, await NextCommandAsync(pc, CommandTypes.Kill), "done", RemoteProcesses.Serialize(new KillResult(KillOutcomes.NotFound, 4321, "cs2", "exited")));
        Assert.Equal("not_found", (await JsonAsync(await killing)).GetProperty("outcome").GetString());

        killing = tech.PostAsJsonAsync($"/api/devices/{pc.Id}/processes/kill", new { pid = 4400, name = "anticheat" });
        await AckAsync(pc, await NextCommandAsync(pc, CommandTypes.Kill), "done", RemoteProcesses.Serialize(new KillResult(KillOutcomes.Failed, 4400, "anticheat", "Access is denied.")));
        var failed = await JsonAsync(await killing);
        Assert.Equal(("failed", "Access is denied."), (failed.GetProperty("outcome").GetString(), failed.GetProperty("reason").GetString()));

        var audit = await AuditAsync(pc);
        var kills = audit.Where(a => a.GetProperty("action").GetString() == "device.process_kill").ToList();
        Assert.Equal(3, kills.Count);
        var summaries = kills.Select(a => a.GetProperty("summary").GetString()).ToList();
        Assert.Contains($"Process cs2 (pid 4321) ended on {pc.Hostname} during the session of a guest", summaries);
        Assert.Contains($"Process cs2 (pid 4321) on {pc.Hostname}: not ended, it ended already or the id belongs to another process now", summaries);
        Assert.Contains($"Process anticheat (pid 4400) on {pc.Hostname}: could not be ended during the session of a guest: Access is denied.", summaries);
        Assert.All(kills, a => Assert.Equal("Tech", a.GetProperty("actorRole").GetString()));
    }

    [Fact]
    public async Task Protected_names_and_bad_requests_never_reach_the_pc()
    {
        var pc = await OnlinePcAsync();
        var owner = await _factory.LoginOwnerAsync();
        foreach (var body in new object[] { new { pid = 0, name = "cs2" }, new { pid = 12, name = "" }, new { pid = 12, name = new string('x', 300) } })
        {
            var res = await owner.PostAsJsonAsync($"/api/devices/{pc.Id}/processes/kill", body);
            Assert.Equal((HttpStatusCode.BadRequest, "bad_kill_request"), (res.StatusCode, await CodeAsync(res)));
        }
        foreach (var name in new[] { "lsass.exe", "explorer", "Cms.Launcher", "csrss" })
        {
            var res = await owner.PostAsJsonAsync($"/api/devices/{pc.Id}/processes/kill", new { pid = 700, name });
            Assert.Equal((HttpStatusCode.Conflict, "process_protected"), (res.StatusCode, await CodeAsync(res)));
        }
        Assert.Empty(await CommandsAsync(pc));
        var refused = (await AuditAsync(pc)).Where(a => a.GetProperty("action").GetString() == "device.process_kill").Select(a => a.GetProperty("summary").GetString()).ToList();
        Assert.Contains($"Process lsass (pid 700) on {pc.Hostname}: refused, a protected Windows or club process", refused);
        Assert.Equal(4, refused.Count);
    }
}

/// <summary>No answer from the PC within the wait (1 s here): a clear timeout; a list row is removed, a kill never runs later.</summary>
public sealed class RemoteProcessTimeoutTests : RemoteProcessTestBase, IClassFixture<QuickProcessFactory>
{
    public RemoteProcessTimeoutTests(QuickProcessFactory factory) : base(factory) { }

    [Fact]
    public async Task A_silent_pc_gives_a_timeout_and_leaves_nothing_behind()
    {
        var pc = await OnlinePcAsync();
        var owner = await _factory.LoginOwnerAsync();
        var list = await owner.PostAsync($"/api/devices/{pc.Id}/processes", null);
        Assert.Equal((HttpStatusCode.GatewayTimeout, "pc_timeout"), (list.StatusCode, await CodeAsync(list)));
        Assert.Empty(await CommandsAsync(pc));

        var kill = await owner.PostAsJsonAsync($"/api/devices/{pc.Id}/processes/kill", new { pid = 4321, name = "cs2", startedUtc = Started });
        Assert.Equal((HttpStatusCode.GatewayTimeout, "pc_timeout"), (kill.StatusCode, await CodeAsync(kill)));
        Assert.Equal("expired", (await CommandsAsync(pc)).Single(c => c.Type == CommandTypes.Kill).Status);
        Assert.DoesNotContain(await pc.PollAsync(), c => c.GetProperty("type").GetString() == CommandTypes.Kill); // never runs later
        Assert.Contains((await AuditAsync(pc)).Select(a => a.GetProperty("summary").GetString()),
            s => s == $"Process cs2 (pid 4321) on {pc.Hostname}: no answer from the PC in 1 s; the command was cancelled");
    }
}

/// <summary>The repository never stores a process list and wakes the waiting request; the clean-up removes old list rows.</summary>
public abstract class RemoteProcessStorageTestsBase : IDisposable
{
    private readonly Lazy<IParallelDb> _db;

    protected RemoteProcessStorageTestsBase(Func<IParallelDb> create) => _db = new Lazy<IParallelDb>(create);

    public void Dispose()
    {
        if (_db.IsValueCreated) _db.Value.Dispose();
    }

    private async Task<Guid> DeviceAsync()
    {
        await using var db = _db.Value.NewContext();
        var device = new DeviceEntity { Id = Guid.NewGuid(), Hostname = "PC-01", DeviceKey = "sha256:" + Guid.NewGuid(), Status = "approved" };
        db.Devices.Add(device);
        await db.SaveChangesAsync();
        return device.Id;
    }

    protected async Task The_list_is_never_stored_and_the_kill_result_is()
    {
        var deviceId = await DeviceAsync();
        var waits = new CommandWaits();
        await using var db = _db.Value.NewContext();
        var repo = new EfDeviceRepository(db, new DeviceRuntimeState(), waits: waits);

        var list = repo.EnqueueCommand(deviceId, new EnqueueCommandRequest(CommandTypes.Processes, null))!;
        var answer = waits.Wait(list.Id);
        Assert.True(repo.AckCommand(deviceId, list.Id, new AckCommandRequest("done", "{\"processes\":[]}")));
        Assert.Equal("{\"processes\":[]}", (await answer.WaitAsync(TimeSpan.FromSeconds(5))).Result);

        var kill = repo.EnqueueCommand(deviceId, new EnqueueCommandRequest(CommandTypes.Kill, new KillTarget(5, "cs2", null)))!;
        // An answer that comes before the request waits for it is kept for it
        Assert.True(repo.AckCommand(deviceId, kill.Id, new AckCommandRequest("done", "{\"outcome\":\"killed\"}")));
        Assert.Equal("done", (await waits.Wait(kill.Id).WaitAsync(TimeSpan.FromSeconds(5))).Status);
        waits.Forget(list.Id);
        waits.Forget(kill.Id);

        await using var check = _db.Value.NewContext();
        var rows = await check.Commands.AsNoTracking().ToDictionaryAsync(c => c.Type);
        Assert.Equal(("done", (string?)null), (rows[CommandTypes.Processes].Status, rows[CommandTypes.Processes].Result));
        Assert.Equal("{\"outcome\":\"killed\"}", rows[CommandTypes.Kill].Result);
    }

    protected async Task Old_list_rows_are_removed_by_the_clean_up()
    {
        var deviceId = await DeviceAsync();
        var now = DateTimeOffset.UtcNow;
        await using (var db = _db.Value.NewContext())
        {
            CommandEntity Cmd(string type, string status, DateTimeOffset at) => new() { Id = Guid.NewGuid(), DeviceId = deviceId, Type = type, Status = status, CreatedUtc = at };
            db.Commands.AddRange(Cmd(CommandTypes.Processes, "done", now.AddMinutes(-11)), Cmd(CommandTypes.Processes, "delivered", now.AddMinutes(-30)),
                Cmd(CommandTypes.Processes, "pending", now.AddMinutes(-1)), Cmd(CommandTypes.Kill, "done", now.AddMinutes(-11)), Cmd("lock", "done", now.AddMinutes(-11)));
            await db.SaveChangesAsync();
        }
        await using (var db = _db.Value.NewContext())
            Assert.Equal(new RetentionResult(0, 0, 2), await RetentionService.RunOnceAsync(db, new RetentionOptions(), now));
        await using var check = _db.Value.NewContext();
        var left = await check.Commands.AsNoTracking().Select(c => c.Type).ToListAsync();
        Assert.Equal(new[] { "kill", "lock", "processes" }, left.Order());
    }
}

public sealed class SqliteRemoteProcessStorageTests : RemoteProcessStorageTestsBase
{
    public SqliteRemoteProcessStorageTests() : base(() => new SqliteFileDb()) { }

    [Fact] public Task Not_stored() => The_list_is_never_stored_and_the_kill_result_is();
    [Fact] public Task Clean_up() => Old_list_rows_are_removed_by_the_clean_up();
}

public sealed class PostgresRemoteProcessStorageTests : RemoteProcessStorageTestsBase
{
    public PostgresRemoteProcessStorageTests() : base(() => new PostgresDb()) { }

    [PostgresFact] public Task Not_stored() => The_list_is_never_stored_and_the_kill_result_is();
    [PostgresFact] public Task Clean_up() => Old_list_rows_are_removed_by_the_clean_up();
}
