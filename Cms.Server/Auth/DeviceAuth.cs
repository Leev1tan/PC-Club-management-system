using System.Security.Claims;
using System.Security.Cryptography;
using System.Text;
using System.Text.Encodings.Web;
using Cms.Server.Data;
using Microsoft.AspNetCore.Authentication;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Options;

namespace Cms.Server.Auth;

public static class DeviceStatuses
{
    /// <summary>Registered without an enrollment token; waits for staff approval. No commands.</summary>
    public const string Pending = "pending";
    public const string Approved = "approved";
    /// <summary>Removed by staff. The key no longer works; the history stays.</summary>
    public const string Revoked = "revoked";
}

/// <summary>
/// Per-device keys. The server stores only "sha256:" + SHA-256 of the key, so a copy of the
/// database does not allow anyone to act as a PC. Keys are 256-bit random values, so an unsalted
/// hash is enough.
/// </summary>
public static class DeviceKeys
{
    public const string HashPrefix = "sha256:";

    public static string Generate() =>
        Convert.ToBase64String(RandomNumberGenerator.GetBytes(32)).TrimEnd('=').Replace('+', '-').Replace('/', '_');

    public static string Hash(string key) =>
        HashPrefix + Convert.ToBase64String(SHA256.HashData(Encoding.UTF8.GetBytes(key)));

    public static bool IsHashed(string stored) => stored.StartsWith(HashPrefix, StringComparison.Ordinal);

    /// <summary>Databases of earlier versions stored the plain key; replace it with the hash once.</summary>
    public static async Task<int> HashLegacyKeysAsync(CmsDbContext db, CancellationToken ct = default)
    {
        var legacy = await db.Devices.Where(d => !d.DeviceKey.StartsWith(HashPrefix)).ToListAsync(ct);
        foreach (var device in legacy)
            device.DeviceKey = Hash(device.DeviceKey);
        if (legacy.Count > 0) await db.SaveChangesAsync(ct);
        return legacy.Count;
    }
}

/// <summary>
/// How new PCs join the club.
///   CMS_ENROLLMENT_TOKEN or Devices:EnrollmentToken - secret given to the agent installer
///                         (ClubClientSetup.exe -EnrollmentToken ...). A PC with this token is approved at once.
///   Devices:AllowPendingRegistration (default true)  - a PC without the token is added as "pending" and
///                         does nothing until staff approve it in the admin UI (Devices).
///   Devices:MaxPendingDevices (default 50)           - limit for the approval queue.
///   Devices:EnrollProofPerMinute (default 10)        - proofs of the token (POST /api/devices/enroll-proof) per client IP
///                         and minute.
///   Devices:EnrollProofHosts (default none)          - host names or IP addresses (comma-separated, no port) that get the
///                         proof from any connection: the address of a reverse proxy, of Docker, of a router port forward, or a
///                         DNS name that staff type. The host of Discovery:ServerUrl is in the list too.
/// </summary>
public sealed class DeviceEnrollmentOptions
{
    private readonly Lazy<byte[]?> _proofKey;

    public DeviceEnrollmentOptions() =>
        _proofKey = new Lazy<byte[]?>(() => TokenConfigured ? Cms.Shared.Enrollment.EnrollProof.DeriveKey(EnrollmentToken!) : null);

    public string? EnrollmentToken { get; init; }
    public bool AllowPendingRegistration { get; init; } = true;
    public int MaxPendingDevices { get; init; } = 50;

    public bool TokenConfigured => !string.IsNullOrEmpty(EnrollmentToken);

    /// <summary>Hosts that get the proof from any connection (Devices:EnrollProofHosts, the host of Discovery:ServerUrl): lower case, no brackets.</summary>
    public IReadOnlySet<string> ProofHosts { get; init; } = new HashSet<string>();

    /// <summary>The key K is computed at startup (200000 PBKDF2 iterations), not in the first request.</summary>
    public static DeviceEnrollmentOptions FromConfiguration(IConfiguration config)
    {
        var hosts = (config["Devices:EnrollProofHosts"] ?? "").Split(',', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries).ToList();
        if (Uri.TryCreate(config["Discovery:ServerUrl"], UriKind.Absolute, out var discovery)) hosts.Add(discovery.Host);
        var options = new DeviceEnrollmentOptions
        {
            EnrollmentToken = (config["CMS_ENROLLMENT_TOKEN"] ?? config["Devices:EnrollmentToken"])?.Trim() is { Length: > 0 } t ? t : null,
            AllowPendingRegistration = config.GetValue("Devices:AllowPendingRegistration", true),
            MaxPendingDevices = Math.Max(0, config.GetValue("Devices:MaxPendingDevices", 50)),
            ProofHosts = hosts.Select(ProofHostKey).Where(h => h.Length > 0).ToHashSet(),
        };
        _ = options._proofKey.Value;
        return options;
    }

