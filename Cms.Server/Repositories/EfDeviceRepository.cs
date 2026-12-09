using System.Text.Json;
using Cms.Server.Auth;
using Cms.Server.Controllers;
using Cms.Server.Data;
using Cms.Shared;
using Microsoft.EntityFrameworkCore;

namespace Cms.Server.Repositories;

public class EfDeviceRepository : IDeviceRepository
{
    private readonly CmsDbContext _db;
    private readonly DeviceRuntimeState? _runtime;
    private readonly DeviceEnrollmentOptions _enrollment;
    private readonly RetentionOptions _retention;
    private readonly Cms.Server.Devices.CommandWaits? _waits;
    private readonly Cms.Server.Devices.AgentHotPath? _hot;

    /// <summary>Devices.LastSeenUtc is written at most this often (online = seen in the last 20 s).</summary>
    private static readonly TimeSpan LastSeenResolution = TimeSpan.FromSeconds(5);

    public EfDeviceRepository(CmsDbContext db, DeviceRuntimeState? runtime = null, DeviceEnrollmentOptions? enrollment = null,
        RetentionOptions? retention = null, Cms.Server.Devices.CommandWaits? waits = null, Cms.Server.Devices.AgentHotPath? hot = null)
    {
        _db = db;
        _waits = waits;
        _hot = hot;
        _runtime = runtime;
        _enrollment = enrollment ?? new DeviceEnrollmentOptions();
        _retention = retention ?? new RetentionOptions();
    }

    /// <summary>
    /// Registration never hands out the key of an existing PC:
    ///  1. With the current device key: updates the PC and returns the same key (re-registration).
    ///  2. With the enrollment token: approved at once; a PC with the same host name gets a NEW key
    ///     (reinstall), which ends the old key. Of two records of the host name: the approved one seen last.
    ///  3. Without both: a new "pending" PC that does nothing until staff approve it.
    /// </summary>
    public DeviceRegistrationResult Register(DeviceRegistrationRequest request) => RegisterCore(request, false, default).GetAwaiter().GetResult();

    public Task<DeviceRegistrationResult> RegisterAsync(DeviceRegistrationRequest request, CancellationToken ct = default) => RegisterCore(request, true, ct);

