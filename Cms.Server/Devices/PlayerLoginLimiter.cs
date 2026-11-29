using System.Collections.Concurrent;
using System.Security.Cryptography;
using System.Text;

namespace Cms.Server.Devices;

/// <summary>
/// Lockout of the player login on the lock screens, in memory (like the staff login throttle):
///  - per account (the user name as typed, also names that do not exist, so a locked answer does not
///    tell which names exist): 5 failures in 15 minutes lock the name for 15 minutes on every PC;
///  - per PC: 10 failures in 15 minutes lock the login of that PC for 15 minutes (one PC cannot try
///    many accounts). The club PCs share one IP behind the router, so there is no per-IP limit here.
/// A successful login clears both counters. A manager or the owner can clear a lockout in the admin UI
/// (PlayerLockoutsController); the list shows a name only when it is an account (players type their password
/// into the name field), otherwise only an opaque id (HMAC with a random key of this process), and the audit
/// log gets nothing derived from such a name.
/// </summary>
public sealed class PlayerLoginLimiter
{
    public const int AccountMaxFailures = 5;
    public const int DeviceMaxFailures = 10;
    public static readonly TimeSpan Window = TimeSpan.FromMinutes(15);
    public static readonly TimeSpan Lockout = TimeSpan.FromMinutes(15);
    /// <summary>Failed sign-ins of the player page per minute, all names and IPs together, before the page pauses.</summary>
    public const int WebMaxFailuresPerMinute = 30;
    public static readonly TimeSpan WebBusyPause = TimeSpan.FromMinutes(1);

    private sealed class Counter
    {
        public int Failures;
        public DateTimeOffset WindowStartUtc;
        public DateTimeOffset? LockedUntilUtc;
    }

    private readonly ConcurrentDictionary<string, Counter> _accounts = new();
    private readonly ConcurrentDictionary<Guid, Counter> _devices = new();
    private readonly ConcurrentDictionary<string, Counter> _web = new();
    private readonly Counter _webAll = new() { WindowStartUtc = DateTimeOffset.MinValue };

    public static string AccountKey(string? username) => (username ?? string.Empty).Trim().ToLowerInvariant();

    /// <summary>How long the login stays locked for this account or PC (the longer of both); null = not locked.</summary>
    public TimeSpan? LockedFor(Guid deviceId, string username, DateTimeOffset now)
    {
        TimeSpan? Left<TKey>(ConcurrentDictionary<TKey, Counter> map, TKey key) where TKey : notnull
        {
            if (!map.TryGetValue(key, out var c)) return null;
            lock (c) return c.LockedUntilUtc is { } until && now < until ? until - now : null;
        }
        var account = Left(_accounts, AccountKey(username));
        var device = Left(_devices, deviceId);
        return account > device || device == null ? account : device;
    }

    /// <summary>Counts a failed login. Returns which lockouts start with this failure.</summary>
    public (bool AccountLocked, bool DeviceLocked) RecordFailure(Guid deviceId, string username, DateTimeOffset now)
    {
        if (_accounts.Count > 10_000) Prune(_accounts, now);
        if (_devices.Count > 10_000) Prune(_devices, now);
        return (Count(_accounts.GetOrAdd(AccountKey(username), _ => new Counter { WindowStartUtc = now }), AccountMaxFailures, now),
                Count(_devices.GetOrAdd(deviceId, _ => new Counter { WindowStartUtc = now }), DeviceMaxFailures, now));
    }

    public void RecordSuccess(Guid deviceId, string username)
    {
        _accounts.TryRemove(AccountKey(username), out _);
        _devices.TryRemove(deviceId, out _);
    }

    // The player page (/player) is on the internet and has no PC. Its failures go to own counters per name, so
    // nobody on the internet can lock a player out of the club PCs (security review 2026-11-29). A lockout of the
    // lock screens also locks the page (that needs a person at a club PC). All failures of the page together are
    // capped per minute (WebMaxFailuresPerMinute), so many IPs cannot try one PIN on many names; the page then
    // pauses for WebBusyPause and the lock screens go on. The per-IP rate limit of the page is the first limit.

    /// <summary>How long the page sign-in of this account stays locked (page or lock-screen lockout); null = not locked.</summary>
    public TimeSpan? LockedForAccount(string username, DateTimeOffset now)
    {
        var key = AccountKey(username);
        TimeSpan? Left(ConcurrentDictionary<string, Counter> map)
        {
            if (!map.TryGetValue(key, out var c)) return null;
            lock (c) return c.LockedUntilUtc is { } until && now < until ? until - now : null;
        }
        var pc = Left(_accounts);
        var web = Left(_web);
        return pc > web || web == null ? pc : web;
    }

    /// <summary>How long the whole page pauses after too many failures from anywhere; null = not paused.</summary>
    public TimeSpan? WebBusyFor(DateTimeOffset now)
    {
        lock (_webAll) return _webAll.LockedUntilUtc is { } until && now < until ? until - now : null;
    }

