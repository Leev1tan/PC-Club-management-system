using System.Diagnostics;
using Cms.Shared;
using Xunit;

namespace Cms.Client.Tests;

/// <summary>The jobs of the agent for the lock screen (state.json): each job once, only while it is fresh.</summary>
public sealed class ProcessJobTriggerTests
{
    private static readonly DateTimeOffset Now = new(2026, 11, 29, 18, 0, 0, TimeSpan.Zero);

    private static ProcessJob Job(string kind = ProcessJobKinds.List, double ageSeconds = 1, KillTarget? target = null) =>
        new() { Id = Guid.NewGuid(), Kind = kind, RequestedUtc = Now.AddSeconds(-ageSeconds), Target = target };

    [Fact]
    public void A_fresh_job_runs_once()
    {
        var trigger = new ProcessJobTrigger();
        var list = Job();
        var kill = Job(ProcessJobKinds.Kill, target: new KillTarget(5, "cs2", Now));
        Assert.Equal(new[] { list.Id, kill.Id }, trigger.Take(new[] { list, kill }, Now).Select(j => j.Id));
        Assert.Empty(trigger.Take(new[] { list, kill }, Now.AddSeconds(2))); // the next read of state.json
        Assert.Empty(trigger.Take(null, Now));
    }

    [Fact]
    public void Old_unknown_and_incomplete_jobs_never_run()
    {
        var trigger = new ProcessJobTrigger();
        var old = Job(ageSeconds: ProcessJobTrigger.MaxAge.TotalSeconds + 1);
        var future = Job(ageSeconds: -(ProcessJobTrigger.MaxAge.TotalSeconds + 1));
        var unknown = Job("format_disk");
        var killWithoutTarget = Job(ProcessJobKinds.Kill);
        var empty = new ProcessJob { Id = Guid.Empty, Kind = ProcessJobKinds.List, RequestedUtc = Now };
        Assert.Empty(trigger.Take(new[] { old, future, unknown, killWithoutTarget, empty }, Now));
    }

    [Fact]
    public void The_memory_of_handled_jobs_stays_small()
    {
        var trigger = new ProcessJobTrigger();
        for (var i = 0; i < 1000; i++) Assert.Single(trigger.Take(new[] { Job() }, Now));
        Assert.True(trigger.Remembered <= ProcessJobTrigger.MaxRemembered);
    }
}

/// <summary>
/// The real process list and kill (System.Diagnostics.Process; the lock screen runs it in the player's session on Windows). Here on
/// Linux with child processes of the test. On Windows these tests return at once: they start Linux programs, read /proc, and the CI
/// runner has no player session (Windows test 30 in docs/TestChecklist.md checks the same facts on a club PC).
/// </summary>
public sealed class ProcessProbeTests
{
    private static Process StartSleep(string program = "sleep", string args = "60") =>
        Process.Start(new ProcessStartInfo(program, args) { UseShellExecute = false })!;

    private static int Session => ProcessProbe.CurrentSessionId;

    /// <summary>False when the process is gone or a zombie (Linux keeps a killed grandchild until its parent reaps it).</summary>
    private static bool IsAlive(int pid)
    {
        var stat = $"/proc/{pid}/stat";
        if (!File.Exists(stat)) return false;
        try
        {
            var text = File.ReadAllText(stat);
            var state = text[(text.LastIndexOf(')') + 2)..].Split(' ')[0];
            return state is not ("Z" or "X");
        }
        catch (IOException)
        {
            return false;
        }
    }

    private static async Task<bool> GoneAsync(int pid)
    {
        for (var i = 0; i < 50 && IsAlive(pid); i++) await Task.Delay(100);
        return !IsAlive(pid);
    }

    [Fact]
    public async Task The_list_shows_a_running_program_with_its_start_time_and_cpu()
    {
        if (!OperatingSystem.IsLinux()) return; // Linux programs and /proc; on Windows: TestChecklist.md Test 30 (a real player session)
        using var sleep = StartSleep();
        try
        {
            var list = await ProcessProbe.ListAsync(Session, TimeSpan.FromMilliseconds(300));
            var row = Assert.Single(list.Processes, p => p.Pid == sleep.Id);
            Assert.Equal("sleep", row.Name);
            Assert.False(row.Protected);
            Assert.Equal(ProcessKinds.App, row.Kind);
            Assert.NotNull(row.StartedUtc);
            Assert.True((row.StartedUtc!.Value - DateTimeOffset.UtcNow).Duration() < TimeSpan.FromMinutes(1));
            Assert.NotNull(row.CpuPercent);
            Assert.True(row.MemoryMb >= 0);
            Assert.Equal(Session, list.SessionId);
            Assert.True(list.Total >= list.Processes.Count);
            Assert.Contains(list.Processes, p => p.Pid == Environment.ProcessId);
        }
        finally
        {
            sleep.Kill();
        }
    }

