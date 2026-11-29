using System.Collections.Concurrent;
using Cms.Client;
using Cms.Shared;

namespace Cms.Agent.Service;

/// <summary>
/// The jobs of the lock screen: the remote process list, the kill and the staff message ("processes", "kill", "message"). The agent
/// runs as LocalService in session 0: Windows gives it no window titles of the player's session, no right to end the player's
/// processes and no way to show a window there. So the agent hands the job to the lock screen through state.json (like "log off");
/// the lock screen runs as the player in that session (Cms.Client.ProcessProbe, the notice of a staff message) and sends the result
/// back through the pipe ("process_result", only from the installed lock screen). The agent acknowledges the command with that
/// result (Cms.Client.ProcessJobAnswers). Without an answer in 8 s the acknowledgement is "failed" {"error":"lock_screen_unavailable"}
/// (a message: "lock_screen_unavailable"): the server waits 12 s for a process job and can tell the staff why. Windows test
/// 2026-11-30 (MEDIUM 1): before, a staff message was only written to agent.log. A job is acknowledged in the background, so it
/// never holds up a lock or an unlock.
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
    /// Starts a lock screen job: null = it runs and is acknowledged later. An immediate acknowledgement for a kill with a bad payload
    /// or a protected name (checked here too; the lock screen also checks the session and the start time), for a message without a
    /// text, or when too many jobs run.
    /// </summary>
    private (string Status, string Result)? StartProcessJob(HttpClient http, CommandView cmd, CancellationToken ct)
    {
        var kind = cmd.Type?.ToLowerInvariant() switch
        {
            CommandTypes.Kill => ProcessJobKinds.Kill,
            CommandTypes.Message => ProcessJobKinds.Message,
            _ => ProcessJobKinds.List
        };
        KillTarget? target = null;
        string? text = null;
        if (kind == ProcessJobKinds.Kill)
        {
            target = RemoteProcesses.ParseTarget(cmd.Payload);
            if (target == null) return ("failed", RemoteProcesses.Error(RemoteProcessErrors.BadRequest));
            if (RemoteProcesses.ProtectedKind(target.Name) is { } protectedKind)
                return ("done", RemoteProcesses.Serialize(new KillResult(KillOutcomes.Protected, target.Pid, target.Name, protectedKind)));
        }
        else if (kind == ProcessJobKinds.Message)
        {
            // Plain text, cut to a safe length (the lock screen cleans it again); never written to agent.log (the server audits it)
            text = StaffMessages.ParseText(cmd.Payload);
            if (text == null) return ("failed", ProcessJobAnswers.Failure(kind, RemoteProcessErrors.BadRequest));
        }
        if (_processJobs.ContainsKey(cmd.Id)) return null; // delivered again while it runs: one job, one acknowledgement
        if (_processJobs.Count >= MaxProcessJobs) return ("failed", ProcessJobAnswers.Failure(kind, RemoteProcessErrors.Busy));

        var job = new ProcessJob { Id = cmd.Id, Kind = kind, Target = target, Text = text, RequestedUtc = DateTimeOffset.UtcNow };
        var pending = new PendingProcessJob(job, new TaskCompletionSource<string>(TaskCreationOptions.RunContinuationsAsynchronously));
        if (!_processJobs.TryAdd(cmd.Id, pending)) return null;
        WriteLocalState(); // the lock screen reads state.json every 2 s
        if (kind == ProcessJobKinds.Kill) _logger.LogInformation("Process kill: {Name} (process {Pid}) handed to the lock screen", target!.Name, target.Pid);
        else if (kind == ProcessJobKinds.Message) _logger.LogInformation("Staff message ({Length} characters): handed to the lock screen", text!.Length);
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

        var (status, result) = ProcessJobAnswers.Ack(job.Kind, answer);
        var what = job.Kind == ProcessJobKinds.Message ? "Staff message" : $"Process {job.Kind}";
        if (answer == null)
        {
            _logger.LogWarning("{What}: the lock screen did not answer in {Seconds} s (is a Windows user signed in, and does the lock screen run?)",
                what, LockScreenAnswerWait.TotalSeconds);
        }
        else if (job.Kind == ProcessJobKinds.Message)
        {
            if (status == "done") _logger.LogInformation("Staff message: shown on the lock screen");
            else _logger.LogWarning("Staff message: the lock screen did not show it ({Result})", result);
        }
        else if (RemoteProcesses.ParseKill(answer) is { } kill)
        {
            _logger.LogInformation("Process kill: {Name} (process {Pid}): {Outcome} {Reason}", kill.Name, kill.Pid, kill.Outcome, kill.Reason ?? "");
        }
        await AckAsync(http, job.Id, status, result, ct);
    }

    /// <summary>
    /// "process_result" of the lock screen: completes the waiting job once. The answer must fit the job (a list for "list", a kill result
    /// for "kill", "shown" for "message", or an error); anything else becomes {"error":"bad_answer"}. 404 for an unknown or finished job.
    /// </summary>
    private PipeResponse CompleteProcessJob(PipeRequest req)
    {
        if (req.JobId is not { } id || !_processJobs.TryGetValue(id, out var pending)) return PipeResponse.Error(404, "unknown_job");
        var result = req.Result;
        if (!ProcessJobAnswers.Fits(pending.Job.Kind, result))
        {
            _logger.LogWarning("Process {Kind}: the lock screen sent an answer that is not valid", pending.Job.Kind);
            result = RemoteProcesses.Error(RemoteProcessErrors.BadAnswer);
        }
        return pending.Answer.TrySetResult(result!) ? new PipeResponse(200, null) : PipeResponse.Error(409, "job_answered");
    }
}
