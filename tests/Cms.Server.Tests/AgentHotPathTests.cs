using System.Net;
using System.Net.Http.Json;
using System.Text.Json;
using Cms.Server.Auth;
using Cms.Server.Data;
using Cms.Server.Devices;
using Cms.Server.Repositories;
using Cms.Shared;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using Xunit;

namespace Cms.Server.Tests;

/// <summary>
/// The agent hot path in memory (Devices/AgentHotPath) never answers from an old value: every write of the server process
/// (API, SaveChanges in a transaction, ExecuteUpdate, raw SQL) is seen by the very next agent request.
/// </summary>
public sealed class AgentHotPathTests : ApiTestBase, IClassFixture<CmsFactory>
{
    public AgentHotPathTests(CmsFactory factory) : base(factory) { }

    [Fact]
    public async Task A_new_command_reaches_the_next_poll_after_empty_polls_from_memory()
    {
        var owner = await _factory.LoginOwnerAsync();
        var pc = await TestPc.AddAsync(_factory);
        Assert.Empty(await pc.PollAsync());
        Assert.Empty(await pc.PollAsync()); // from memory now
        Assert.True(_factory.Services.GetRequiredService<AgentHotPath>().NoCommands(pc.Id));

        await JsonAsync(await owner.PostAsJsonAsync($"/api/devices/{pc.Id}/commands", new { type = "message", payload = new { text = "Hello" } }));
        var commands = await pc.PollAsync();
        Assert.Equal("message", Assert.Single(commands).GetProperty("type").GetString());
        // Delivered and not acknowledged: the queue is read again (re-delivery after 30 s), never from memory
        Assert.False(_factory.Services.GetRequiredService<AgentHotPath>().NoCommands(pc.Id));
        var id = commands[0].GetProperty("id").GetGuid();
        Assert.Equal(HttpStatusCode.OK, (await pc.PostAsync($"/api/devices/{pc.Id}/commands/{id}/ack", new { status = "done" })).StatusCode);
        Assert.Empty(await pc.PollAsync());
        Assert.True(_factory.Services.GetRequiredService<AgentHotPath>().NoCommands(pc.Id));
    }

    [Fact]
    public async Task A_command_of_an_open_transaction_is_delivered_after_the_commit()
    {
        var pc = await TestPc.AddAsync(_factory);
        Assert.Empty(await pc.PollAsync());
        using var scope = _factory.Services.CreateScope();
        var db = scope.ServiceProvider.GetRequiredService<CmsDbContext>();
        await using (var tx = await db.Database.BeginTransactionAsync())
        {
            new EfDeviceRepository(db).EnqueueCommand(pc.Id, new Cms.Server.Controllers.EnqueueCommandRequest(CommandTypes.Lock, null));
            Assert.Empty(await pc.PollAsync()); // not committed yet: the poll reads the old queue
            await tx.CommitAsync();
        }
        Assert.Equal(CommandTypes.Lock, Assert.Single(await pc.PollAsync()).GetProperty("type").GetString());
    }

    [Fact]
    public async Task A_revoked_key_fails_on_the_next_request()
    {
        var owner = await _factory.LoginOwnerAsync();
        var pc = await TestPc.AddAsync(_factory);
        Assert.Empty(await pc.PollAsync());
        Assert.Equal(HttpStatusCode.OK, (await owner.PostAsync($"/api/devices/{pc.Id}/revoke", null)).StatusCode);
        Assert.Equal(HttpStatusCode.Unauthorized, (await pc.GetAsync($"/api/devices/{pc.Id}/commands")).StatusCode);
    }

