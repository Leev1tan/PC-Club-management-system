using System.Collections.Concurrent;
using System.Data.Common;
using System.Text.RegularExpressions;
using Cms.Server.Auth;
using Cms.Server.Controllers;
using Cms.Server.Data;
using Cms.Server.Reservations;
using Cms.Shared;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Diagnostics;

namespace Cms.Server.Devices;

/// <summary>
/// The agent hot path in memory: what the command poll, the heartbeat and the device key check of every club PC read
/// again and again (2000 PCs: about 2400 requests a second), so that a steady-state request needs no database read.
///   - device key hash -> PC id and status (the key check of every agent request);
///   - "this PC has no pending or delivered command" (the command poll, every second per PC);
///   - the club settings of the heartbeat (staff PIN hash, lock screen settings, reservation settings);
///   - the sets of PCs with an active session, a confirmed reservation or an open event (the heartbeat asks the
///     database for the details only for these PCs);
///   - the last-seen time, IP and MAC address of each PC as stored (the heartbeat writes only a change).
/// Every value is exact, not a timed cache: the interceptors below see every write of this process to the tables behind
/// it (SaveChanges by entity and property, ExecuteUpdate/ExecuteDelete and raw SQL by table name) and invalidate it after
/// the write, and once more when the transaction of the write commits. A reader takes the generation before its query, so
/// a value read before a commit is never kept after it. Writes by another process are not seen: with more than one
/// server process on the same database, set Devices:HotPathCache=false (then every request reads the database).
/// </summary>
public sealed class AgentHotPath
{
    public AgentHotPath(bool enabled = true) => Enabled = enabled;

    public static AgentHotPath FromConfiguration(IConfiguration config) => new(config.GetValue("Devices:HotPathCache", true));

    public bool Enabled { get; }

    /// <summary>The interceptors to add to every CmsDbContext of the server.</summary>
    public IInterceptor[] Interceptors => _interceptors ??= new IInterceptor[]
    {
        new SaveInterceptor(this), new CommandInterceptor(this), new TransactionInterceptor(this)
    };
    private IInterceptor[]? _interceptors;

    // ===== device keys =====

    private readonly Slot<object> _auth = new();
    private readonly ConcurrentDictionary<string, (Guid Id, string Status, long Gen)> _keys = new(StringComparer.Ordinal);

    public long AuthGeneration => _auth.Gen;

    /// <summary>The PC of a key hash (not revoked), as the database had it after the last change of any device key or status.</summary>
    public bool TryDevice(string keyHash, out Guid id, out string status)
    {
        if (Enabled && _keys.TryGetValue(keyHash, out var known) && known.Gen == _auth.Gen)
        {
            (id, status) = (known.Id, known.Status);
            return true;
        }
        (id, status) = (Guid.Empty, string.Empty);
        return false;
    }

    /// <summary>Keeps a key read with the generation taken before the query (unknown and revoked keys are never kept).</summary>
    public void RememberDevice(string keyHash, Guid id, string status, long generation)
    {
        if (Enabled && status != DeviceStatuses.Revoked) _keys[keyHash] = (id, status, generation);
    }

    // ===== command queue =====

    private long _commandEpoch;
    private readonly ConcurrentDictionary<Guid, long> _commandVersion = new();
    private readonly ConcurrentDictionary<Guid, (long Epoch, long Version)> _noCommands = new();

    /// <summary>Take before the query of the queue; pass to <see cref="MarkNoCommands"/> when the queue was empty.</summary>
    public (long Epoch, long Version) CommandStamp(Guid deviceId) =>
        (Interlocked.Read(ref _commandEpoch), _commandVersion.TryGetValue(deviceId, out var v) ? v : 0);

    /// <summary>True when the PC has no pending or delivered command: a poll answers [] without the database.</summary>
    public bool NoCommands(Guid deviceId) =>
        Enabled && _noCommands.TryGetValue(deviceId, out var mark) && mark == CommandStamp(deviceId);

    public void MarkNoCommands(Guid deviceId, (long Epoch, long Version) stamp)
    {
        if (Enabled) _noCommands[deviceId] = stamp;
    }

    // ===== heartbeat: club settings and the PCs with details =====

    /// <summary>The club-wide part of a heartbeat answer (only settings of the ClubSettings and ClubLogos tables).</summary>
    public sealed record HeartbeatClub(string? StaffPinHash, ClientSettings Client, ReservationSettings Reservations);

    private readonly Slot<HeartbeatClub> _club = new();
    private readonly Slot<HashSet<Guid>> _sessionPcs = new();
    private readonly Slot<HashSet<Guid>> _reservationPcs = new();
    private readonly Slot<HashSet<Guid>> _eventPcs = new();

