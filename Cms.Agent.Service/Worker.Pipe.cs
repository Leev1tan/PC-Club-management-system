using System.IO.Pipes;
using System.Net;
using System.Net.Http.Json;
using System.Runtime.InteropServices;
using System.Security.AccessControl;
using System.Security.Principal;
using System.Text.Json;
using Cms.Client;
using Microsoft.Win32.SafeHandles;

namespace Cms.Agent.Service;

/// <summary>
/// The pipe of the lock screen (Cms.Client.AgentPipe): the launcher runs as the player and cannot read the
/// device key, so it asks the agent, and the agent asks the server with the key of this PC. Only these requests
/// exist: the offers of the zone, the player login, the end of the player's session, the bar menu, a bar order,
/// the player's cancel of a new order, and a club account for a game. Two more are answered by the agent itself: the status of
/// the lock screen and the result of a process job (Worker.Processes.cs).
/// The secret of a login goes to the server only; it is never logged or written to disk. The credentials of a club
/// account go only to the installed lock screen (the program of the pipe client is checked), in memory, never logged.
/// </summary>
public partial class Worker
{
    private static readonly TimeSpan PipeServerTimeout = TimeSpan.FromSeconds(15);
    /// <summary>The installed lock screen; only this program gets club account credentials (AccountPool:LauncherPath).</summary>
    private const string DefaultLauncherPath = @"C:\ClubLauncher\Cms.Launcher.exe";

    [DllImport("kernel32.dll", SetLastError = true)]
    private static extern bool GetNamedPipeClientProcessId(SafePipeHandle pipe, out uint clientProcessId);

    [DllImport("kernel32.dll", SetLastError = true)]
    private static extern bool GetNamedPipeClientSessionId(SafePipeHandle pipe, out uint clientSessionId);

    [DllImport("advapi32.dll", SetLastError = true)]
    private static extern bool ImpersonateNamedPipeClient(SafePipeHandle pipe);

    [DllImport("advapi32.dll", SetLastError = true)]
    private static extern bool RevertToSelf();

    [DllImport("kernel32.dll", SetLastError = true)]
    private static extern SafeProcessHandle OpenProcess(uint desiredAccess, bool inheritHandle, uint processId);

    [DllImport("kernel32.dll", SetLastError = true, CharSet = CharSet.Unicode, EntryPoint = "QueryFullProcessImageNameW")]
    private static extern bool QueryFullProcessImageName(SafeProcessHandle process, uint flags, char[] exeName, ref uint size);

    [DllImport("kernel32.dll")]
    private static extern uint WTSGetActiveConsoleSessionId();

    private const uint ProcessQueryLimitedInformation = 0x1000;

    /// <summary>An error of the pipe server goes to ExecuteAsync, which logs it and starts the pipe again after 5 s.</summary>
    private Task RunLauncherPipeAsync(CancellationToken ct) =>
        new AgentPipeServer(CreatePipe, HandlePipeAsync, ex => _logger.LogDebug(ex, "Launcher pipe"), AuthorizePipeClient).RunAsync(ct);

    /// <summary>
    /// Players (Users) may read and write the pipe but not create an instance of it, so nobody can take
    /// the name while the agent runs; the first instance is created with FirstPipeInstance.
    /// </summary>
    private static NamedPipeServerStream CreatePipe(bool first)
    {
        var security = new PipeSecurity();
        security.AddAccessRule(new PipeAccessRule(new SecurityIdentifier(WellKnownSidType.BuiltinUsersSid, null),
            PipeAccessRights.ReadWrite | PipeAccessRights.Synchronize, AccessControlType.Allow));
        security.AddAccessRule(new PipeAccessRule(new SecurityIdentifier(WellKnownSidType.LocalSystemSid, null), PipeAccessRights.FullControl, AccessControlType.Allow));
        security.AddAccessRule(new PipeAccessRule(new SecurityIdentifier(WellKnownSidType.BuiltinAdministratorsSid, null), PipeAccessRights.FullControl, AccessControlType.Allow));
        if (WindowsIdentity.GetCurrent().User is { } self)
            security.AddAccessRule(new PipeAccessRule(self, PipeAccessRights.FullControl, AccessControlType.Allow));
        var options = PipeOptions.Asynchronous | (first ? PipeOptions.FirstPipeInstance : PipeOptions.None);
        return NamedPipeServerStreamAcl.Create(AgentPipe.Name, PipeDirection.InOut, AgentPipe.MaxConnections, PipeTransmissionMode.Byte,
            options, AgentPipe.MaxMessageBytes, AgentPipe.MaxMessageBytes, security);
    }

