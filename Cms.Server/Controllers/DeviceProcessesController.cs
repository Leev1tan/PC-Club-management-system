using System.Text.Json;
using Cms.Server.Auth;
using Cms.Server.Data;
using Cms.Server.Devices;
using Cms.Server.Repositories;
using Cms.Shared;
using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Mvc;
using Microsoft.EntityFrameworkCore;

namespace Cms.Server.Controllers;

/// <summary>
/// The process list of a club PC and the end of a process (Owner, Manager, Tech: window titles can show private data of the player).
/// Each request queues a command ("processes" or "kill") and waits up to RemoteProcesses:WaitSeconds (12 s) for the acknowledgement of
/// the agent; the lock screen in the player's session does the job (Cms.Client.ProcessProbe). Clear codes for the admin UI: pc_offline,
/// pc_timeout, agent_outdated (an agent without these commands answers "ignored"), lock_screen_unavailable, processes_busy, pc_error.
/// The list is never stored (its command row is deleted at once) and never audited. A kill request is audited with its result when it
/// names a known PC and a valid target, also when it is refused (a staff member without the right, a protected name); a request that
/// sends nothing to the PC for another reason (not valid, an unknown, pending or offline PC) is not. The server refuses protected names
/// itself (defence in depth: the agent and the lock screen check again).
/// </summary>
[ApiController]
[Route("api/devices/{deviceId:guid}/processes")]
[Authorize(Policy = Policies.AnyStaff)]
public sealed class DeviceProcessesController : ControllerBase
{
    private static readonly TimeSpan OnlineWindow = TimeSpan.FromSeconds(20);

    private readonly CmsDbContext _db;
    private readonly IDeviceRepository _devices;
    private readonly CommandWaits _waits;
    private readonly RemoteProcessOptions _options;
    private readonly AuditLogger? _audit;

    public DeviceProcessesController(CmsDbContext db, IDeviceRepository devices, CommandWaits waits, RemoteProcessOptions options, AuditLogger? audit = null)
    {
        _db = db;
        _devices = devices;
        _waits = waits;
        _options = options;
        _audit = audit;
    }

    /// <summary>The running processes of the PC, as the lock screen sees them now (about 1 s of CPU sampling).</summary>
    [HttpPost]
    public async Task<IActionResult> List(Guid deviceId)
    {
        if (!MayUse()) return Forbidden();
        var device = await _db.Devices.AsNoTracking().FirstOrDefaultAsync(d => d.Id == deviceId);
        if (device == null) return NotFound();
        if (Unusable(device) is { } refusal) return refusal;
        if (!_waits.TryBeginList(deviceId))
            return StatusCode(StatusCodes.Status429TooManyRequests, new { error = "Another list request for this PC runs. Try again in a few seconds.", code = "processes_busy" });

        Guid? commandId = null;
        try
        {
            var cmd = _devices.EnqueueCommand(deviceId, new EnqueueCommandRequest(CommandTypes.Processes, null));
            if (cmd == null) return NotFound();
            commandId = cmd.Id;
            var ack = await WaitAsync(cmd.Id);
            if (ack == null) return NoAnswer();
            if (Refusal(ack) is { } refused) return refused;
            var list = RemoteProcesses.ParseList(ack.Result);
            if (list == null) return PcError("The PC sent a process list that is not valid.");
            return Ok(new ProcessListView(device.Id, device.Hostname, list.TakenUtc, list.SessionId, list.Total, list.Truncated, list.Simulated,
                list.Processes.Take(RemoteProcesses.MaxRows).Select(Guard).ToList()));
        }
        finally
        {
            _waits.EndList(deviceId);
            if (commandId is { } id)
            {
                _waits.Forget(id);
                // The row holds no list (the repository never stores it); it goes too, so nothing grows
                await _db.Commands.Where(c => c.Id == id).ExecuteDeleteAsync(CancellationToken.None);
            }
        }
    }

