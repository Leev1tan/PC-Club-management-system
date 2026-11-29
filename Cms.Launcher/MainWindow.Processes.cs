using System.Media;
using System.Windows;
using System.Windows.Interop;
using Cms.Client;
using Cms.Shared;

namespace Cms.Launcher;

/// <summary>
/// The jobs of the agent: the process list and the kill of the admin UI, and the staff message. The agent (LocalService, session 0)
/// cannot see the window titles of this session, end the player's programs or show a window here, so it puts a job into state.json;
/// this lock screen runs as the player in the player's session, does the job (a process job off the UI thread with
/// Cms.Client.ProcessProbe: the rules of Cms.Shared.RemoteProcesses, never a Windows or club process; a message on the UI thread)
/// and sends the result to the agent through the pipe. Process jobs run one after the other; each job once
/// (Cms.Client.ProcessJobTrigger), so a staff message shows once.
/// </summary>
public partial class MainWindow
{
    private static readonly TimeSpan ProcessResultTimeout = TimeSpan.FromSeconds(5);
    private readonly ProcessJobTrigger _processJobs = new();
    private readonly SemaphoreSlim _processJobGate = new(1, 1);
    private StaffMessageNotice? _staffNotice;

    private void HandleProcessJobs(IReadOnlyList<ProcessJob>? jobs, DateTimeOffset now)
    {
        foreach (var job in _processJobs.Take(jobs, now))
        {
            if (job.Kind == ProcessJobKinds.Message) _ = SendJobResultAsync(job, ShowStaffMessage(job.Text));
            else _ = RunProcessJobAsync(job);
        }
    }

    /// <summary>
    /// Shows a staff message on top of everything, locked or in a session (StaffMessageNotice); one at a time: a new message replaces
    /// the open one. "shown", or {"error":"not_shown"} when the window could not open.
    /// </summary>
    private string ShowStaffMessage(string? raw)
    {
        var text = StaffMessages.Clean(raw); // the agent cleaned it already: plain text, cut to a safe length
        if (text == null) return RemoteProcesses.Error(StaffMessages.NotShown);
        try
        {
            var old = _staffNotice;
            var notice = new StaffMessageNotice(_texts, text, TryFindResource("CyberButton") as Style);
            notice.Closed += (_, _) => { if (ReferenceEquals(_staffNotice, notice)) _staffNotice = null; };
            _staffNotice = notice;
            notice.Show();
            try { old?.Close(); } catch (InvalidOperationException) { /* it closes already */ }
            try { SystemSounds.Asterisk.Play(); } catch { /* no sound device */ }
            RaiseStaffNotice();
            return StaffMessages.Shown;
        }
        catch (Exception ex) when (ex is not OutOfMemoryException)
        {
            return RemoteProcesses.Error(StaffMessages.NotShown);
        }
    }

    /// <summary>
    /// The notice of a staff message on top of the top-most band, without the focus: every second from the guard (after the lock
    /// screen while locked; above a game that makes itself top-most in a session).
    /// </summary>
    private void RaiseStaffNotice()
    {
        if (_staffNotice is not { IsVisible: true } notice) return;
        var hwnd = new WindowInteropHelper(notice).Handle;
        if (hwnd != 0) SetWindowPos(hwnd, HwndTopMost, 0, 0, 0, 0, SwpNoMove | SwpNoSize | SwpNoActivate);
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
            await SendJobResultAsync(job, result); // back on the UI thread
        }
        finally
        {
            _processJobGate.Release();
        }
    }

    /// <summary>The result of a job to the agent. Call it on the UI thread: VerifyAgentPipe reads the agent process id of the last state.json.</summary>
    private async Task SendJobResultAsync(ProcessJob job, string result)
    {
        try
        {
            await AgentPipeClient.SendAsync(AgentPipe.Name, new PipeRequest(PipeOps.ProcessResult, JobId: job.Id, Result: result),
                ProcessResultTimeout, VerifyAgentPipe);
        }
        catch (Exception)
        {
            // best effort: the agent answers "the lock screen did not answer" after 8 s
        }
    }
}
