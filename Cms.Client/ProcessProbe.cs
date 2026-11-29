using System.ComponentModel;
using System.Diagnostics;
using Cms.Shared;

namespace Cms.Client;

/// <summary>
/// Decides which jobs of the agent (state.json, Cms.Shared.ProcessJob) the lock screen runs: each job once, only while it is
/// fresh (the clocks of the agent and the lock screen are the same PC), a known kind, a kill only with a target, a staff message
/// only with a text. A job that the lock screen saw once is never run again, also when the agent keeps it in state.json for a
/// few more seconds (a staff message shows once).
/// </summary>
public sealed class ProcessJobTrigger
{
    public static readonly TimeSpan MaxAge = TimeSpan.FromSeconds(15);
    public const int MaxRemembered = 64;

    private readonly HashSet<Guid> _handled = new();
    private readonly Queue<Guid> _order = new();

    public int Remembered => _handled.Count;

    public IReadOnlyList<ProcessJob> Take(IReadOnlyList<ProcessJob>? jobs, DateTimeOffset now)
    {
        if (jobs == null || jobs.Count == 0) return Array.Empty<ProcessJob>();
        var due = new List<ProcessJob>();
        foreach (var job in jobs)
        {
            if (job == null || job.Id == Guid.Empty || _handled.Contains(job.Id)) continue;
            Remember(job.Id);
            var age = now - job.RequestedUtc;
            if (age > MaxAge || age < -MaxAge) continue;
            if (job.Kind == ProcessJobKinds.List || (job.Kind == ProcessJobKinds.Kill && job.Target != null) ||
                (job.Kind == ProcessJobKinds.Message && !string.IsNullOrWhiteSpace(job.Text))) due.Add(job);
        }
        return due;
    }

    private void Remember(Guid id)
    {
        _handled.Add(id);
        _order.Enqueue(id);
        while (_order.Count > MaxRemembered) _handled.Remove(_order.Dequeue());
    }
}

/// <summary>
/// The acknowledgement of a lock screen job (the agent, Worker.Processes.cs). The process jobs answer JSON for the server
/// (DeviceProcessesController): the list, the kill result or {"error": code}. A staff message answers a plain code: "shown", or
/// "lock_screen_unavailable" when the lock screen did not answer in time (nobody signed in to Windows, or no lock screen runs).
/// </summary>
public static class ProcessJobAnswers
{
    /// <summary>True when the answer of the lock screen fits the job: a list, a kill result, "shown" for a message, or an error.</summary>
    public static bool Fits(string kind, string? result)
    {
        if (RemoteProcesses.ParseError(result) != null) return true;
        return kind switch
        {
            ProcessJobKinds.List => RemoteProcesses.ParseList(result) != null,
            ProcessJobKinds.Kill => RemoteProcesses.ParseKill(result) != null,
            ProcessJobKinds.Message => result == StaffMessages.Shown,
            _ => false
        };
    }

    /// <summary>Status and Result from the answer of the lock screen; null = no answer in time.</summary>
    public static (string Status, string Result) Ack(string kind, string? answer)
    {
        if (kind == ProcessJobKinds.Message)
        {
            if (answer == StaffMessages.Shown) return ("done", StaffMessages.Shown);
            return ("failed", answer == null ? RemoteProcessErrors.LockScreenUnavailable : RemoteProcesses.ParseError(answer) ?? RemoteProcessErrors.BadAnswer);
        }
        if (answer == null) return ("failed", RemoteProcesses.Error(RemoteProcessErrors.LockScreenUnavailable));
        return (RemoteProcesses.ParseError(answer) == null ? "done" : "failed", answer);
    }

    /// <summary>The Result of a job that the agent refuses at once (bad_request, busy).</summary>
    public static string Failure(string kind, string code) => kind == ProcessJobKinds.Message ? code : RemoteProcesses.Error(code);
}

/// <summary>
/// Reads and ends processes with System.Diagnostics.Process, for the remote process list of the admin UI. The lock screen runs it as
/// the player in the player's Windows session: there it sees the window titles and may end the player's programs, which the agent
/// (LocalService, session 0) cannot. Processes of other users give no start time and no CPU time (access denied): null in the list.
/// The rules (protected processes, PID reuse, the cap) are Cms.Shared.RemoteProcesses. Works on Linux too (the tests).
/// </summary>
public static class ProcessProbe
{
    /// <summary>The time between the two samples of the CPU use.</summary>
    public static readonly TimeSpan CpuInterval = TimeSpan.FromSeconds(1);
    /// <summary>How long a kill waits until the process has ended.</summary>
    public static readonly TimeSpan KillWait = TimeSpan.FromSeconds(3);

    public static int CurrentSessionId
    {
        get
        {
            using var self = Process.GetCurrentProcess();
            return self.SessionId;
        }
    }

    /// <summary>Runs a job of the agent and returns the JSON for the agent: the list, the kill result, or {"error": "bad_request"}.</summary>
    public static async Task<string> RunAsync(ProcessJob job, int interactiveSessionId, TimeSpan cpuInterval, CancellationToken ct = default)
    {
        if (job.Kind == ProcessJobKinds.List)
            return RemoteProcesses.Serialize(await ListAsync(interactiveSessionId, cpuInterval, ct));
        if (job.Kind == ProcessJobKinds.Kill && job.Target is { Pid: > 0 } target && RemoteProcesses.PlainName(target.Name).Length > 0)
            return RemoteProcesses.Serialize(await Task.Run(() => Kill(target, interactiveSessionId, KillWait), ct));
        return RemoteProcesses.Error(RemoteProcessErrors.BadRequest);
    }