    /// <summary>
    /// Ends the process (with its child processes) that the list showed: the PC checks pid, name and start time against PID reuse.
    /// 200 with the outcome of the PC (killed, not_found, protected, failed); the errors as in List.
    /// </summary>
    [HttpPost("kill")]
    public async Task<IActionResult> Kill(Guid deviceId, [FromBody] KillProcessRequest request)
    {
        var name = RemoteProcesses.PlainName(request.Name);
        var valid = request.Pid > 0 && name.Length is > 0 and <= RemoteProcesses.MaxTargetNameLength;
        if (!MayUse())
        {
            // Windows test 2026-11-30 (LOW 3): the attempt of a signed-in staff member without the right is audited (who, the PC, the process)
            if (valid && await _db.Devices.AsNoTracking().FirstOrDefaultAsync(d => d.Id == deviceId) is { } known)
                await AuditAsync(await KillAuditAsync(known, new KillTarget(request.Pid, name, request.StartedUtc)), "forbidden", null, false,
                    "refused, only the owner, a manager or a technician may end a process", null);
            return Forbidden();
        }
        if (!valid)
            return BadRequest(new { error = "Give the process id and the name from the process list.", code = "bad_kill_request" });
        var device = await _db.Devices.AsNoTracking().FirstOrDefaultAsync(d => d.Id == deviceId);
        if (device == null) return NotFound();
        if (device.Status != DeviceStatuses.Approved)
            return Conflict(new { error = "The PC is not approved.", code = "device_not_approved" });

        var target = new KillTarget(request.Pid, name, request.StartedUtc);
        var kill = await KillAuditAsync(device, target);

        if (RemoteProcesses.IsProtectedName(name))
        {
            await AuditAsync(kill, "refused", null, false, "refused, a protected Windows or club process", null);
            return Conflict(new { error = "This is a Windows or club process: it is never ended.", code = "process_protected" });
        }
        if (Unusable(device) is { } refusal) return refusal;

        var cmd = _devices.EnqueueCommand(deviceId, new EnqueueCommandRequest(CommandTypes.Kill, JsonSerializer.SerializeToElement(target, RemoteProcesses.Json)));
        if (cmd == null) return NotFound();
        try
        {
            var ack = await WaitAsync(cmd.Id);
            if (ack == null)
            {
                // Never delivered: it must not run later. Delivered: the agent ends it within its own 8 s, or answers "no lock screen"
                var cancelled = await _db.Commands.Where(c => c.Id == cmd.Id && c.Status == "pending")
                    .ExecuteUpdateAsync(s => s.SetProperty(c => c.Status, "expired").SetProperty(c => c.Result, "Not delivered in time"), CancellationToken.None);
                await AuditAsync(kill, "timeout", null, false,
                    $"no answer from the PC in {_options.Wait.TotalSeconds:0} s; {(cancelled > 0 ? "the command was cancelled" : "the PC may still end it")}", cmd.Id);
                return NoAnswer();
            }
            if (string.Equals(ack.Status, "ignored", StringComparison.OrdinalIgnoreCase))
            {
                await AuditAsync(kill, "agent_outdated", null, false, "not ended, the PC software is too old for this command", cmd.Id);
                return Outdated();
            }
            var result = string.Equals(ack.Status, "done", StringComparison.OrdinalIgnoreCase) ? RemoteProcesses.ParseKill(ack.Result) : null;
            if (result == null)
            {
                var error = RemoteProcesses.ParseError(ack.Result);
                await AuditAsync(kill, error ?? "pc_error", null, false, error == RemoteProcessErrors.LockScreenUnavailable
                    ? "not ended, the lock screen of the PC did not answer" : $"not ended, the PC answered: {Cut(error ?? ack.Result)}", cmd.Id);
                return Refusal(ack) ?? PcError("The PC sent a kill result that is not valid.");
            }

            var text = result.Outcome switch
            {
                KillOutcomes.Killed => null,
                KillOutcomes.NotFound => "not ended, it ended already or the id belongs to another process now",
                KillOutcomes.Protected => "not ended, it is a protected Windows or club process",
                _ => $"could not be ended{kill.During}: {Cut(result.Reason) ?? "unknown error"}"
            };
            await AuditAsync(kill, result.Outcome, result.Reason, result.Simulated, text, cmd.Id);
            return Ok(new KillView(result.Outcome, target.Pid, target.Name, result.Reason, device.Hostname, result.Simulated));
        }
        finally
        {
            _waits.Forget(cmd.Id);
        }
    }

    private bool MayUse() => User.IsInRole(StaffRoles.Owner) || User.IsInRole(StaffRoles.Manager) || User.IsInRole(StaffRoles.Tech);

    private ObjectResult Forbidden() => StatusCode(StatusCodes.Status403Forbidden,
        new { error = "Only the owner, a manager or a technician may see and end the processes of a PC.", code = "processes_forbidden" });

    /// <summary>Not approved, or offline (no heartbeat for 20 s): answered at once, nothing queued.</summary>
    private ObjectResult? Unusable(DeviceEntity device)
    {
        if (device.Status != DeviceStatuses.Approved) return Conflict(new { error = "The PC is not approved.", code = "device_not_approved" });
        if (device.LastSeenUtc is not { } seen || DateTimeOffset.UtcNow - seen >= OnlineWindow)
            return Conflict(new { error = "The PC is offline.", code = "pc_offline" });
        return null;
    }

    private async Task<AckCommandRequest?> WaitAsync(Guid commandId)
    {
        var answer = _waits.Wait(commandId);
        var first = await Task.WhenAny(answer, Task.Delay(_options.Wait, HttpContext.RequestAborted));
        return first == answer ? await answer : null;
    }