    /// <summary>Counts a failed sign-in of the player page. True when the page lockout of the account starts with it.</summary>
    public bool RecordAccountFailure(string username, DateTimeOffset now)
    {
        if (_web.Count > 10_000) Prune(_web, now);
        Count(_webAll, WebMaxFailuresPerMinute, now, TimeSpan.FromMinutes(1), WebBusyPause);
        return Count(_web.GetOrAdd(AccountKey(username), _ => new Counter { WindowStartUtc = now }), AccountMaxFailures, now);
    }

    /// <summary>A correct PIN on the page proves the owner: it clears the page and the lock-screen counters of the name.</summary>
    public void RecordAccountSuccess(string username)
    {
        _web.TryRemove(AccountKey(username), out _);
        _accounts.TryRemove(AccountKey(username), out _);
    }

    private static bool Count(Counter c, int max, DateTimeOffset now) => Count(c, max, now, Window, Lockout);

    private static bool Count(Counter c, int max, DateTimeOffset now, TimeSpan window, TimeSpan lockout)
    {
        lock (c)
        {
            if (now - c.WindowStartUtc > window)
            {
                c.Failures = 0;
                c.WindowStartUtc = now;
            }
            c.Failures++;
            if (c.Failures < max) return false;
            c.LockedUntilUtc = now + lockout;
            c.Failures = 0;
            c.WindowStartUtc = now;
            return true;
        }
    }

    /// <summary>Random key of this process for <see cref="AccountId"/> (the lockouts live in memory, so the ids need not survive a restart).</summary>
    private readonly byte[] _idKey = RandomNumberGenerator.GetBytes(32);

    /// <summary>
    /// Opaque id of a typed user name for the lockout list: HMAC-SHA256 with a random key of this process, so it
    /// cannot be reversed (players type PINs into the name field) and differs between processes. Never store it.
    /// </summary>
    public string AccountId(string? username) =>
        Convert.ToHexString(HMACSHA256.HashData(_idKey, Encoding.UTF8.GetBytes(AccountKey(username))))[..24].ToLowerInvariant();

    public sealed record LockedAccount(string Id, string Name, DateTimeOffset LockedUntilUtc);
    public sealed record LockedDevice(Guid DeviceId, DateTimeOffset LockedUntilUtc);

    /// <summary>Names locked now on the lock screens or on the page (the name as typed; show it only when it is an account).</summary>
    public IReadOnlyList<LockedAccount> LockedAccounts(DateTimeOffset now) =>
        _accounts.Concat(_web).Select(kv => (kv.Key, Until: Until(kv.Value, now))).Where(x => x.Until.HasValue)
            .GroupBy(x => x.Key).Select(g => new LockedAccount(AccountId(g.Key), g.Key, g.Max(x => x.Until!.Value)))
            .OrderBy(x => x.LockedUntilUtc).ToList();

    /// <summary>PCs whose player login is locked now.</summary>
    public IReadOnlyList<LockedDevice> LockedDevices(DateTimeOffset now) =>
        _devices.Select(kv => (kv.Key, Until: Until(kv.Value, now))).Where(x => x.Until.HasValue)
            .Select(x => new LockedDevice(x.Key, x.Until!.Value)).OrderBy(x => x.LockedUntilUtc).ToList();

    /// <summary>Clears the lockout and the failures of a name (as typed or by its opaque id). Returns the name, or null when it was not locked.</summary>
    public string? ClearAccount(string? username, string? id, DateTimeOffset now)
    {
        var key = username != null ? AccountKey(username)
            : _accounts.Keys.Concat(_web.Keys).FirstOrDefault(k => string.Equals(AccountId(k), id?.Trim(), StringComparison.OrdinalIgnoreCase));
        if (key == null) return null;
        var lockedPc = _accounts.TryGetValue(key, out var c) && Until(c, now) != null;
        var lockedWeb = _web.TryGetValue(key, out var w) && Until(w, now) != null;
        if (!lockedPc && !lockedWeb) return null;
        _accounts.TryRemove(key, out _);
        _web.TryRemove(key, out _);
        return key;
    }

    /// <summary>Clears the lockout and the failures of a PC. False when it was not locked.</summary>
    public bool ClearDevice(Guid deviceId, DateTimeOffset now) =>
        _devices.TryGetValue(deviceId, out var c) && Until(c, now) != null && _devices.TryRemove(deviceId, out _);

    private static DateTimeOffset? Until(Counter c, DateTimeOffset now)
    {
        lock (c) return c.LockedUntilUtc is { } until && now < until ? until : null;
    }

    private static void Prune<TKey>(ConcurrentDictionary<TKey, Counter> map, DateTimeOffset now) where TKey : notnull
    {
        foreach (var (key, c) in map)
        {
            lock (c)
            {
                if (now - c.WindowStartUtc > Window && (c.LockedUntilUtc is not { } until || now >= until)) map.TryRemove(key, out _);
            }
        }
    }
}
