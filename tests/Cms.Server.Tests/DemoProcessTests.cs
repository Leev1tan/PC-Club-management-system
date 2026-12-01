using System.Net;
using System.Net.Http.Json;
using System.Text.Json;
using Cms.Server.Demo;
using Cms.Shared;
using Xunit;

namespace Cms.Server.Tests;

/// <summary>The simulated process lists of the demo PCs: realistic, stable, and a kill follows the rules of a real PC.</summary>
public sealed class DemoProcessTableTests
{
    private static readonly DateTimeOffset Now = new(2026, 11, 29, 19, 0, 0, TimeSpan.Zero);
    private static readonly Guid Pc = Guid.NewGuid();
    private static readonly DateTimeOffset Booted = Now.AddHours(-3);
    private static readonly DemoGameRun Cs2 = new(Guid.NewGuid(), "Counter-Strike 2", "cs2", true, Now.AddMinutes(-20));

    private static DemoPcActivity Playing(Guid session) => new(session, Now.AddMinutes(-40), Cs2);

    private static KillTarget Target(RemoteProcessList list, string name)
    {
        var row = list.Processes.First(p => p.Name == name);
        return new KillTarget(row.Pid, row.Name, row.StartedUtc);
    }

    [Fact]
    public void A_free_pc_runs_only_windows_and_the_club_programs()
    {
        var list = new DemoProcesses(new Random(1)).List(Pc, Booted, new DemoPcActivity(null, null, null), Now);
        Assert.True(list.Simulated);
        Assert.DoesNotContain(list.Processes, p => p.Kind == ProcessKinds.App);
        Assert.Contains(list.Processes, p => p.Name == "Cms.Launcher" && p.Kind == ProcessKinds.Club && p.Protected);
        Assert.Contains(list.Processes, p => p.Name == "Cms.Agent.Service" && p.SessionId == 0 && p.StartedUtc == null);
        Assert.Contains(list.Processes, p => p.Name == "explorer" && p.Kind == ProcessKinds.System && p.StartedUtc != null);
        Assert.Contains(list.Processes, p => p.Name == "System" && p.Pid == 4);
        Assert.Equal(list.Processes.Count, list.Processes.Select(p => p.Pid).Distinct().Count());
    }

    [Fact]
    public void A_session_runs_steam_the_game_discord_and_a_browser_with_stable_pids()
    {
        var sim = new DemoProcesses(new Random(2));
        var session = Guid.NewGuid();
        var first = sim.List(Pc, Booted, Playing(session), Now);
        var second = sim.List(Pc, Booted, Playing(session), Now.AddSeconds(30));
        var game = Assert.Single(first.Processes, p => p.Name == "cs2");
        Assert.Equal(("Counter-Strike 2", false, ProcessKinds.App, Cs2.StartUtc.AddSeconds(3)), (game.WindowTitle, game.Protected, game.Kind, game.StartedUtc));
        Assert.InRange(game.CpuPercent!.Value, 20, 75);
        Assert.True(game.MemoryMb >= 2000);
        foreach (var name in new[] { "steam", "steamwebhelper", "Discord", "chrome" }) Assert.Contains(first.Processes, p => p.Name == name && !p.Protected);
        Assert.Equal(first.Processes.Select(p => (p.Pid, p.Name, p.StartedUtc)).Order(), second.Processes.Select(p => (p.Pid, p.Name, p.StartedUtc)).Order());
        Assert.Equal(first.Processes.Count, first.Processes.Select(p => p.Pid).Distinct().Count());
    }

    [Fact]
    public void A_kill_removes_the_process_and_its_children_until_the_session_changes()
    {
        var sim = new DemoProcesses(new Random(3));
        var session = Guid.NewGuid();
        var list = sim.List(Pc, Booted, Playing(session), Now);

        Assert.Equal(("not_found", "replaced"), Outcome(sim.Kill(Pc, Booted, Playing(session), Target(list, "steam") with { StartedUtc = Now }, out _)));
        Assert.Equal(("protected", "system"), Outcome(sim.Kill(Pc, Booted, Playing(session), Target(list, "explorer"), out _)));
        Assert.Equal(("protected", "club"), Outcome(sim.Kill(Pc, Booted, Playing(session), Target(list, "Cms.Launcher"), out _)));

        var killed = sim.Kill(Pc, Booted, Playing(session), Target(list, "steam"), out var gameKilled);
        Assert.Equal((KillOutcomes.Killed, true), (killed.Outcome, killed.Simulated));
        Assert.True(gameKilled); // the game runs through Steam
        var after = sim.List(Pc, Booted, Playing(session), Now);
        Assert.DoesNotContain(after.Processes, p => p.Name is "steam" or "steamwebhelper" or "cs2");
        Assert.Contains(after.Processes, p => p.Name == "Discord");
        Assert.Equal(("not_found", "exited"), Outcome(sim.Kill(Pc, Booted, Playing(session), Target(list, "steam"), out _)));

        // The next player: a whole list again
        Assert.Contains(sim.List(Pc, Booted, Playing(Guid.NewGuid()), Now).Processes, p => p.Name == "steam");
    }

