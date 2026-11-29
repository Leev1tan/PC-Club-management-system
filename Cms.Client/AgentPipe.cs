using System.IO.Pipes;
using System.Text;
using System.Text.Json;

namespace Cms.Client;

/// <summary>Requests of the lock screen to the agent (the agent adds the device key and asks the server).</summary>
public static class PipeOps
{
    /// <summary>What a player can buy on this PC now (GET /api/devices/{id}/login-offers).</summary>
    public const string Offers = "offers";
    /// <summary>Player login and session start (POST /api/devices/{id}/player-login).</summary>
    public const string Login = "login";
    /// <summary>The player ends the session (POST /api/devices/{id}/player-logout).</summary>
    public const string Logout = "logout";
    /// <summary>The bar menu of this PC (GET /api/devices/{id}/bar-menu).</summary>
    public const string Menu = "menu";
    /// <summary>A bar order (POST /api/devices/{id}/orders).</summary>
    public const string Order = "order";
    /// <summary>The player cancels the new order (POST /api/devices/{id}/orders/cancel).</summary>
    public const string OrderCancel = "order_cancel";
    /// <summary>
    /// A club account for a game (POST /api/devices/{id}/game-account, then once its credentials). Only the installed
    /// lock screen may ask (the agent checks the program of the pipe client).
    /// </summary>
    public const string Account = "account";
    /// <summary>
    /// The lock screen reports its state every 5 s (Locked, StaffUnlock). The agent answers at once (no server call) and
    /// logs a lock screen that stops to report while the PC must be locked (Cms.Client.LockScreenWatch).
    /// </summary>
    public const string Status = "status";
    /// <summary>
    /// The result of a process job of the agent (state.json, Cms.Shared.ProcessJob): JobId and Result (the JSON of the process list
    /// or of the kill). The agent answers at once (no server call). Only the installed lock screen may send it.
    /// </summary>
    public const string ProcessResult = "process_result";

    public static readonly IReadOnlyList<string> All = new[] { Offers, Login, Logout, Menu, Order, OrderCancel, Account, Status, ProcessResult };
}

/// <summary>
/// The answer of the agent to "account": the lease of the club account (masked login) and, the first time only, the login
/// and the secret for the client of the platform. The lock screen uses them at once and never shows the secret.
/// </summary>
public sealed record AccountLease(long LeaseId, string Platform, string LoginMask, bool Delivered, string? Login = null, string? Secret = null);

/// <summary>A line of a bar order (product and quantity).</summary>
public sealed record PipeOrderItem(Guid ProductId, int Quantity);

/// <summary>
/// Items and Payment (balance or desk): a bar order. GameId: the game that needs a club account. Locked and StaffUnlock:
/// the state of the lock screen in a "status" report; LockGeneration: the lock generation of state.json that this state
/// comes from (null from an older lock screen), so the agent ignores a report from before its newest lock. JobId and Result: a
/// "process_result" (the id of the process job and its JSON).
/// </summary>
public sealed record PipeRequest(string Op, string? Username = null, string? Secret = null, string? Offer = null, int? Minutes = null, Guid? PackageId = null,
    IReadOnlyList<PipeOrderItem>? Items = null, string? Payment = null, Guid? GameId = null, bool? Locked = null, bool? StaffUnlock = null,
    long? LockGeneration = null, Guid? JobId = null, string? Result = null);

/// <summary>Status: the HTTP status of the server, or 503 when the agent or the server cannot answer. Body: the JSON of the server.</summary>
public sealed record PipeResponse(int Status, string? Body)
{
    public bool Ok => Status is >= 200 and < 300;

    public static PipeResponse Error(int status, string code) => new(status, JsonSerializer.Serialize(new { code }));

    /// <summary>The "code" of an error body, if any.</summary>
    public string? Code => Field("code");

    /// <summary>The first of the "args" of an error body, if any.</summary>
    public string? FirstArg => Arg(0);

    /// <summary>One of the "args" of an error body, if any.</summary>
    public string? Arg(int index)
    {
        try
        {
            using var doc = JsonDocument.Parse(Body ?? "{}");
            return doc.RootElement.ValueKind == JsonValueKind.Object && doc.RootElement.TryGetProperty("args", out var a) &&
                   a.ValueKind == JsonValueKind.Array && a.GetArrayLength() > index ? a[index].ToString() : null;
        }
        catch (JsonException) { return null; }
    }

    private string? Field(string name)
    {
        try
        {
            using var doc = JsonDocument.Parse(Body ?? "{}");
            return doc.RootElement.ValueKind == JsonValueKind.Object && doc.RootElement.TryGetProperty(name, out var v) && v.ValueKind == JsonValueKind.String
                ? v.GetString() : null;
        }
        catch (JsonException) { return null; }
    }