    /// <summary>
    /// A club account request must come from the installed lock screen: the program of the pipe client (its process id from
    /// the pipe) must be AccountPool:LauncherPath, in the session of the player at the console (AccountPool:ConsoleSessionOnly,
    /// default true). Every other request is allowed (the players may use the pipe). Fails closed: any error refuses.
    /// </summary>
    private bool AuthorizePipeClient(NamedPipeServerStream stream, PipeRequest req)
    {
        // A club account, the status of the lock screen (a fake status of a player's program must not hide a dead lock screen) and a
        // process result (a player's program must not hide a process from the staff or fake the end of one)
        if (req.Op is not (PipeOps.Account or PipeOps.Status or PipeOps.ProcessResult)) return true;
        var launcher = _config["AccountPool:LauncherPath"];
        if (string.IsNullOrWhiteSpace(launcher)) launcher = DefaultLauncherPath;
        var consoleOnly = _config.GetValue("AccountPool:ConsoleSessionOnly", true);

        uint? pid = GetNamedPipeClientProcessId(stream.SafePipeHandle, out var p) ? p : null;
        uint? session = GetNamedPipeClientSessionId(stream.SafePipeHandle, out var s) ? s : null;
        var path = pid is { } id ? ReadClientImagePath(stream, id) : null;
        var console = WTSGetActiveConsoleSessionId();
        var verdict = PipeClientCheck.Decide(path, launcher, session, console, consoleOnly);
        if (verdict != PipeClientVerdict.Trusted && req.Op == PipeOps.Status)
            _logger.LogDebug("Lock screen pipe: a status report from {Path} (session {Session}) ignored: {Verdict}", path ?? "?", session?.ToString() ?? "?", verdict);
        else if (verdict != PipeClientVerdict.Trusted && req.Op == PipeOps.ProcessResult)
            _logger.LogWarning("Lock screen pipe: a process result from {Path} (process {Pid}, session {Session}) refused: {Verdict} (only {Launcher} may send it)",
                path ?? "?", pid?.ToString() ?? "?", session?.ToString() ?? "?", verdict, launcher);
        else if (verdict != PipeClientVerdict.Trusted)
            _logger.LogWarning("Lock screen pipe: a club account request from {Path} (process {Pid}, session {Session}, console {Console}) refused: {Verdict} " +
                               "(only {Launcher} in the console session may ask)", path ?? "?", pid?.ToString() ?? "?", session?.ToString() ?? "?", console, verdict, launcher);
        return verdict == PipeClientVerdict.Trusted;
    }