    public Task<HeartbeatClub> ClubAsync(CmsDbContext db, CancellationToken ct = default) =>
        _club.GetAsync(Enabled, async () => new HeartbeatClub(
            await KioskSettings.GetStaffPinHashAsync(db),
            await ClubLanguage.ClientSettingsAsync(db, ct),
            await ReservationSettings.LoadAsync(db, ct)));

    /// <summary>The PCs with an active session (PlayerSessions.InfoAsync finds nothing for the others).</summary>
    public Task<HashSet<Guid>> SessionPcsAsync(CmsDbContext db, CancellationToken ct = default) =>
        _sessionPcs.GetAsync(Enabled, async () => (await db.Sessions.AsNoTracking().Where(s => s.Status == "active")
            .Select(s => s.DeviceId).ToListAsync(ct)).ToHashSet());

    /// <summary>The PCs of a confirmed reservation, own or assigned (ReservationHolds.ActiveAsync finds nothing for the others).</summary>
    public Task<HashSet<Guid>> ReservationPcsAsync(CmsDbContext db, CancellationToken ct = default) =>
        _reservationPcs.GetAsync(Enabled, async () =>
        {
            var rows = await db.Reservations.AsNoTracking().Where(r => r.Status == ReservationStatuses.Confirmed)
                .Select(r => new { r.DeviceId, r.AssignedDeviceId }).ToListAsync(ct);
            var set = new HashSet<Guid>();
            foreach (var r in rows)
            {
                if (r.DeviceId is { } own) set.Add(own);
                if (r.AssignedDeviceId is { } assigned) set.Add(assigned);
            }
            return set;
        });

    /// <summary>The PCs of a scheduled or running event (EventHolds.ActiveAsync finds nothing for the others).</summary>
    public Task<HashSet<Guid>> EventPcsAsync(CmsDbContext db, CancellationToken ct = default) =>
        _eventPcs.GetAsync(Enabled, async () => (await (
                from d in db.EventDevices.AsNoTracking()
                join e in db.Events.AsNoTracking() on d.EventId equals e.Id
                where e.Status == EventStatuses.Scheduled || e.Status == EventStatuses.Running
                select d.DeviceId).ToListAsync(ct)).ToHashSet());

    // ===== last seen =====

    /// <summary>What the Devices row of a PC holds for the heartbeat: last seen, IP and MAC address.</summary>
    public sealed record Seen(DateTimeOffset? LastSeenUtc, string? LastIp, string? MacAddress, long Gen);

    private long _seenEpoch;
    private readonly ConcurrentDictionary<Guid, Seen> _seen = new();

    public long SeenGeneration => Interlocked.Read(ref _seenEpoch);

    public Seen? LastSeen(Guid deviceId) =>
        Enabled && _seen.TryGetValue(deviceId, out var seen) && seen.Gen == SeenGeneration ? seen : null;

    public void RememberSeen(Guid deviceId, Seen seen)
    {
        if (Enabled) _seen[deviceId] = seen;
    }

    // ===== invalidation =====

    [Flags]
    internal enum Parts
    {
        None = 0, Auth = 1, Club = 2, EventPcs = 4, ReservationPcs = 8, SessionPcs = 16, AllSeen = 32, AllCommands = 64
    }

    /// <summary>What one write changed.</summary>
    internal sealed class Changes
    {
        public Parts Parts;
        public HashSet<Guid>? CommandPcs;
        public HashSet<Guid>? SeenPcs;

        public bool IsEmpty => Parts == Parts.None && CommandPcs == null && SeenPcs == null;

        public void Add(Changes other)
        {
            Parts |= other.Parts;
            if (other.CommandPcs != null) (CommandPcs ??= new()).UnionWith(other.CommandPcs);
            if (other.SeenPcs != null) (SeenPcs ??= new()).UnionWith(other.SeenPcs);
        }
    }

    internal void Publish(Changes changes)
    {
        var p = changes.Parts;
        if (p.HasFlag(Parts.Auth)) { _auth.Bump(); _keys.Clear(); }
        if (p.HasFlag(Parts.Club)) _club.Bump();
        if (p.HasFlag(Parts.EventPcs)) _eventPcs.Bump();
        if (p.HasFlag(Parts.ReservationPcs)) _reservationPcs.Bump();
        if (p.HasFlag(Parts.SessionPcs)) _sessionPcs.Bump();
        if (p.HasFlag(Parts.AllSeen)) { Interlocked.Increment(ref _seenEpoch); _seen.Clear(); }
        if (p.HasFlag(Parts.AllCommands)) { Interlocked.Increment(ref _commandEpoch); _noCommands.Clear(); }
        if (changes.CommandPcs != null)
            foreach (var pc in changes.CommandPcs) _commandVersion.AddOrUpdate(pc, 1, (_, v) => v + 1);
        if (changes.SeenPcs != null)
            foreach (var pc in changes.SeenPcs) _seen.TryRemove(pc, out _);
    }