    public T? As<T>() where T : class
    {
        try { return Body == null ? null : JsonSerializer.Deserialize<T>(Body, AgentPipe.Json); }
        catch (JsonException) { return null; }
    }
}

/// <summary>
/// Local pipe between the lock screen (runs as the player) and the agent (a service): the lock screen
/// cannot read the device key, so the agent asks the server for it. One request per connection: a JSON
/// line each way, read within 5 s; a request is at most 512 KB (a process list with window titles), an answer
/// at most 64 KB. On Windows the agent gives the players read and write
/// access only (they cannot create a pipe instance with this name while the agent runs), and the lock
/// screen checks that the pipe server is the agent process (the PID in state.json).
/// </summary>
public static class AgentPipe
{
    public const string Name = "ClubAgent.Launcher";
    public const int MaxMessageBytes = 16 * 1024;
    /// <summary>The longest request line the agent reads: a process_result with 400 rows and their window titles fits.</summary>
    public const int MaxRequestBytes = 512 * 1024;
    public const int MaxConnections = 4;
    public static readonly TimeSpan ReadTimeout = TimeSpan.FromSeconds(5);

    internal static readonly JsonSerializerOptions Json = new(JsonSerializerDefaults.Web);

    /// <summary>Reads bytes up to a newline; null when the message is too long or the stream ends first.</summary>
    internal static async Task<string?> ReadLineAsync(Stream stream, int max, CancellationToken ct)
    {
        var buffer = new MemoryStream();
        var one = new byte[1024];
        while (true)
        {
            var n = await stream.ReadAsync(one, ct);
            if (n == 0) return null;
            var newline = Array.IndexOf(one, (byte)'\n', 0, n);
            buffer.Write(one, 0, newline >= 0 ? newline : n);
            if (buffer.Length > max) return null;
            if (newline >= 0) return Encoding.UTF8.GetString(buffer.ToArray());
        }
    }

    internal static async Task WriteLineAsync(Stream stream, string json, CancellationToken ct)
    {
        var bytes = Encoding.UTF8.GetBytes(json + "\n");
        await stream.WriteAsync(bytes, ct);
        await stream.FlushAsync(ct);
    }

    public static PipeRequest? ParseRequest(string? line)
    {
        if (string.IsNullOrWhiteSpace(line)) return null;
        try
        {
            var req = JsonSerializer.Deserialize<PipeRequest>(line, Json);
            return req != null && PipeOps.All.Contains(req.Op) ? req : null;
        }
        catch (JsonException)
        {
            return null;
        }
    }
}

/// <summary>The pipe server of the agent: answers each connection with the handler (at most 4 at a time).</summary>
public sealed class AgentPipeServer
{
    private readonly Func<bool, NamedPipeServerStream> _create;
    private readonly Func<PipeRequest, CancellationToken, Task<PipeResponse>> _handle;
    private readonly Action<Exception>? _log;
    private readonly Func<NamedPipeServerStream, PipeRequest, bool>? _authorize;
    private readonly SemaphoreSlim _slots = new(AgentPipe.MaxConnections);

    /// <param name="create">Creates a listening instance; the argument is true for the first one (FirstPipeInstance on Windows).</param>
    /// <param name="authorize">Checks the client of a request (for example the program of the club account request); false = 403 pipe_client_untrusted.</param>
    public AgentPipeServer(Func<bool, NamedPipeServerStream> create, Func<PipeRequest, CancellationToken, Task<PipeResponse>> handle, Action<Exception>? log = null,
        Func<NamedPipeServerStream, PipeRequest, bool>? authorize = null)
    {
        _create = create;
        _handle = handle;
        _log = log;
        _authorize = authorize;
    }

    /// <summary>
    /// Accepts connections until cancelled. The next instance listens BEFORE the connected one is answered: if the answered
    /// instance were the last one, its end would close the name for a moment (on Unix the socket of the name closes with its
    /// last instance; on Windows a client gets "busy"), and a client that connected in that moment was reset.
    /// </summary>
    public async Task RunAsync(CancellationToken ct)
    {
        var first = true;
        NamedPipeServerStream? listening = null;
        try
        {
            while (!ct.IsCancellationRequested)
            {
                if (listening == null)
                {
                    try
                    {
                        listening = _create(first);
                        first = false;
                    }
                    catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
                    {
                        _log?.Invoke(ex); // another process holds the name, or the pipe limit is reached
                        try { await Task.Delay(TimeSpan.FromSeconds(2), ct); } catch (OperationCanceledException) { return; }
                        continue;
                    }
                }
                try
                {
                    await listening.WaitForConnectionAsync(ct);
                }
                catch (OperationCanceledException)
                {
                    return;
                }
                catch (IOException ex)
                {
                    _log?.Invoke(ex);
                    await listening.DisposeAsync();
                    listening = null;
                    continue;
                }
                var connected = listening;
                listening = null;
                try
                {
                    listening = _create(false); // the next instance listens before this one closes
                }
                catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
                {
                    _log?.Invoke(ex); // all instances busy: the loop tries again
                }
                // Answered in the background, never inside the accept loop (a handler that completes at once would otherwise
                // close this instance before the next one exists)
                _ = Task.Run(() => ServeAsync(connected, ct), CancellationToken.None);
            }
        }
        finally
        {
            if (listening != null) await listening.DisposeAsync();
        }
    }