    // async = false: every await below completes at once (the synchronous EF Core calls), so Register never blocks on a task
    private async Task<DeviceRegistrationResult> RegisterCore(DeviceRegistrationRequest request, bool async, CancellationToken ct)
    {
        var now = DateTimeOffset.UtcNow;
        var hostname = (request.Hostname ?? string.Empty).Trim();
        if (hostname.Length is 0 or > 255) return DeviceRegistrationResult.Invalid("Hostname is required (at most 255 characters).");
        var os = Truncate(request.OsVersion, 255);
        var agentVersion = Truncate(request.AgentVersion, 50);

        if (!string.IsNullOrEmpty(request.DeviceKey))
        {
            var hash = DeviceKeys.Hash(request.DeviceKey);
            var known = async ? await _db.Devices.FirstOrDefaultAsync(d => d.DeviceKey == hash, ct) : _db.Devices.FirstOrDefault(d => d.DeviceKey == hash);
            if (known == null || known.Status == DeviceStatuses.Revoked || (request.DeviceId.HasValue && request.DeviceId != known.Id))
                return DeviceRegistrationResult.Unauthorized("Unknown or revoked device key.");
            known.OsVersion = os;
            known.AgentVersion = agentVersion;
            known.LastSeenUtc = now;
            await SaveAsync(async, ct);
            return DeviceRegistrationResult.Ok(new DeviceRegistrationResponse(known.Id, request.DeviceKey, known.Status), DeviceRegistrationKind.ReRegistered);
        }

        var key = DeviceKeys.Generate();
        if (!string.IsNullOrEmpty(request.Token))
        {
            if (!_enrollment.TokenMatches(request.Token))
                return DeviceRegistrationResult.Unauthorized("Wrong enrollment token.");

            // Reinstall of a known PC: keep its zone, position and history, replace the key. With two records of the host
            // name (for example one approved from the pending list), the approved one that the PC used last, then the newest
            // registration (Windows test 2026-12-01, LOW 6: without an order the oldest record was taken). Sorted in memory:
            // EF Core cannot sort DateTimeOffset on SQLite.
            var sameName = _db.Devices.Where(d => d.Hostname == hostname && d.Status != DeviceStatuses.Revoked);
            var existing = (async ? await sameName.ToListAsync(ct) : sameName.ToList())
                .OrderBy(d => d.Status == DeviceStatuses.Approved ? 0 : 1)
                .ThenByDescending(d => d.LastSeenUtc ?? DateTimeOffset.MinValue)
                .ThenByDescending(d => d.RegisteredUtc ?? DateTimeOffset.MinValue)
                .ThenBy(d => d.Id)
                .FirstOrDefault();
            if (existing != null)
            {
                existing.DeviceKey = DeviceKeys.Hash(key);
                existing.Status = DeviceStatuses.Approved;
                existing.OsVersion = os;
                existing.AgentVersion = agentVersion;
                existing.LastSeenUtc = now;
                await SaveAsync(async, ct);
                return DeviceRegistrationResult.Ok(new DeviceRegistrationResponse(existing.Id, key, existing.Status), DeviceRegistrationKind.ReEnrolled);
            }
            return DeviceRegistrationResult.Ok(await CreateAsync(hostname, os, agentVersion, key, DeviceStatuses.Approved, now, async, ct), DeviceRegistrationKind.Enrolled);
        }

        if (!_enrollment.AllowPendingRegistration)
            return DeviceRegistrationResult.Unauthorized("An enrollment token is required to register a PC.");
        var pendingCount = async
            ? await _db.Devices.CountAsync(d => d.Status == DeviceStatuses.Pending, ct)
            : _db.Devices.Count(d => d.Status == DeviceStatuses.Pending);
        if (pendingCount >= _enrollment.MaxPendingDevices)
            return DeviceRegistrationResult.Unauthorized("Too many PCs wait for approval. Approve or reject them in the admin UI.");
        return DeviceRegistrationResult.Ok(await CreateAsync(hostname, os, agentVersion, key, DeviceStatuses.Pending, now, async, ct), DeviceRegistrationKind.Pending);
    }

    private async Task SaveAsync(bool async, CancellationToken ct)
    {
        if (async) await _db.SaveChangesAsync(ct);
        else _db.SaveChanges();
    }

    private async Task<DeviceRegistrationResponse> CreateAsync(string hostname, string os, string agentVersion, string key, string status, DateTimeOffset now,
        bool async, CancellationToken ct)
    {
        var device = new DeviceEntity
        {
            Id = Guid.NewGuid(),
            Hostname = hostname,
            OsVersion = os,
            AgentVersion = agentVersion,
            DeviceKey = DeviceKeys.Hash(key),
            Status = status,
            RegisteredUtc = now,
            LastSeenUtc = now
        };
        _db.Devices.Add(device);
        await SaveAsync(async, ct);
        return new DeviceRegistrationResponse(device.Id, key, status);
    }

    private static string Truncate(string? value, int max)
    {
        var v = value?.Trim() ?? string.Empty;
        return v.Length <= max ? v : v[..max];
    }

