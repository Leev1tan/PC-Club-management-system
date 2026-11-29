using System.Text.Json;
using Cms.Shared;
using Xunit;

namespace Cms.Client.Tests;

/// <summary>The rules of the remote process list and the kill (Cms.Shared.RemoteProcesses): protection, PID reuse, shape.</summary>
public sealed class RemoteProcessesTests
{
    private const int Player = 1;
    private static readonly DateTimeOffset T0 = new(2026, 11, 29, 18, 0, 0, TimeSpan.Zero);

    private static ProcessSample Sample(int pid, string name, int session = Player, long mb = 100, DateTimeOffset? start = null, double? cpuSeconds = 1,
        string? title = null) =>
        new(pid, name, session, mb * 1024 * 1024, start ?? T0.AddMinutes(-pid), cpuSeconds is { } s ? TimeSpan.FromSeconds(s) : null, title);

    [Theory]
    [InlineData("cs2", Player, false, ProcessKinds.App)]
    [InlineData("Discord.exe", Player, false, ProcessKinds.App)]
    [InlineData("chrome", Player, false, ProcessKinds.App)]
    [InlineData("explorer", Player, true, ProcessKinds.System)]
    [InlineData("EXPLORER.EXE", Player, true, ProcessKinds.System)]
    [InlineData("csrss", Player, true, ProcessKinds.System)]
    [InlineData("dwm", Player, true, ProcessKinds.System)]
    [InlineData("svchost", Player, true, ProcessKinds.System)]
    [InlineData("Memory Compression", 0, true, ProcessKinds.System)]
    [InlineData("MsMpEng", 0, true, ProcessKinds.System)]
    [InlineData("steam", 0, true, ProcessKinds.System)]              // session 0: never a program of the player
    [InlineData("notepad", 2, true, ProcessKinds.System)]            // another Windows session
    [InlineData("Cms.Launcher", Player, true, ProcessKinds.Club)]     // the lock screen
    [InlineData("Cms.Agent.Service", 0, true, ProcessKinds.Club)]     // the agent (session 0, still shown as ours)
    [InlineData("cms.client.exe", Player, true, ProcessKinds.Club)]
    public void Windows_club_and_foreign_session_processes_are_protected(string name, int session, bool isProtected, string kind)
    {
        Assert.Equal((isProtected, kind), RemoteProcesses.Classify(name, session, Player));
    }

    /// <summary>
    /// Windows test 2026-11-30 (LOW 2): ShellHost and CrossDeviceResume of Windows 11 had an End button in the player's session.
    /// The shell, input, broker and security processes of the player's session are Windows, never a program of the player.
    /// </summary>
    [Theory]
    [InlineData("ShellHost")]
    [InlineData("CrossDeviceResume.exe")]
    [InlineData("sihost")]
    [InlineData("ctfmon")]
    [InlineData("TextInputHost")]
    [InlineData("StartMenuExperienceHost")]
    [InlineData("SearchHost")]
    [InlineData("RuntimeBroker")]
    [InlineData("ShellExperienceHost")]
    [InlineData("SecurityHealthSystray")]
    [InlineData("conhost")]
    [InlineData("taskhostw")]
    [InlineData("dllhost")]
    [InlineData("WmiPrvSE")]
    [InlineData("audiodg")]
    [InlineData("smartscreen")]
    [InlineData("LockApp")]
    [InlineData("ApplicationFrameHost")]
    [InlineData("SystemSettings")]
    [InlineData("SystemSettingsBroker")]
    [InlineData("UserOOBEBroker")]
    [InlineData("MoUsoCoreWorker")]
    [InlineData("backgroundTaskHost")]
    [InlineData("WidgetService")]
    [InlineData("Widgets")]
    [InlineData("DataExchangeHost")]
    [InlineData("CompPkgSrv")]
    [InlineData("PickerHost")]
    [InlineData("consent")]
    [InlineData("SearchUI")]
    [InlineData("SearchProtocolHost")]
    [InlineData("SearchFilterHost")]
    [InlineData("TabTip")]
    [InlineData("WindowsInternal.ComposableShell.Experiences.TextInput.InputApp")]
    [InlineData("MusNotification")]
    [InlineData("MusNotifyIcon")]
    [InlineData("SecHealthUI")]
    [InlineData("MpCmdRun")]
    [InlineData("LocationNotificationWindows")]
    public void Windows_11_shell_processes_of_the_player_session_are_protected(string name)
    {
        Assert.Equal((true, ProcessKinds.System), RemoteProcesses.Classify(name, Player, Player));
        Assert.Equal(ProcessKinds.System, RemoteProcesses.ProtectedKind(name)); // the server and the agent refuse the kill too
        var verdict = RemoteProcesses.Decide(new[] { Sample(4242, name) }, new KillTarget(4242, name, T0.AddMinutes(-4242)), Player);
        Assert.Equal(KillOutcomes.Protected, verdict?.Outcome);
    }