    private static (string, string?) Outcome(KillResult result) => (result.Outcome, result.Reason);
}

/// <summary>The public demo shows the feature with the demo owner: a simulated list, a simulated and audited kill.</summary>
public sealed class DemoProcessApiTests : IClassFixture<DemoFactory>
{
    private readonly DemoFactory _factory;

    public DemoProcessApiTests(DemoFactory factory) => _factory = factory;

    [Fact]
    public async Task The_demo_owner_lists_and_ends_a_game_of_a_simulated_pc()
    {
        var owner = await _factory.LoginAsync("demo-owner", "demo");
        // The simulator starts and ends games all the time: between the PC list and the process list (or the kill) the game
        // can end. Then the test picks a PC again; every assertion below still holds for the PC that it uses.
        string? id = null;
        JsonElement game = default, view = default;
        for (var attempt = 0; attempt < 10 && view.ValueKind != JsonValueKind.Object; attempt++)
        {
            JsonElement pc = default;
            for (var i = 0; i < 40 && pc.ValueKind != JsonValueKind.Object; i++)
            {
                pc = (await owner.GetFromJsonAsync<JsonElement>("/api/devices")).EnumerateArray().FirstOrDefault(d =>
                    d.GetProperty("status").GetString() == "online" && d.GetProperty("currentGame").ValueKind == JsonValueKind.String);
                if (pc.ValueKind != JsonValueKind.Object) await Task.Delay(500);
            }
            Assert.Equal(JsonValueKind.Object, pc.ValueKind);
            id = pc.GetProperty("id").GetString();
            var gameName = pc.GetProperty("currentGame").GetString();

            var res = await owner.PostAsync($"/api/devices/{id}/processes", null);
            Assert.Equal(HttpStatusCode.OK, res.StatusCode);
            var list = await res.Content.ReadFromJsonAsync<JsonElement>();
            Assert.True(list.GetProperty("simulated").GetBoolean());
            var rows = list.GetProperty("processes").EnumerateArray().ToList();
            Assert.Contains(rows, r => r.GetProperty("kind").GetString() == "system" && r.GetProperty("protected").GetBoolean());
            var games = rows.Where(r => r.GetProperty("windowTitle").GetString() == gameName).ToList();
            if (games.Count == 0) continue; // the game ended between the two calls
            game = Assert.Single(games);
            Assert.False(game.GetProperty("protected").GetBoolean());

            var kill = await owner.PostAsJsonAsync($"/api/devices/{id}/processes/kill", new
            {
                pid = game.GetProperty("pid").GetInt32(), name = game.GetProperty("name").GetString(), startedUtc = game.GetProperty("startedUtc").GetDateTimeOffset()
            });
            Assert.Equal(HttpStatusCode.OK, kill.StatusCode);
            var answer = await kill.Content.ReadFromJsonAsync<JsonElement>();
            if (answer.GetProperty("outcome").GetString() == "not_found") continue; // the game ended between the list and the kill
            view = answer;
        }
        Assert.Equal(JsonValueKind.Object, view.ValueKind);
        Assert.Equal(("killed", true), (view.GetProperty("outcome").GetString(), view.GetProperty("simulated").GetBoolean()));

        var pid = game.GetProperty("pid").GetInt32();
        var again = await (await owner.PostAsync($"/api/devices/{id}/processes", null)).Content.ReadFromJsonAsync<JsonElement>();
        Assert.DoesNotContain(again.GetProperty("processes").EnumerateArray(), r => r.GetProperty("pid").GetInt32() == pid);
        var audit = (await owner.GetFromJsonAsync<JsonElement>("/api/audit?action=device.process_kill")).EnumerateArray()
            .Single(a => a.GetProperty("targetId").GetString() == id && a.GetProperty("summary").GetString()!.Contains($"(pid {pid})"));
        Assert.EndsWith("(simulated: demo mode)", audit.GetProperty("summary").GetString());
        Assert.Contains("during the session of", audit.GetProperty("summary").GetString());
    }
}