    public string? Heartbeat(string deviceKey, DeviceHeartbeatRequest request)
    {
        var hash = DeviceKeys.Hash(deviceKey);
        var device = _db.Devices.FirstOrDefault(d => d.DeviceKey == hash);
        if (device == null || device.Status == DeviceStatuses.Revoked) return null;

        // A heartbeat only refreshes "last seen" (at most every 5 s). A metrics sample row is kept at
        // most once per Retention:HeartbeatSampleMinutes per PC (one row per second filled the disk).
        var now = DateTimeOffset.UtcNow;
        var changed = false;
        // The start of Windows (now - uptime): a restart, shutdown or log off sent before it never runs (Devices/StaleCommands)
        _runtime?.SetUptime(device.Id, now, request.Uptime);
        if (device.LastSeenUtc is not { } seen || now - seen >= LastSeenResolution || device.LastIp != request.Ip)
        {
            device.LastSeenUtc = now;
            device.LastIp = request.Ip;
            changed = true;
        }
        // The MAC address for Wake-on-LAN; an invalid value is ignored (the last valid one stays)
        if (MacAddresses.Normalize(request.Mac) is { } mac && device.MacAddress != mac)
        {
            device.MacAddress = mac;
            changed = true;
        }
        if (_runtime == null || _runtime.TakeHeartbeatSample(device.Id, now, _retention.HeartbeatSampleInterval))
        {
            _db.Heartbeats.Add(new HeartbeatEntity
            {
                Id = Guid.NewGuid(),
                DeviceId = device.Id,
                CreatedUtc = now,
                CpuPercent = request.CpuPercent,
                MemPercent = request.MemPercent,
                ActiveUser = request.ActiveUser,
                Ip = request.Ip
            });
            changed = true;
        }
        if (changed) _db.SaveChanges();
        return device.Status;
    }

    /// <summary>
    /// The heartbeat of the agent endpoint: the same rules as <see cref="Heartbeat"/>, for the PC that the key check found.
    /// The last-seen time, IP and MAC address of the PC come from memory while nothing else changed them
    /// (Devices/AgentHotPath), so a heartbeat reads nothing and writes only a change (the UPDATE of LastSeenUtc every 5 s).
    /// </summary>
    public async Task<string?> HeartbeatAsync(string deviceKey, Guid deviceId, string status, DeviceHeartbeatRequest request, CancellationToken ct = default)
    {
        if (status == DeviceStatuses.Revoked) return null;
        var now = DateTimeOffset.UtcNow;
        _runtime?.SetUptime(deviceId, now, request.Uptime);
        var seen = _hot?.LastSeen(deviceId);
        if (seen == null)
        {
            var generation = _hot?.SeenGeneration ?? 0;
            var row = await _db.Devices.AsNoTracking().Where(d => d.Id == deviceId)
                .Select(d => new { d.LastSeenUtc, d.LastIp, d.MacAddress, d.Status }).FirstOrDefaultAsync(ct);
            if (row == null || row.Status == DeviceStatuses.Revoked) return null;
            seen = new Cms.Server.Devices.AgentHotPath.Seen(row.LastSeenUtc, row.LastIp, row.MacAddress, generation);
        }

        var touch = seen.LastSeenUtc is not { } last || now - last >= LastSeenResolution || seen.LastIp != request.Ip;
        var mac = MacAddresses.Normalize(request.Mac) is { } normalized && seen.MacAddress != normalized ? normalized : null;
        var sample = _runtime == null || _runtime.TakeHeartbeatSample(deviceId, now, _retention.HeartbeatSampleInterval);
        if (!touch && mac == null && !sample) return status;

        if (touch || mac != null)
        {
            // Only the changed columns: UPDATE "Devices" SET ... WHERE "Id" = @id (no read of the row)
            var device = _db.Devices.Local.FirstOrDefault(d => d.Id == deviceId);
            if (device == null)
            {
                device = new DeviceEntity { Id = deviceId, Hostname = string.Empty, DeviceKey = string.Empty, Status = status };
                _db.Devices.Attach(device);
            }
            var entry = _db.Entry(device);
            if (touch)
            {
                device.LastSeenUtc = now;
                device.LastIp = request.Ip;
                entry.Property(d => d.LastSeenUtc).IsModified = true;
                entry.Property(d => d.LastIp).IsModified = true;
            }
            if (mac != null)
            {
                device.MacAddress = mac;
                entry.Property(d => d.MacAddress).IsModified = true;
            }
        }
        if (sample)
        {
            _db.Heartbeats.Add(new HeartbeatEntity
            {
                Id = Guid.NewGuid(),
                DeviceId = deviceId,
                CreatedUtc = now,
                CpuPercent = request.CpuPercent,
                MemPercent = request.MemPercent,
                ActiveUser = request.ActiveUser,
                Ip = request.Ip
            });
        }
        try
        {
            await _db.SaveChangesAsync(ct);
        }
        catch (DbUpdateConcurrencyException)
        {
            return null; // the PC was deleted meanwhile: the agent registers again
        }
        _hot?.RememberSeen(deviceId, new Cms.Server.Devices.AgentHotPath.Seen(
            touch ? now : seen.LastSeenUtc, touch ? request.Ip : seen.LastIp, mac ?? seen.MacAddress, seen.Gen));
        return status;
    }