    [Fact]
    public void Protected_names_need_no_session_for_the_server_check()
    {
        foreach (var name in new[] { "lsass", "lsass.exe", " winlogon ", "System", "Idle", "Registry", "smss", "wininit", "services", "LsaIso",
                     "fontdrvhost", "spoolsv", "explorer", "Cms.Launcher", "Cms.Agent.Service" })
            Assert.True(RemoteProcesses.IsProtectedName(name), name);
        foreach (var name in new[] { "cs2", "dota2", "steam", "Discord", "chrome", "", null })
            Assert.False(RemoteProcesses.IsProtectedName(name), name ?? "null");
    }

    [Fact]
    public void Cpu_percent_is_the_share_of_all_processors_between_two_samples()
    {
        Assert.Equal(25.0, RemoteProcesses.CpuPercent(TimeSpan.FromSeconds(10), TimeSpan.FromSeconds(12), TimeSpan.FromSeconds(1), 8));
        Assert.Equal(100.0, RemoteProcesses.CpuPercent(TimeSpan.Zero, TimeSpan.FromSeconds(9), TimeSpan.FromSeconds(1), 8)); // clamped
        Assert.Equal(0.0, RemoteProcesses.CpuPercent(TimeSpan.FromSeconds(3), TimeSpan.FromSeconds(3), TimeSpan.FromSeconds(1), 4));
        Assert.Null(RemoteProcesses.CpuPercent(null, TimeSpan.FromSeconds(3), TimeSpan.FromSeconds(1), 4));        // access denied
        Assert.Null(RemoteProcesses.CpuPercent(TimeSpan.FromSeconds(5), TimeSpan.FromSeconds(3), TimeSpan.FromSeconds(1), 4)); // another process
        Assert.Null(RemoteProcesses.CpuPercent(TimeSpan.Zero, TimeSpan.FromSeconds(1), TimeSpan.Zero, 4));
    }