    [Fact]
    public async Task A_status_changed_by_ExecuteUpdate_or_raw_sql_is_seen_on_the_next_request()
    {
        var pc = await TestPc.AddAsync(_factory);
        Assert.Empty(await pc.PollAsync());
        using (var scope = _factory.Services.CreateScope())
        {
            var db = scope.ServiceProvider.GetRequiredService<CmsDbContext>();
            await db.Devices.Where(d => d.Id == pc.Id).ExecuteUpdateAsync(s => s.SetProperty(d => d.Status, DeviceStatuses.Pending));
        }
        // Pending: heartbeats work, commands do not (403)
        Assert.Equal(DeviceStatuses.Pending, (await pc.HeartbeatAsync()).GetProperty("status").GetString());
        Assert.Equal(HttpStatusCode.Forbidden, (await pc.GetAsync($"/api/devices/{pc.Id}/commands")).StatusCode);

        using (var scope = _factory.Services.CreateScope())
        {
            var db = scope.ServiceProvider.GetRequiredService<CmsDbContext>();
            await db.Database.ExecuteSqlRawAsync("UPDATE \"Devices\" SET \"Status\" = 'revoked' WHERE \"Id\" = {0}", pc.Id);
        }
        Assert.Equal(HttpStatusCode.Unauthorized, (await pc.GetAsync($"/api/devices/{pc.Id}/commands")).StatusCode);
    }

    [Fact]
    public async Task The_heartbeat_follows_every_change_of_settings_and_sessions()
    {
        var owner = await _factory.LoginOwnerAsync();
        var zone = (await JsonAsync(await owner.PostAsJsonAsync("/api/zones", new { name = "Hot " + Guid.NewGuid().ToString("N")[..6] }))).GetProperty("id").GetGuid();
        await JsonAsync(await owner.PostAsJsonAsync("/api/tariffs", new { name = "T " + Guid.NewGuid().ToString("N")[..4], pricePerHour = 60, zoneId = zone }));
        var pc = await TestPc.AddAsync(_factory, zone);
        var language = (await pc.HeartbeatAsync()).GetProperty("client").GetProperty("language").GetString();
        var other = language == "en" ? "uk" : "en";
        Assert.Equal(HttpStatusCode.OK, (await owner.PutAsJsonAsync("/api/settings/language", new { code = other })).StatusCode);
        Assert.Equal(other, (await pc.HeartbeatAsync()).GetProperty("client").GetProperty("language").GetString());
        Assert.Equal(HttpStatusCode.OK, (await owner.PutAsJsonAsync("/api/settings/language", new { code = language })).StatusCode);

        Assert.Equal(JsonValueKind.Null, (await pc.HeartbeatAsync()).GetProperty("session").ValueKind);
        var session = await JsonAsync(await owner.PostAsJsonAsync("/api/sessions", new { deviceId = pc.Id, durationMinutes = 60, paymentMethod = "cash" }));
        var info = (await pc.HeartbeatAsync()).GetProperty("session");
        Assert.Equal(session.GetProperty("id").GetGuid(), info.GetProperty("id").GetGuid());
        await JsonAsync(await owner.PostAsJsonAsync($"/api/sessions/{session.GetProperty("id").GetGuid()}/end", new { paymentMethod = "cash" }));
        Assert.Equal(JsonValueKind.Null, (await pc.HeartbeatAsync()).GetProperty("session").ValueKind);
    }

    [Fact]
    public async Task The_heartbeat_writes_last_seen_ip_and_mac_like_before()
    {
        var pc = await TestPc.AddAsync(_factory);
        await pc.HeartbeatAsync(mac: "aa-bb-cc-dd-ee-01");
        DeviceEntity row;
        using (var scope = _factory.Services.CreateScope())
            row = await scope.ServiceProvider.GetRequiredService<CmsDbContext>().Devices.AsNoTracking().SingleAsync(d => d.Id == pc.Id);
        Assert.NotNull(row.LastSeenUtc);
        Assert.Equal("10.3.3.150", row.LastIp);
        Assert.Equal("AA:BB:CC:DD:EE:01", row.MacAddress);

        // A new MAC address within the 5 s of "last seen" is written at once; "last seen" stays
        await pc.HeartbeatAsync(mac: "aa-bb-cc-dd-ee-02");
        using (var scope = _factory.Services.CreateScope())
        {
            var again = await scope.ServiceProvider.GetRequiredService<CmsDbContext>().Devices.AsNoTracking().SingleAsync(d => d.Id == pc.Id);
            Assert.Equal("AA:BB:CC:DD:EE:02", again.MacAddress);
            Assert.Equal(row.LastSeenUtc, again.LastSeenUtc);
        }
    }
}