    private ObjectResult NoAnswer() => StatusCode(StatusCodes.Status504GatewayTimeout,
        new { error = $"The PC did not answer in {_options.Wait.TotalSeconds:0} s.", code = "pc_timeout" });

    private ObjectResult Outdated() => Conflict(new { error = "The club PC software is too old for this. Update it on the PC.", code = "agent_outdated" });

    private ObjectResult PcError(string error) => StatusCode(StatusCodes.Status502BadGateway, new { error, code = "pc_error" });

    /// <summary>A refusal of the PC, or null when it did the job ("done").</summary>
    private ObjectResult? Refusal(AckCommandRequest ack)
    {
        if (string.Equals(ack.Status, "done", StringComparison.OrdinalIgnoreCase)) return null;
        if (string.Equals(ack.Status, "ignored", StringComparison.OrdinalIgnoreCase)) return Outdated();
        return RemoteProcesses.ParseError(ack.Result) switch
        {
            RemoteProcessErrors.LockScreenUnavailable => StatusCode(StatusCodes.Status503ServiceUnavailable,
                new { error = "The lock screen of the PC did not answer.", code = "lock_screen_unavailable" }),
            RemoteProcessErrors.Busy => StatusCode(StatusCodes.Status429TooManyRequests,
                new { error = "The PC is busy with other process requests. Try again in a few seconds.", code = "processes_busy" }),
            var error => PcError($"The PC could not do it: {Cut(error ?? ack.Result) ?? ack.Status}")
        };
    }

    /// <summary>Defence in depth: a protected name is protected whatever the PC says; long strings are cut.</summary>
    private static RemoteProcess Guard(RemoteProcess row)
    {
        var kind = RemoteProcesses.ProtectedKind(row.Name)
                   ?? (row.Kind is ProcessKinds.App or ProcessKinds.Club or ProcessKinds.System ? row.Kind : ProcessKinds.System);
        return row with
        {
            Name = RemoteProcesses.Cut(row.Name, RemoteProcesses.MaxNameLength) ?? "?",
            WindowTitle = RemoteProcesses.Cut(row.WindowTitle, RemoteProcesses.MaxTitleLength),
            Protected = row.Protected || kind != ProcessKinds.App,
            Kind = kind
        };
    }

    private static string? Cut(string? text) => RemoteProcesses.Cut(text, 200);

    /// <summary>The PC, the process and the session that runs on the PC now (and its player), for the audit entry.</summary>
    private async Task<KillAudit> KillAuditAsync(DeviceEntity device, KillTarget target)
    {
        var session = await _db.Sessions.AsNoTracking().FirstOrDefaultAsync(s => s.DeviceId == device.Id && s.Status == "active");
        var player = session?.UserId is { } uid ? await _db.Users.AsNoTracking().Where(u => u.Id == uid).Select(u => u.Username).FirstOrDefaultAsync() : null;
        return new KillAudit(device, target, session?.Id, player);
    }

    private sealed record KillAudit(DeviceEntity Device, KillTarget Target, Guid? SessionId, string? Player)
    {
        public string During => SessionId == null ? "" : $" during the session of {(Player != null ? "@" + Player : "a guest")}";
    }

    /// <summary>One entry per kill request: who (the signed-in staff member), the PC, the process, the session and the result.</summary>
    private Task AuditAsync(KillAudit kill, string outcome, string? reason, bool simulated, string? text, Guid? commandId)
    {
        if (_audit == null) return Task.CompletedTask;
        var t = kill.Target;
        var summary = (text == null
            ? $"Process {t.Name} (pid {t.Pid}) ended on {kill.Device.Hostname}{kill.During}{(reason == "children_left" ? "; some child processes could not be ended" : "")}"
            : $"Process {t.Name} (pid {t.Pid}) on {kill.Device.Hostname}: {text}") + (simulated ? " (simulated: demo mode)" : "");
        return _audit.WriteAsync(AuditActions.DeviceProcessKill, "device", kill.Device.Id, summary, new
        {
            pid = t.Pid, name = t.Name, startedUtc = t.StartedUtc, outcome, reason, hostname = kill.Device.Hostname, sessionId = kill.SessionId,
            player = kill.Player, commandId, simulated
        });
    }
}

/// <summary>The process to end, as the list showed it (StartedUtc null when the PC could not read it).</summary>
public sealed record KillProcessRequest(int Pid, string? Name, DateTimeOffset? StartedUtc);

/// <summary>The process list of a PC. Simulated: demo mode.</summary>
public sealed record ProcessListView(Guid DeviceId, string Hostname, DateTimeOffset TakenUtc, int SessionId, int Total, bool Truncated, bool Simulated,
    IReadOnlyList<RemoteProcess> Processes);

/// <summary>The answer of the PC to a kill (Cms.Shared.KillOutcomes). Simulated: demo mode.</summary>
public sealed record KillView(string Outcome, int Pid, string Name, string? Reason, string Hostname, bool Simulated);