    /// <summary>Publishes now and, inside a transaction, once more when it commits (a reader may have seen the old rows).</summary>
    private void Written(DbContext? context, Changes? changes)
    {
        if (changes == null || changes.IsEmpty) return;
        Publish(changes);
        if (context is CmsDbContext db && db.Database.CurrentTransaction != null)
            (db.HotPathAtCommit ??= new()).Add(changes);
    }

    /// <summary>The changes of the tracked entities of a SaveChanges (by entity and property).</summary>
    internal static Changes Collect(DbContext context)
    {
        var changes = new Changes();
        foreach (var entry in context.ChangeTracker.Entries())
        {
            if (entry.State is not (EntityState.Added or EntityState.Modified or EntityState.Deleted)) continue;
            var whole = entry.State != EntityState.Modified;
            bool Changed(string property) => whole || entry.Property(property).IsModified;
            switch (entry.Entity)
            {
                case DeviceEntity device:
                    if (Changed(nameof(DeviceEntity.DeviceKey)) || Changed(nameof(DeviceEntity.Status))) changes.Parts |= Parts.Auth;
                    if (Changed(nameof(DeviceEntity.LastSeenUtc)) || Changed(nameof(DeviceEntity.LastIp)) || Changed(nameof(DeviceEntity.MacAddress)))
                        (changes.SeenPcs ??= new()).Add(device.Id);
                    break;
                case CommandEntity command:
                    if (Changed(nameof(CommandEntity.Status)) || Changed(nameof(CommandEntity.DeviceId)))
                    {
                        (changes.CommandPcs ??= new()).Add(command.DeviceId);
                        if (entry.Property(nameof(CommandEntity.DeviceId)).OriginalValue is Guid before) changes.CommandPcs.Add(before);
                    }
                    break;
                case ClubSettingEntity or ClubLogoEntity:
                    changes.Parts |= Parts.Club;
                    break;
                case EventDeviceEntity or EventEntity:
                    changes.Parts |= Parts.EventPcs;
                    break;
                case ReservationEntity:
                    changes.Parts |= Parts.ReservationPcs;
                    break;
                case SessionEntity:
                    if (Changed(nameof(SessionEntity.Status)) || Changed(nameof(SessionEntity.DeviceId))) changes.Parts |= Parts.SessionPcs;
                    break;
            }
        }
        return changes;
    }

    private static readonly Regex WriteSql = new(@"\b(INSERT|UPDATE|DELETE|TRUNCATE|ALTER|DROP|CREATE|MERGE|REPLACE)\b",
        RegexOptions.IgnoreCase | RegexOptions.CultureInvariant | RegexOptions.Compiled);

    /// <summary>The changes of SQL that is not a SaveChanges (ExecuteUpdate, ExecuteDelete, raw SQL, migrations): by table name.</summary>
    internal static Changes? FromSql(string sql)
    {
        if (string.IsNullOrEmpty(sql) || !WriteSql.IsMatch(sql)) return null;
        var changes = new Changes();
        if (sql.Contains("\"Devices\"", StringComparison.Ordinal)) changes.Parts |= Parts.Auth | Parts.AllSeen;
        if (sql.Contains("\"Commands\"", StringComparison.Ordinal)) changes.Parts |= Parts.AllCommands;
        if (sql.Contains("\"ClubSettings\"", StringComparison.Ordinal) || sql.Contains("\"ClubLogos\"", StringComparison.Ordinal)) changes.Parts |= Parts.Club;
        if (sql.Contains("\"EventDevices\"", StringComparison.Ordinal) || sql.Contains("\"Events\"", StringComparison.Ordinal)) changes.Parts |= Parts.EventPcs;
        if (sql.Contains("\"Reservations\"", StringComparison.Ordinal)) changes.Parts |= Parts.ReservationPcs;
        if (sql.Contains("\"Sessions\"", StringComparison.Ordinal)) changes.Parts |= Parts.SessionPcs;
        return changes;
    }

    /// <summary>A value with the generation of its source; a bump makes it stale.</summary>
    private sealed class Slot<T> where T : class
    {
        private sealed record Snapshot(long Gen, T Value);
        private long _gen;
        private Snapshot? _value;

        public long Gen => Interlocked.Read(ref _gen);

        public void Bump()
        {
            Interlocked.Increment(ref _gen);
            Volatile.Write(ref _value, null);
        }

