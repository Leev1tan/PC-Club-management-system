using Cms.Client;
using Cms.Shared;

namespace Cms.Launcher;

/// <summary>
/// The process list and the kill of the admin UI. The agent (LocalService, session 0) cannot see the window titles of this session
/// or end the player's programs, so it puts a job into state.json; this lock screen runs as the player in the player's session, does
/// the job off the UI thread (Cms.Client.ProcessProbe: the rules of Cms.Shared.RemoteProcesses, never a Windows or club process) and
/// sends the result to the agent through the pipe. Jobs run one after the other; each job once (Cms.Client.ProcessJobTrigger).
/// </summary>
public partial class MainWindow
{
    private static readonly TimeSpan ProcessResultTimeout = TimeSpan.FromSeconds(5);
    private readonly ProcessJobTrigger _processJobs = new();
    private readonly SemaphoreSlim _processJobGate = new(1, 1);

    private void HandleProcessJobs(IReadOnlyList<ProcessJob>? jobs, DateTimeOffset now)
    {
        foreach (var job in _processJobs.Take(jobs, now)) _ = RunProcessJobAsync(job);
    }

    private async Task RunProcessJobAsync(ProcessJob job)
    {
        await _processJobGate.WaitAsync();
        try
        {
            string result;
            try
            {
                var session = ProcessProbe.CurrentSessionId;
                result = await Task.Run(() => ProcessProbe.RunAsync(job, session, ProcessProbe.CpuInterval));
            }
            catch (Exception ex) when (ex is not OutOfMemoryException)
            {
                result = RemoteProcesses.Error(RemoteProcessErrors.BadAnswer);
            }
            // Back on the UI thread: VerifyAgentPipe reads the agent process id of the last state.json
            await AgentPipeClient.SendAsync(AgentPipe.Name, new PipeRequest(PipeOps.ProcessResult, JobId: job.Id, Result: result),
                ProcessResultTimeout, VerifyAgentPipe);
        }
        catch (Exception)
        {
            // best effort: the agent answers "the lock screen did not answer" after 8 s
        }
        finally
        {
            _processJobGate.Release();
        }
    }
}