    /// <summary>
    /// True when this server may prove the token for the Host header of a request: a listed host (ProofHosts), the IP address
    /// that the connection reached (<paramref name="local"/>), or localhost on a loopback connection. A PC that relays the
    /// request of the setup to this server keeps the Host of its own address, so it gets no proof (the caller answers 404,
    /// and the setup asks staff like for an older server). A relay that changes the Host to this server gets a proof for
    /// the wrong address: the setup refuses it.
    /// </summary>
    public bool ProofHostAllowed(string? host, System.Net.IPAddress? local)
    {
        var key = ProofHostKey(host);
        if (key.Length == 0) return false;
        if (ProofHosts.Contains(key)) return true;
        if (local == null) return false;
        local = Plain(local);
        if (System.Net.IPAddress.TryParse(key, out var address)) return Plain(address).Equals(local);
        return key == "localhost" && System.Net.IPAddress.IsLoopback(local);
    }

    private static string ProofHostKey(string? host)
    {
        var key = (host ?? "").Trim().Trim('[', ']').ToLowerInvariant();
        return System.Net.IPAddress.TryParse(key, out var address) ? Plain(address).ToString() : key;
    }

    /// <summary>IPv4 as IPv4 (not ::ffff:a.b.c.d), IPv6 without the scope (the Host header has none).</summary>
    private static System.Net.IPAddress Plain(System.Net.IPAddress address) =>
        address.IsIPv4MappedToIPv6 ? address.MapToIPv4() : new System.Net.IPAddress(address.GetAddressBytes());

    /// <summary>
    /// The proof that this server knows the enrollment token (Cms.Shared.Enrollment.EnrollProof), for a nonce in standard
    /// base64 and the "host:port" that the client used. Null when no token is configured. The key itself never leaves this class.
    /// </summary>
    public string? ComputeProof(string nonce, string authority) =>
        _proofKey.Value is { } key ? Cms.Shared.Enrollment.EnrollProof.Compute(key, nonce, authority) : null;

    public bool TokenMatches(string? candidate)
    {
        if (!TokenConfigured || string.IsNullOrEmpty(candidate)) return false;
        // Compare fixed-length digests in constant time
        var expected = SHA256.HashData(Encoding.UTF8.GetBytes(EnrollmentToken!));
        var actual = SHA256.HashData(Encoding.UTF8.GetBytes(candidate.Trim()));
        return CryptographicOperations.FixedTimeEquals(expected, actual);
    }
}

/// <summary>
/// Authentication of agent calls by the X-Device-Key header. Staff cookies are never accepted
/// on device endpoints, and device keys are never accepted on staff endpoints.
/// </summary>
public sealed class DeviceKeyAuthenticationHandler : AuthenticationHandler<AuthenticationSchemeOptions>
{
    public const string SchemeName = "DeviceKey";
    public const string HeaderName = "X-Device-Key";
    public const string DeviceIdClaim = "ccms:device_id";
    public const string StatusClaim = "ccms:device_status";

    public DeviceKeyAuthenticationHandler(IOptionsMonitor<AuthenticationSchemeOptions> options, ILoggerFactory logger, UrlEncoder encoder)
        : base(options, logger, encoder) { }

    protected override async Task<AuthenticateResult> HandleAuthenticateAsync()
    {
        var key = Request.Headers[HeaderName].ToString();
        if (string.IsNullOrWhiteSpace(key)) return AuthenticateResult.NoResult();

        var hash = DeviceKeys.Hash(key);
        // The key check of every agent request: from memory while no device key or status changed (Devices/AgentHotPath)
        var hot = Context.RequestServices.GetService<Cms.Server.Devices.AgentHotPath>();
        if (hot == null || !hot.TryDevice(hash, out var id, out var status))
        {
            var generation = hot?.AuthGeneration ?? 0;
            var db = Context.RequestServices.GetRequiredService<CmsDbContext>();
            var device = await db.Devices.AsNoTracking()
                .Where(d => d.DeviceKey == hash)
                .Select(d => new { d.Id, d.Status })
                .FirstOrDefaultAsync(Context.RequestAborted);
            if (device == null || device.Status == DeviceStatuses.Revoked)
                return AuthenticateResult.Fail("Unknown device key");
            (id, status) = (device.Id, device.Status);
            hot?.RememberDevice(hash, id, status, generation);
        }

        var identity = new ClaimsIdentity(new[]
        {
            new Claim(DeviceIdClaim, id.ToString()),
            new Claim(StatusClaim, status),
        }, SchemeName);
        return AuthenticateResult.Success(new AuthenticationTicket(new ClaimsPrincipal(identity), SchemeName));
    }
}

public static class DevicePrincipal
{
    public static Guid? DeviceId(this ClaimsPrincipal user) =>
        Guid.TryParse(user.FindFirstValue(DeviceKeyAuthenticationHandler.DeviceIdClaim), out var id) ? id : null;
}