        public async Task<T> GetAsync(bool enabled, Func<Task<T>> load)
        {
            if (!enabled) return await load();
            var gen = Gen;
            if (Volatile.Read(ref _value) is { } known && known.Gen == gen) return known.Value;
            var value = await load();
            Volatile.Write(ref _value, new Snapshot(gen, value));
            return value;
        }
    }

    private sealed class SaveInterceptor(AgentHotPath hot) : SaveChangesInterceptor
    {
        public override InterceptionResult<int> SavingChanges(DbContextEventData eventData, InterceptionResult<int> result)
        {
            Saving(eventData.Context);
            return result;
        }

        public override ValueTask<InterceptionResult<int>> SavingChangesAsync(DbContextEventData eventData, InterceptionResult<int> result,
            CancellationToken cancellationToken = default)
        {
            Saving(eventData.Context);
            return ValueTask.FromResult(result);
        }

        public override int SavedChanges(SaveChangesCompletedEventData eventData, int result)
        {
            Saved(eventData.Context);
            return result;
        }

        public override ValueTask<int> SavedChangesAsync(SaveChangesCompletedEventData eventData, int result, CancellationToken cancellationToken = default)
        {
            Saved(eventData.Context);
            return ValueTask.FromResult(result);
        }

        // A failed save may have written a part inside a transaction: invalidate anyway (a bump is never wrong)
        public override void SaveChangesFailed(DbContextErrorEventData eventData) => Saved(eventData.Context);

        public override Task SaveChangesFailedAsync(DbContextErrorEventData eventData, CancellationToken cancellationToken = default)
        {
            Saved(eventData.Context);
            return Task.CompletedTask;
        }

        private static void Saving(DbContext? context)
        {
            if (context is CmsDbContext db) db.HotPathSaving = Collect(db);
        }

        private void Saved(DbContext? context)
        {
            if (context is not CmsDbContext db) return;
            var changes = db.HotPathSaving;
            db.HotPathSaving = null;
            hot.Written(db, changes);
        }
    }

    private sealed class CommandInterceptor(AgentHotPath hot) : DbCommandInterceptor
    {
        private void Executed(DbCommand command, CommandExecutedEventData eventData)
        {
            // SaveChanges: by entity (SaveInterceptor); LINQ queries only read
            if (eventData.CommandSource is CommandSource.SaveChanges or CommandSource.LinqQuery) return;
            hot.Written(eventData.Context, FromSql(command.CommandText));
        }

        public override int NonQueryExecuted(DbCommand command, CommandExecutedEventData eventData, int result)
        {
            Executed(command, eventData);
            return result;
        }

        public override ValueTask<int> NonQueryExecutedAsync(DbCommand command, CommandExecutedEventData eventData, int result,
            CancellationToken cancellationToken = default)
        {
            Executed(command, eventData);
            return ValueTask.FromResult(result);
        }

        public override DbDataReader ReaderExecuted(DbCommand command, CommandExecutedEventData eventData, DbDataReader result)
        {
            Executed(command, eventData);
            return result;
        }

        public override ValueTask<DbDataReader> ReaderExecutedAsync(DbCommand command, CommandExecutedEventData eventData, DbDataReader result,
            CancellationToken cancellationToken = default)
        {
            Executed(command, eventData);
            return ValueTask.FromResult(result);
        }

        public override object? ScalarExecuted(DbCommand command, CommandExecutedEventData eventData, object? result)
        {
            Executed(command, eventData);
            return result;
        }

        public override ValueTask<object?> ScalarExecutedAsync(DbCommand command, CommandExecutedEventData eventData, object? result,
            CancellationToken cancellationToken = default)
        {
            Executed(command, eventData);
            return ValueTask.FromResult(result);
        }
    }

    private sealed class TransactionInterceptor(AgentHotPath hot) : DbTransactionInterceptor
    {
        private void Committed(DbContext? context)
        {
            if (context is not CmsDbContext db || db.HotPathAtCommit is not { } changes) return;
            db.HotPathAtCommit = null;
            hot.Publish(changes);
        }

        private static void Ended(DbContext? context)
        {
            if (context is CmsDbContext db) db.HotPathAtCommit = null;
        }

        public override void TransactionCommitted(DbTransaction transaction, TransactionEndEventData eventData) => Committed(eventData.Context);

        public override Task TransactionCommittedAsync(DbTransaction transaction, TransactionEndEventData eventData, CancellationToken cancellationToken = default)
        {
            Committed(eventData.Context);
            return Task.CompletedTask;
        }

        public override void TransactionRolledBack(DbTransaction transaction, TransactionEndEventData eventData) => Ended(eventData.Context);

        public override Task TransactionRolledBackAsync(DbTransaction transaction, TransactionEndEventData eventData, CancellationToken cancellationToken = default)
        {
            Ended(eventData.Context);
            return Task.CompletedTask;
        }
    }
}