    private bool SafeAuthorize(NamedPipeServerStream stream, PipeRequest req)
    {
        try { return _authorize!(stream, req); }
        catch (Exception ex)
        {
            _log?.Invoke(ex);
            return false; // fail closed
        }
    }

    private async Task ServeAsync(NamedPipeServerStream stream, CancellationToken ct)
    {
        await using (stream)
        {
            if (!await _slots.WaitAsync(0, CancellationToken.None)) return; // too many at once: closed without an answer
            try
            {
                using var timeout = CancellationTokenSource.CreateLinkedTokenSource(ct);
                timeout.CancelAfter(AgentPipe.ReadTimeout);
                string? line;
                try { line = await AgentPipe.ReadLineAsync(stream, AgentPipe.MaxRequestBytes, timeout.Token); }
                catch (OperationCanceledException) { return; }
                var req = AgentPipe.ParseRequest(line);
                PipeResponse response;
                if (req == null) response = PipeResponse.Error(400, "bad_request");
                else if (_authorize != null && !SafeAuthorize(stream, req)) response = PipeResponse.Error(403, "pipe_client_untrusted");
                else
                {
                    try { response = await _handle(req, ct); }
                    catch (Exception ex) when (ex is not OperationCanceledException)
                    {
                        _log?.Invoke(ex);
                        response = PipeResponse.Error(500, "agent_error");
                    }
                }
                await AgentPipe.WriteLineAsync(stream, JsonSerializer.Serialize(response, AgentPipe.Json), ct);
            }
            catch (Exception ex) when (ex is IOException or ObjectDisposedException or OperationCanceledException)
            {
                // the lock screen went away
            }
            finally
            {
                _slots.Release();
            }
        }
    }
}

public static class AgentPipeClient
{
    /// <summary>
    /// The agent gives a club account only to the installed lock screen: the program of the pipe client must be the
    /// configured launcher (full normalized local path, case-insensitive, \ and / the same; Cms.Client.LauncherPath).
    /// A player's own program gets 403.
    /// </summary>
    public static bool IsTrustedLauncher(string? clientImagePath, string? launcherPath) => LauncherPath.Same(clientImagePath, launcherPath);

    /// <summary>
    /// On Windows the lock screen lets the agent impersonate it for one check (the agent runs as LocalService and reads the
    /// program of the client as the client). The agent is the pipe server only after VerifyAgentPipe; a pipe created by
    /// another program could impersonate only the player's own account.
    /// </summary>
    private static System.Security.Principal.TokenImpersonationLevel ImpersonationLevel =>
        OperatingSystem.IsWindows() ? System.Security.Principal.TokenImpersonationLevel.Impersonation : System.Security.Principal.TokenImpersonationLevel.None;

    /// <summary>
    /// Sends one request. 503 agent_unavailable when the agent does not answer in time; 503 agent_untrusted
    /// when verify refuses the pipe server (it is not the agent).
    /// </summary>
    public static async Task<PipeResponse> SendAsync(string pipeName, PipeRequest request, TimeSpan timeout,
        Func<NamedPipeClientStream, bool>? verify = null, CancellationToken ct = default)
    {
        using var cts = CancellationTokenSource.CreateLinkedTokenSource(ct);
        cts.CancelAfter(timeout);
        try
        {
            await using var client = new NamedPipeClientStream(".", pipeName, PipeDirection.InOut, PipeOptions.Asynchronous, ImpersonationLevel);
            await client.ConnectAsync(cts.Token);
            if (verify != null && !verify(client)) return PipeResponse.Error(503, "agent_untrusted");
            await AgentPipe.WriteLineAsync(client, JsonSerializer.Serialize(request, AgentPipe.Json), cts.Token);
            var line = await AgentPipe.ReadLineAsync(client, AgentPipe.MaxMessageBytes * 4, cts.Token);
            var response = line == null ? null : JsonSerializer.Deserialize<PipeResponse>(line, AgentPipe.Json);
            return response ?? PipeResponse.Error(503, "agent_unavailable");
        }
        catch (Exception ex) when (ex is OperationCanceledException or TimeoutException or IOException or JsonException or UnauthorizedAccessException)
        {
            return PipeResponse.Error(503, "agent_unavailable");
        }
    }
}