    [Fact]
    public async Task A_kill_ends_the_process_with_its_children()
    {
        if (!OperatingSystem.IsLinux()) return; // Linux programs and /proc; on Windows: TestChecklist.md Test 30 (a real player session)
        using var shell = StartSleep("sh", "-c \"sleep 61 & sleep 62; wait\"");
        int[] children = Array.Empty<int>();
        for (var i = 0; i < 50 && children.Length < 2; i++)
        {
            await Task.Delay(100);
            children = Directory.GetDirectories("/proc").Select(Path.GetFileName).Where(n => int.TryParse(n, out _)).Select(int.Parse!)
                .Where(pid => File.Exists($"/proc/{pid}/stat") && ParentOf(pid) == shell.Id).ToArray();
        }
        Assert.Equal(2, children.Length);

        var target = Target(shell.Id);
        var result = ProcessProbe.Kill(target, Session, TimeSpan.FromSeconds(5));
        Assert.Equal((KillOutcomes.Killed, shell.Id, "sh"), (result.Outcome, result.Pid, result.Name));
        Assert.True(shell.WaitForExit(5000));
        foreach (var child in children) Assert.True(await GoneAsync(child), $"child {child} still runs");

        // Again: the process is gone
        Assert.Equal((KillOutcomes.NotFound, "exited"), (ProcessProbe.Kill(target, Session, TimeSpan.FromSeconds(1)).Outcome,
            ProcessProbe.Kill(target, Session, TimeSpan.FromSeconds(1)).Reason));
    }

    [Fact]
    public void A_kill_with_another_start_time_or_name_ends_nothing()
    {
        if (!OperatingSystem.IsLinux()) return; // Linux programs and /proc; on Windows: TestChecklist.md Test 30 (a real player session)
        using var sleep = StartSleep();
        try
        {
            var target = Target(sleep.Id);
            Assert.Equal((KillOutcomes.NotFound, "replaced"), Outcome(ProcessProbe.Kill(target with { StartedUtc = target.StartedUtc!.Value.AddMinutes(-5) }, Session, TimeSpan.FromSeconds(1))));
            Assert.Equal((KillOutcomes.NotFound, "replaced"), Outcome(ProcessProbe.Kill(target with { Name = "cs2" }, Session, TimeSpan.FromSeconds(1))));
            // Another Windows session than the player's (here: any other number) is protected
            Assert.Equal((KillOutcomes.Protected, "system"), Outcome(ProcessProbe.Kill(target, Session + 1, TimeSpan.FromSeconds(1))));
            Assert.False(sleep.HasExited);
        }
        finally
        {
            sleep.Kill();
        }
    }

    [Fact]
    public void A_program_with_a_protected_name_is_never_ended()
    {
        if (!OperatingSystem.IsLinux()) return; // Linux programs and /proc; on Windows: TestChecklist.md Test 30 (a real player session)
        // A copy of sleep named like the Windows shell
        var dir = Path.Combine(Path.GetTempPath(), "ccms-probe-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(dir);
        var fake = Path.Combine(dir, "explorer");
        File.Copy("/bin/sleep", fake);
        File.SetUnixFileMode(fake, UnixFileMode.UserRead | UnixFileMode.UserExecute | UnixFileMode.UserWrite);
        using var explorer = StartSleep(fake);
        try
        {
            Assert.Equal((KillOutcomes.Protected, "system"), Outcome(ProcessProbe.Kill(Target(explorer.Id), Session, TimeSpan.FromSeconds(1))));
            Assert.False(explorer.HasExited);
        }
        finally
        {
            explorer.Kill();
            explorer.WaitForExit(5000);
            Directory.Delete(dir, recursive: true);
        }
    }

    [Fact]
    public async Task The_json_of_the_jobs_is_what_the_agent_sends_on()
    {
        using var sleep = StartSleep();
        try
        {
            var listJson = await ProcessProbe.RunAsync(new ProcessJob { Id = Guid.NewGuid(), Kind = ProcessJobKinds.List, RequestedUtc = DateTimeOffset.UtcNow },
                Session, TimeSpan.FromMilliseconds(200));
            Assert.Contains(RemoteProcesses.ParseList(listJson)!.Processes, p => p.Pid == sleep.Id);
            var killJson = await ProcessProbe.RunAsync(new ProcessJob { Id = Guid.NewGuid(), Kind = ProcessJobKinds.Kill, Target = Target(sleep.Id), RequestedUtc = DateTimeOffset.UtcNow },
                Session, TimeSpan.FromMilliseconds(200));
            Assert.Equal(KillOutcomes.Killed, RemoteProcesses.ParseKill(killJson)!.Outcome);
            Assert.Equal(RemoteProcessErrors.BadRequest, RemoteProcesses.ParseError(await ProcessProbe.RunAsync(
                new ProcessJob { Id = Guid.NewGuid(), Kind = ProcessJobKinds.Kill, RequestedUtc = DateTimeOffset.UtcNow }, Session, TimeSpan.Zero)));
        }
        finally
        {
            if (!sleep.HasExited) sleep.Kill();
        }
    }

    private static KillTarget Target(int pid)
    {
        using var p = Process.GetProcessById(pid);
        return new KillTarget(pid, p.ProcessName, new DateTimeOffset(p.StartTime.ToUniversalTime(), TimeSpan.Zero));
    }

    private static int ParentOf(int pid)
    {
        try
        {
            var text = File.ReadAllText($"/proc/{pid}/stat");
            return int.Parse(text[(text.LastIndexOf(')') + 2)..].Split(' ')[1]);
        }
        catch (Exception ex) when (ex is IOException or FormatException or ArgumentOutOfRangeException)
        {
            return -1;
        }
    }

    private static (string, string?) Outcome(KillResult result) => (result.Outcome, result.Reason);
}