    /// <summary>
    /// The full path of the program of the pipe client, or null. The agent runs as LocalService and has no access to a
    /// process of the player (Process.MainModule is empty, Windows test 2026-11-27, defect 3), so it opens the process with
    /// PROCESS_QUERY_LIMITED_INFORMATION while it impersonates the client (the player may query the own process). The
    /// agent stays LocalService. RevertToSelf runs in finally; if it fails, the agent ends at once (FailFast) rather than go
    /// on as the player, and Windows starts the service again (restart actions of the installer).
    /// </summary>
    private string? ReadClientImagePath(NamedPipeServerStream stream, uint pid)
    {
        if (!ImpersonateNamedPipeClient(stream.SafePipeHandle))
        {
            _logger.LogWarning("Lock screen pipe: cannot impersonate the client (error {Error})", Marshal.GetLastWin32Error());
            return null;
        }
        try
        {
            using var process = OpenProcess(ProcessQueryLimitedInformation, false, pid);
            if (process.IsInvalid) return null;
            var buffer = new char[1024];
            var size = (uint)buffer.Length;
            return QueryFullProcessImageName(process, 0, buffer, ref size) ? new string(buffer, 0, (int)size) : null;
        }
        finally
        {
            if (!RevertToSelf()) Environment.FailFast("ClubAgent: RevertToSelf failed after the check of a pipe client");
        }
    }

    private sealed record LeaseAnswer(long LeaseId, string Platform, string LoginMask, bool Delivered);
    private sealed record CredentialAnswer(long LeaseId, string Platform, string Login, string Secret);

    /// <summary>
    /// A club account for a game: the lease of this PC (the server picks a free account of the platform), then, the first
    /// time only, its credentials. They go to the lock screen in the answer and nowhere else (no log, no file).
    /// </summary>
    private async Task<PipeResponse> HandleAccountAsync(HttpClient http, PipeRequest req, CancellationToken ct)
    {
        if (req.GameId is not { } gameId || gameId == Guid.Empty) return PipeResponse.Error(400, "bad_request");
        using var leaseMessage = new HttpRequestMessage(HttpMethod.Post, $"api/devices/{_deviceId}/game-account") { Content = JsonContent.Create(new { gameId }) };
        leaseMessage.Headers.Add("X-Device-Key", _deviceKey);
        using var leaseResponse = await http.SendAsync(leaseMessage, ct);
        var leaseBody = await leaseResponse.Content.ReadAsStringAsync(ct);
        if (!leaseResponse.IsSuccessStatusCode)
        {
            _logger.LogInformation("Lock screen: club account refused by the server ({Status})", (int)leaseResponse.StatusCode);
            return new PipeResponse((int)leaseResponse.StatusCode, string.IsNullOrWhiteSpace(leaseBody) ? null : leaseBody);
        }
        var lease = JsonSerializer.Deserialize<LeaseAnswer>(leaseBody, JsonOptions);
        if (lease == null) return PipeResponse.Error(502, "bad_answer");
        if (lease.Delivered)
            return new PipeResponse(200, JsonSerializer.Serialize(new AccountLease(lease.LeaseId, lease.Platform, lease.LoginMask, true), JsonOptions));

        using var credentialMessage = new HttpRequestMessage(HttpMethod.Post, $"api/devices/{_deviceId}/game-account/{lease.LeaseId}/credential") { Content = JsonContent.Create(new { }) };
        credentialMessage.Headers.Add("X-Device-Key", _deviceKey);
        using var credentialResponse = await http.SendAsync(credentialMessage, ct);
        var credentialBody = await credentialResponse.Content.ReadAsStringAsync(ct);
        if (!credentialResponse.IsSuccessStatusCode)
        {
            _logger.LogInformation("Lock screen: the credentials of club account {Mask} refused by the server ({Status})", lease.LoginMask, (int)credentialResponse.StatusCode);
            return new PipeResponse((int)credentialResponse.StatusCode, string.IsNullOrWhiteSpace(credentialBody) ? null : credentialBody);
        }
        var credential = JsonSerializer.Deserialize<CredentialAnswer>(credentialBody, JsonOptions);
        if (credential == null) return PipeResponse.Error(502, "bad_answer");
        _logger.LogInformation("Lock screen: club account {Mask} ({Platform}) handed to the lock screen", lease.LoginMask, lease.Platform);
        return new PipeResponse(200, JsonSerializer.Serialize(new AccountLease(lease.LeaseId, lease.Platform, lease.LoginMask, false, credential.Login, credential.Secret), JsonOptions));
    }