    /// <summary>Two samples cpuInterval apart (the CPU use between them), the window titles of the player's session from the second one.</summary>
    public static async Task<RemoteProcessList> ListAsync(int interactiveSessionId, TimeSpan cpuInterval, CancellationToken ct = default)
    {
        var first = await Task.Run(() => Snapshot(interactiveSessionId, withTitles: false), ct);
        var watch = Stopwatch.StartNew();
        if (cpuInterval > TimeSpan.Zero) await Task.Delay(cpuInterval, ct);
        var second = await Task.Run(() => Snapshot(interactiveSessionId, withTitles: true), ct);
        return RemoteProcesses.BuildList(first, second, watch.Elapsed, Environment.ProcessorCount, interactiveSessionId, DateTimeOffset.UtcNow);
    }

    /// <summary>All processes that the caller can see; a process that ends meanwhile is left out.</summary>
    public static IReadOnlyList<ProcessSample> Snapshot(int interactiveSessionId, bool withTitles)
    {
        var list = new List<ProcessSample>();
        foreach (var p in Process.GetProcesses())
        {
            using (p)
            {
                if (Read(p, interactiveSessionId, withTitles) is { } sample) list.Add(sample);
            }
        }
        return list;
    }

    private static ProcessSample? Read(Process p, int interactiveSessionId, bool withTitle)
    {
        try
        {
            var session = p.SessionId;
            var title = withTitle && session == interactiveSessionId && session != 0 ? Try(() => p.MainWindowTitle) : null;
            return new ProcessSample(p.Id, p.ProcessName, session, Try(() => p.WorkingSet64), StartOf(p), Try<TimeSpan?>(() => p.TotalProcessorTime), title);
        }
        catch (Exception ex) when (ex is InvalidOperationException or Win32Exception or NotSupportedException)
        {
            return null; // ended meanwhile
        }
    }

    private static DateTimeOffset? StartOf(Process p) =>
        Try<DateTimeOffset?>(() => new DateTimeOffset(p.StartTime.ToUniversalTime(), TimeSpan.Zero));

    /// <summary>A value that Windows may refuse (access denied for a process of another user) or that ends with the process.</summary>
    private static T? Try<T>(Func<T> read)
    {
        try { return read(); }
        catch (Exception ex) when (ex is InvalidOperationException or Win32Exception or NotSupportedException or PlatformNotSupportedException)
        {
            return default;
        }
    }

    /// <summary>
    /// Ends the target with its child processes, after the checks of RemoteProcesses.Decide (the same pid, name and start time, not
    /// protected). Killed only when the process has ended within wait; "children_left" when a child could not be ended.
    /// </summary>
    public static KillResult Kill(KillTarget target, int interactiveSessionId, TimeSpan wait)
    {
        var name = RemoteProcesses.PlainName(target.Name);
        Process process;
        try
        {
            process = Process.GetProcessById(target.Pid);
        }
        catch (Exception ex) when (ex is ArgumentException or InvalidOperationException)
        {
            return new KillResult(KillOutcomes.NotFound, target.Pid, name, "exited");
        }
        using (process)
        {
            var current = Read(process, interactiveSessionId, withTitle: false);
            var verdict = RemoteProcesses.Decide(current == null ? Array.Empty<ProcessSample>() : new[] { current }, target, interactiveSessionId);
            if (verdict != null) return verdict;

            Exception? error = null;
            var childrenLeft = false;
            try
            {
                process.Kill(entireProcessTree: true);
            }
            catch (AggregateException ex)
            {
                // Some process of the tree could not be ended (access denied); the target itself may be gone
                childrenLeft = true;
                error = ex.InnerExceptions.FirstOrDefault() ?? ex;
            }
            catch (Exception ex) when (ex is Win32Exception or NotSupportedException)
            {
                error = ex;
            }
            catch (InvalidOperationException ex)
            {
                // It ended meanwhile, or this program (the lock screen) runs inside its process tree
                if (HasExited(process)) return new KillResult(KillOutcomes.NotFound, target.Pid, name, "exited");
                return new KillResult(KillOutcomes.Failed, target.Pid, name, ex.Message);
            }

            if (!WaitForExit(process, wait))
                return new KillResult(KillOutcomes.Failed, target.Pid, name, error?.Message ?? $"The process did not end within {wait.TotalSeconds:0} s.");
            return new KillResult(KillOutcomes.Killed, target.Pid, name, childrenLeft ? "children_left" : null);
        }
    }

    private static bool HasExited(Process p)
    {
        try { return p.HasExited; }
        catch (Exception ex) when (ex is InvalidOperationException or Win32Exception or NotSupportedException) { return false; }
    }

    private static bool WaitForExit(Process p, TimeSpan wait)
    {
        try { return p.WaitForExit(wait); }
        catch (Exception ex) when (ex is InvalidOperationException or Win32Exception or NotSupportedException) { return HasExited(p); }
    }
}