    [Fact]
    public void The_list_joins_two_samples_cuts_long_strings_and_shows_titles_only_in_the_player_session()
    {
        var game = Sample(900, "cs2", mb: 4000, cpuSeconds: 100, title: "Counter-Strike 2");
        var first = new[] { game, Sample(901, "Discord", cpuSeconds: 5), Sample(902, "svchost", session: 0, cpuSeconds: null), Sample(903, "gone") };
        var second = new[]
        {
            game with { CpuTime = TimeSpan.FromSeconds(104) },
            Sample(901, "Discord", cpuSeconds: 5.4, title: new string('t', 300)),
            Sample(902, "svchost", session: 0, cpuSeconds: null, title: "a title of session 0"),
            Sample(904, new string('n', 100) + ".exe", cpuSeconds: 1),                      // new since the first sample: no CPU
            Sample(905, "reused", start: T0, cpuSeconds: 9) ,                              // same pid as below, another start
            Sample(0, "Idle", session: 0),                                                  // not a real process
        };
        var list = RemoteProcesses.BuildList(first.Append(Sample(905, "reused", start: T0.AddHours(-1), cpuSeconds: 1)).ToList(), second,
            TimeSpan.FromSeconds(1), 8, Player, T0);

        Assert.Equal((T0, Player, 5, false), (list.TakenUtc, list.SessionId, list.Total, list.Truncated));
        Assert.Equal(new[] { 900, 901, 902, 904, 905 }, list.Processes.Select(p => p.Pid).Order());
        Assert.Equal(900, list.Processes[0].Pid); // the biggest first
        var cs2 = list.Processes.Single(p => p.Pid == 900);
        Assert.Equal((50.0, 4000.0, "Counter-Strike 2", false, ProcessKinds.App), (cs2.CpuPercent, cs2.MemoryMb, cs2.WindowTitle, cs2.Protected, cs2.Kind));
        Assert.Equal(T0.AddMinutes(-900), cs2.StartedUtc);
        Assert.Equal(5.0, list.Processes.Single(p => p.Pid == 901).CpuPercent);
        Assert.Equal(RemoteProcesses.MaxTitleLength, list.Processes.Single(p => p.Pid == 901).WindowTitle!.Length);
        var svchost = list.Processes.Single(p => p.Pid == 902);
        Assert.Equal((null, null, true, ProcessKinds.System), (svchost.CpuPercent, svchost.WindowTitle, svchost.Protected, svchost.Kind));
        var longName = list.Processes.Single(p => p.Pid == 904);
        Assert.Equal((RemoteProcesses.MaxNameLength, (double?)null), (longName.Name.Length, longName.CpuPercent));
        Assert.Null(list.Processes.Single(p => p.Pid == 905).CpuPercent); // PID reuse between the samples: no CPU value
    }

    [Fact]
    public void A_long_list_is_capped_and_keeps_the_programs_of_the_player()
    {
        var samples = Enumerable.Range(1, RemoteProcesses.MaxRows + 50).Select(i => Sample(1000 + i, "svc" + i, session: 0, mb: 5000 + i))
            .Concat(new[] { Sample(10, "cs2", mb: 10), Sample(11, "Cms.Launcher", mb: 1) }).ToList();
        var list = RemoteProcesses.BuildList(samples, samples, TimeSpan.FromSeconds(1), 4, Player, T0);
        Assert.Equal((RemoteProcesses.MaxRows, RemoteProcesses.MaxRows + 52, true), (list.Processes.Count, list.Total, list.Truncated));
        Assert.Contains(list.Processes, p => p.Name == "cs2");
        Assert.Contains(list.Processes, p => p.Name == "Cms.Launcher");
    }

    [Fact]
    public void The_list_round_trips_as_camel_case_json()
    {
        var list = RemoteProcesses.BuildList(new[] { Sample(5, "cs2", title: "CS") }, new[] { Sample(5, "cs2", title: "CS") },
            TimeSpan.FromSeconds(1), 1, Player, T0);
        var json = RemoteProcesses.Serialize(list);
        Assert.Contains("\"memoryMb\":100", json);
        Assert.Contains("\"windowTitle\":\"CS\"", json);
        Assert.Contains("\"protected\":false", json);
        var back = RemoteProcesses.ParseList(json)!;
        Assert.Equal(list.Processes.Single(), back.Processes.Single());
        Assert.Null(RemoteProcesses.ParseList("not json"));
        Assert.Null(RemoteProcesses.ParseList("{\"error\":\"lock_screen_unavailable\"}"));
    }