    private async Task<PipeResponse> HandlePipeAsync(PipeRequest req, CancellationToken ct)
    {
        if (req.Op == PipeOps.Status)
        {
            // Answered here, also while the server is down; a report from before the newest lock is only a sign of life
            lock (_gate) _screen.Report(DateTimeOffset.UtcNow, req.Locked ?? true, req.StaffUnlock ?? false, req.LockGeneration);
            return new PipeResponse(200, null);
        }
        if (req.Op == PipeOps.ProcessResult) return CompleteProcessJob(req); // answered here: the command waits for it
        string? serverUrl;
        lock (_gate) serverUrl = _serverUrl;
        if (_deviceId == Guid.Empty || string.IsNullOrWhiteSpace(_deviceKey) || _enrollmentStatus != "approved" || string.IsNullOrWhiteSpace(serverUrl))
            return PipeResponse.Error(503, "agent_not_ready");

        var http = _httpClientFactory.CreateClient();
        http.BaseAddress = new Uri(serverUrl.TrimEnd('/') + "/");
        http.Timeout = PipeServerTimeout;
        if (req.Op == PipeOps.Account)
        {
            try
            {
                return await HandleAccountAsync(http, req, ct);
            }
            catch (Exception ex) when (ex is HttpRequestException or TaskCanceledException or JsonException)
            {
                return PipeResponse.Error((int)HttpStatusCode.ServiceUnavailable, "server_unreachable");
            }
        }
        using var message = req.Op switch
        {
            PipeOps.Offers => new HttpRequestMessage(HttpMethod.Get, $"api/devices/{_deviceId}/login-offers"),
            PipeOps.Login => new HttpRequestMessage(HttpMethod.Post, $"api/devices/{_deviceId}/player-login")
            {
                Content = JsonContent.Create(new { username = req.Username, secret = req.Secret, offer = req.Offer, minutes = req.Minutes, packageId = req.PackageId })
            },
            PipeOps.Menu => new HttpRequestMessage(HttpMethod.Get, $"api/devices/{_deviceId}/bar-menu"),
            PipeOps.Order => new HttpRequestMessage(HttpMethod.Post, $"api/devices/{_deviceId}/orders")
            {
                Content = JsonContent.Create(new
                {
                    items = (req.Items ?? Array.Empty<PipeOrderItem>()).Take(20).Select(i => new { productId = i.ProductId, quantity = i.Quantity }),
                    payment = req.Payment
                })
            },
            PipeOps.OrderCancel => new HttpRequestMessage(HttpMethod.Post, $"api/devices/{_deviceId}/orders/cancel") { Content = JsonContent.Create(new { }) },
            _ => new HttpRequestMessage(HttpMethod.Post, $"api/devices/{_deviceId}/player-logout") { Content = JsonContent.Create(new { }) }
        };
        message.Headers.Add("X-Device-Key", _deviceKey);
        try
        {
            using var resp = await http.SendAsync(message, ct);
            var body = await resp.Content.ReadAsStringAsync(ct);
            if (resp.IsSuccessStatusCode && req.Op is not (PipeOps.Offers or PipeOps.Menu))
            {
                // The session changed: the next heartbeat brings it to the lock screen at once
                _nextHeartbeatUtc = DateTimeOffset.UtcNow;
                _logger.LogInformation("Lock screen: {Op} done", req.Op);
            }
            else if (!resp.IsSuccessStatusCode)
            {
                _logger.LogInformation("Lock screen: {Op} refused by the server ({Status})", req.Op, (int)resp.StatusCode);
            }
            return new PipeResponse((int)resp.StatusCode, string.IsNullOrWhiteSpace(body) ? null : body);
        }
        catch (Exception ex) when (ex is HttpRequestException or TaskCanceledException)
        {
            return PipeResponse.Error((int)HttpStatusCode.ServiceUnavailable, "server_unreachable");
        }
    }
}