    public IEnumerable<DeviceView> List()
    {
        var now = DateTimeOffset.UtcNow;
        return _db.Devices.AsNoTracking().AsEnumerable().Select(d =>
        {
            var status = (d.LastSeenUtc.HasValue && (now - d.LastSeenUtc.Value) < TimeSpan.FromSeconds(20)) ? "online" : "offline";
            return new DeviceView(d.Id, d.Hostname, d.OsVersion, d.AgentVersion, d.LastSeenUtc, d.LastIp, status);
        });
    }

    public CommandView? EnqueueCommand(Guid deviceId, EnqueueCommandRequest request)
    {
        if (!_db.Devices.Any(d => d.Id == deviceId)) return null;

        var entity = new CommandEntity
        {
            Id = Guid.NewGuid(),
            DeviceId = deviceId,
            CreatedUtc = DateTimeOffset.UtcNow,
            Type = request.Type,
            PayloadJson = request.Payload != null ? JsonSerializer.Serialize(request.Payload) : null,
            Status = "pending"
        };
        _db.Commands.Add(entity);
        _db.SaveChanges();

        object? payload = null;
        if (entity.PayloadJson != null)
        {
            try { payload = JsonSerializer.Deserialize<object>(entity.PayloadJson); }
            catch { payload = entity.PayloadJson; }
        }
        return new CommandView(entity.Id, entity.Type, payload);
    }

    public IEnumerable<CommandView> PollCommands(Guid deviceId, int max) => PollCore(deviceId, max, false, default).GetAwaiter().GetResult();

    /// <summary>
    /// The command poll of the agent (every second per PC). A PC whose queue has no pending or delivered command gets []
    /// from memory (Devices/AgentHotPath); a new command, or any change of the queue, sends the next poll to the database.
    /// </summary>
    public async Task<IReadOnlyList<CommandView>> PollCommandsAsync(Guid deviceId, int max, CancellationToken ct = default)
    {
        if (_hot != null && _hot.NoCommands(deviceId)) return Array.Empty<CommandView>();
        return await PollCore(deviceId, max, true, ct);
    }

