using System.Collections.Concurrent;
using Cms.Client;
using Cms.Shared;

namespace Cms.Agent.Service;

/// <summary>
/// The remote process list and the kill ("processes", "kill"). The agent runs as LocalService in session 0: Windows gives it no window
/// titles of the player's session and no right to end the player's processes. So the agent hands the job to the lock screen through
/// state.json (like "log off"); the lock screen runs as the player in that session (Cms.Client.ProcessProbe) and sends the result
/// back through the pipe ("process_result", only from the installed lock screen). The agent acknowledges the command with that
/// result. Without an answer in 8 s the acknowledgement is "failed" {"error":"lock_screen_unavailable"}: the server waits 12 s and
/// can tell the staff why. A job is acknowledged in the background, so it never holds up a lock or an unlock.
/// </summary>
public partial class Worker
{
    private static readonly TimeSpan LockScreenAnswerWait = TimeSpan.FromSeconds(8);
    private const int MaxProcessJobs = 4;

    private sealed record PendingProcessJob(ProcessJob Job, TaskCompletionSource<string> Answer);
    private readonly ConcurrentDictionary<Guid, PendingProcessJob> _processJobs = new();

    /// <summary>The jobs for state.json, oldest first; null when there is none.</summary>
    private IReadOnlyList<ProcessJob>? ProcessJobsForLockScreen()
    {
        var jobs = _processJobs.Values.Select(j => j.Job).OrderBy(j => j.RequestedUtc).ToList();
        return jobs.Count == 0 ? null : jobs;
    }

    /// <summary>
    /// Starts a process job: null = it runs and is acknowledged later. An immediate acknowledgement for a kill with a bad payload or
    /// a protected name (checked here too; the lock screen also checks the session and the start time), or when too many jobs run.
    /// </summary>
    private (string Status, string Result)? StartProcessJob(HttpClient http, CommandView cmd, CancellationToken ct)
    {
        var kill = string.Equals(cmd.Type, CommandTypes.Kill, StringComparison.OrdinalIgnoreCase);
        KillTarget? target = null;
        if (kill)
        {
            target = RemoteProcesses.ParseTarget(cmd.Payload);
            if (target == null) return ("failed", RemoteProcesses.Error(RemoteProcessErrors.BadRequest));
            if (RemoteProcesses.ProtectedKind(target.Name) is { } kind)
                return ("done", RemoteProcesses.Serialize(new KillResult(KillOutcomes.Protected, target.Pid, target.Name, kind)));
        }
        if (_processJobs.ContainsKey(cmd.Id)) return null; // delivered again while it runs: one job, one acknowledgement
        if (_processJobs.Count >= MaxProcessJobs) return ("failed", RemoteProcesses.Error(RemoteProcessErrors.Busy));

        var job = new ProcessJob { Id = cmd.Id, Kind = kill ? ProcessJobKinds.Kill : ProcessJobKinds.List, Target = target, RequestedUtc = DateTimeOffset.UtcNow };
        var pending = new PendingProcessJob(job, new TaskCompletionSource<string>(TaskCreationOptions.RunContinuationsAsynchronously));
        if (!_processJobs.TryAdd(cmd.Id, pending)) return null;
        WriteLocalState(); // the lock screen reads state.json every 2 s
        if (kill) _logger.LogInformation("Process kill: {Name} (process {Pid}) handed to the lock screen", target!.Name, target.Pid);
        else _logger.LogInformation("Process list: handed to the lock screen");
        _ = Task.Run(() => FinishProcessJobAsync(http, pending, ct), CancellationToken.None);
        return null;
    }

    private async Task FinishProcessJobAsync(HttpClient http, PendingProcessJob pending, CancellationToken ct)
    {
        var job = pending.Job;
        string? answer;
        try
        {
            var first = await Task.WhenAny(pending.Answer.Task, Task.Delay(LockScreenAnswerWait, ct));
            answer = first == pending.Answer.Task ? await pending.Answer.Task : null;
        }
        finally
        {
            _processJobs.TryRemove(job.Id, out _);
            WriteLocalState();
        }
        if (ct.IsCancellationRequested) return; // the service stops; the server says "no answer"

        string status;
        string result;
        if (answer == null)
        {
            (status, result) = ("failed", RemoteProcesses.Error(RemoteProcessErrors.LockScreenUnavailable));
            _logger.LogWarning("Process {Kind}: the lock screen did not answer in {Seconds} s (is a Windows user signed in, and does the lock screen run?)",
                job.Kind, LockScreenAnswerWait.TotalSeconds);
        }
        else
        {
            (status, result) = (RemoteProcesses.ParseError(answer) == null ? "done" : "failed", answer);
            if (RemoteProcesses.ParseKill(answer) is { } kill)
                _logger.LogInformation("Process kill: {Name} (process {Pid}): {Outcome} {Reason}", kill.Name, kill.Pid, kill.Outcome, kill.Reason ?? "");
        }
        await AckAsync(http, job.Id, status, result, ct);
    }

    /// <summary>
    /// "process_result" of the lock screen: completes the waiting job once. The answer must fit the job (a list for "list", a kill result
    /// for "kill", or an error); anything else becomes {"error":"bad_answer"}. 404 for an unknown or finished job.
    /// </summary>
    private PipeResponse CompleteProcessJob(PipeRequest req)
    {
        if (req.JobId is not { } id || !_processJobs.TryGetValue(id, out var pending)) return PipeResponse.Error(404, "unknown_job");
        var result = req.Result;
        var fits = RemoteProcesses.ParseError(result) != null ||
                   (pending.Job.Kind == ProcessJobKinds.List ? RemoteProcesses.ParseList(result) != null : RemoteProcesses.ParseKill(result) != null);
        if (!fits)
        {
            _logger.LogWarning("Process {Kind}: the lock screen sent an answer that is not valid", pending.Job.Kind);
            result = RemoteProcesses.Error(RemoteProcessErrors.BadAnswer);
        }
        return pending.Answer.TrySetResult(result!) ? new PipeResponse(200, null) : PipeResponse.Error(409, "job_answered");
    }
}