    [Fact]
    public void A_kill_needs_the_same_pid_name_and_start_time()
    {
        var running = Sample(4321, "cs2", start: T0);
        Assert.Null(RemoteProcesses.Decide(new[] { running }, new KillTarget(4321, "cs2.exe", T0.AddMilliseconds(400)), Player)); // go ahead

        var gone = RemoteProcesses.Decide(Array.Empty<ProcessSample>(), new KillTarget(4321, "cs2", T0), Player)!;
        Assert.Equal((KillOutcomes.NotFound, "exited", 4321, "cs2"), (gone.Outcome, gone.Reason, gone.Pid, gone.Name));
        // PID reuse: another program, or the same name started again
        Assert.Equal(("not_found", "replaced"), Outcome(RemoteProcesses.Decide(new[] { running }, new KillTarget(4321, "dota2", T0), Player)));
        Assert.Equal(("not_found", "replaced"), Outcome(RemoteProcesses.Decide(new[] { running }, new KillTarget(4321, "cs2", T0.AddSeconds(5)), Player)));
        Assert.Equal(("not_found", "replaced"), Outcome(RemoteProcesses.Decide(new[] { running }, new KillTarget(4321, "cs2", null), Player)));
        // A start time that the PC could not read is matched by pid and name only
        var unknownStart = running with { StartedUtc = null };
        Assert.Null(RemoteProcesses.Decide(new[] { unknownStart }, new KillTarget(4321, "cs2", null), Player));
    }

    [Fact]
    public void Protected_processes_are_never_killed()
    {
        Assert.Equal(("protected", "system"), Outcome(RemoteProcesses.Decide(new[] { Sample(800, "explorer", start: T0) }, new KillTarget(800, "explorer", T0), Player)));
        Assert.Equal(("protected", "club"), Outcome(RemoteProcesses.Decide(new[] { Sample(801, "Cms.Launcher", start: T0) }, new KillTarget(801, "Cms.Launcher", T0), Player)));
        Assert.Equal(("protected", "system"), Outcome(RemoteProcesses.Decide(new[] { Sample(802, "steam", session: 0, start: T0) }, new KillTarget(802, "steam", T0), Player)));
        Assert.Equal(("protected", "system"), Outcome(RemoteProcesses.Decide(new[] { Sample(4, "System", session: 0, start: T0) }, new KillTarget(4, "System", T0), Player)));
    }

    [Fact]
    public void The_kill_payload_is_checked()
    {
        Assert.Equal(new KillTarget(12, "cs2", T0), RemoteProcesses.ParseTarget(JsonSerializer.SerializeToElement(new { pid = 12, name = "cs2.exe", startedUtc = T0 })));
        Assert.Equal(new KillTarget(12, "cs2", null), RemoteProcesses.ParseTarget("{\"pid\":12,\"name\":\" cs2 \"}"));
        foreach (var bad in new object?[] { null, "", "nope", "{\"pid\":0,\"name\":\"cs2\"}", "{\"pid\":\"12\",\"name\":\"cs2\"}", "{\"pid\":12,\"name\":\"\"}", "{\"pid\":12}",
                     "{\"pid\":12,\"name\":\"" + new string('x', 300) + "\"}", JsonSerializer.SerializeToElement(new[] { 1, 2 }) })
            Assert.Null(RemoteProcesses.ParseTarget(bad));
    }

    [Fact]
    public void Kill_results_and_errors_round_trip()
    {
        var result = new KillResult(KillOutcomes.Killed, 12, "cs2") { Simulated = true };
        Assert.Equal(result, RemoteProcesses.ParseKill(RemoteProcesses.Serialize(result)));
        Assert.Null(RemoteProcesses.ParseKill("{\"error\":\"x\"}"));
        Assert.Equal(RemoteProcessErrors.LockScreenUnavailable, RemoteProcesses.ParseError(RemoteProcesses.Error(RemoteProcessErrors.LockScreenUnavailable)));
        Assert.Null(RemoteProcesses.ParseError("{\"outcome\":\"killed\"}"));
        Assert.Null(RemoteProcesses.ParseError(null));
    }

    private static (string, string?) Outcome(KillResult? result) => (result!.Outcome, result.Reason);
}