    private async Task<IReadOnlyList<CommandView>> PollCore(Guid deviceId, int max, bool async, CancellationToken ct)
    {
        var stamp = _hot?.CommandStamp(deviceId);
        var now = DateTimeOffset.UtcNow;
        var retryBefore = now.AddSeconds(-30);
        var expireBefore = now - _retention.CommandExpireAfter;
        var queued = _db.Commands
            .Where(c => c.DeviceId == deviceId &&
                        (c.Status == "pending" || c.Status == "delivered"));
        var all = async ? await queued.ToListAsync(ct) : queued.ToList();

        // Too old to run (for example an "unlock" queued while the PC was off)
        foreach (var stale in all.Where(c => c.CreatedUtc < expireBefore))
        {
            stale.Status = "expired";
            stale.Result = "Not delivered in time";
        }
        var candidates = all.Where(c => c.Status != "expired").ToList();
        var changed = candidates.Count != all.Count;

        // Supersede asks for the active session only when the newest lock or unlock is an unlock: read it before, only then
        Func<bool> hasActiveSession = () => _db.Sessions.Any(s => s.DeviceId == deviceId && s.Status == "active");
        if (async)
        {
            var active = candidates.Any(c => string.Equals(c.Type, CommandTypes.Unlock, StringComparison.OrdinalIgnoreCase)) &&
                         await _db.Sessions.AnyAsync(s => s.DeviceId == deviceId && s.Status == "active", ct);
            hasActiveSession = () => active;
        }

        // An old restart, shutdown or log off never runs; nor an old unlock of a session that ended or moved away (Devices/StaleCommands)
        changed |= Cms.Server.Devices.StaleCommands.DropOldPower(candidates, now, _retention.PowerCommandExpireAfter, _runtime?.BootedUtc(deviceId)) > 0;
        changed |= Cms.Server.Devices.StaleCommands.Supersede(candidates, hasActiveSession) > 0;
        candidates = candidates.Where(c => c.Status != "expired" && c.Status != Cms.Server.Devices.StaleCommands.Superseded).ToList();

        var pending = Cms.Server.Devices.StaleCommands.InOrder(candidates
                .Where(c => c.Status == "pending" || c.CreatedUtc <= retryBefore))
            .Take(Math.Max(1, max))
            .ToList();

        foreach (var cmd in pending)
        {
            cmd.Status = "delivered";
        }
        if (pending.Count > 0 || changed) await SaveAsync(async, ct);

        // Nothing left to deliver now or later: the next polls answer from memory until the queue of this PC changes
        if (stamp is { } taken && all.All(c => c.Status != "pending" && c.Status != "delivered"))
            _hot!.MarkNoCommands(deviceId, taken);

        return pending.Select(cmd =>
        {
            object? payload = null;
            if (cmd.PayloadJson != null)
            {
                try { payload = JsonSerializer.Deserialize<object>(cmd.PayloadJson); }
                catch { payload = cmd.PayloadJson; }
            }
            return new CommandView(cmd.Id, cmd.Type, payload);
        }).ToList();
    }

    public bool AckCommand(Guid deviceId, Guid commandId, AckCommandRequest request) =>
        AckCore(deviceId, commandId, request, false, default).GetAwaiter().GetResult();

    public Task<bool> AckCommandAsync(Guid deviceId, Guid commandId, AckCommandRequest request, CancellationToken ct = default) =>
        AckCore(deviceId, commandId, request, true, ct);

    private async Task<bool> AckCore(Guid deviceId, Guid commandId, AckCommandRequest request, bool async, CancellationToken ct)
    {
        var query = _db.Commands.Where(c => c.Id == commandId && c.DeviceId == deviceId);
        var cmd = async ? await query.FirstOrDefaultAsync(ct) : query.FirstOrDefault();
        if (cmd == null) return false;
        // A process list (window titles of the player) is never stored: it goes in memory to the waiting request of the admin UI
        var processList = string.Equals(cmd.Type, CommandTypes.Processes, StringComparison.OrdinalIgnoreCase);
        cmd.Status = request.Status;
        cmd.Result = processList ? null : request.Result;
        await SaveAsync(async, ct);
        if (processList || string.Equals(cmd.Type, CommandTypes.Kill, StringComparison.OrdinalIgnoreCase))
            _waits?.Complete(cmd.Id, request);

        // Remember the lock state the agent confirmed, so the admin UI can show it
        if (_runtime != null && string.Equals(request.Status, "done", StringComparison.OrdinalIgnoreCase))
        {
            if (string.Equals(cmd.Type, CommandTypes.Lock, StringComparison.OrdinalIgnoreCase))
                _runtime.SetLocked(deviceId, true);
            else if (string.Equals(cmd.Type, CommandTypes.Unlock, StringComparison.OrdinalIgnoreCase))
                _runtime.SetLocked(deviceId, false);
        }
        return true;
    }
}
