using Cms.Server.Auth;
using Cms.Server.Billing;
using Cms.Server.Data;
using Cms.Server.Demo;
using Cms.Server.Devices;
using Microsoft.AspNetCore.Authentication;
using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Mvc;
using Microsoft.AspNetCore.RateLimiting;
using Microsoft.EntityFrameworkCore;

namespace Cms.Server.Controllers;

/// <summary>
/// The self-service page of players (/player, spec area 3): a player signs in with the user name and the PIN of the
/// lock screen and reads his own account: the real balance, the bonus, the debt, the running sessions and packages,
/// the last 50 ledger rows and his reservations. Read only. Off by default (PlayerPortal:Enabled; on in the demo):
/// while off, every endpoint but the status answers 404.
/// Security: an own lockout per name (PlayerLoginLimiter: page failures never lock the club PCs; a lock-screen lockout
/// also locks the page), a per-IP rate limit and a cap of all failures per minute of the sign-in, the own cookie of
/// PlayerAuth (never valid for staff endpoints), the CSRF header for POST. The audit log gets nothing derived from a
/// name that is no account (players type PINs into the name field).
/// </summary>
[ApiController]
[Route("api/player")]
[Authorize(Policy = PlayerAuth.Policy)]
public class PlayerPortalController : ControllerBase
{
    public const int LedgerRows = 50;
    /// <summary>Audit target of a failed sign-in of the page (fixed: nothing derived from the typed name).</summary>
    public const string PortalTarget = "player_portal";

    private static readonly BillingError LoginFailed = new("login_failed", "Wrong user name or PIN / password.", StatusCodes.Status401Unauthorized);
    private static readonly BillingError LoginLocked = new("login_locked", "Too many failed logins. Try again in {0} min.", StatusCodes.Status429TooManyRequests);
    private static readonly BillingError LoginBusy = new("login_busy", "Too many failed sign-ins on this page. Try again in a minute.", StatusCodes.Status429TooManyRequests);

    private readonly CmsDbContext _db;
    private readonly PlayerLoginLimiter _limiter;
    private readonly AuditLogger _audit;
    private readonly PlayerPortalOptions _portal;
    private readonly DemoOptions _demo;
    private readonly ClubClock _clock;

    public PlayerPortalController(CmsDbContext db, PlayerLoginLimiter limiter, AuditLogger audit, PlayerPortalOptions portal, DemoOptions demo,
        ClubClock? clock = null)
    {
        _db = db;
        _limiter = limiter;
        _audit = audit;
        _portal = portal;
        _demo = demo;
        _clock = clock ?? ClubClock.System();
    }

    /// <summary>Is the page on; in the demo also the demo player account (its PIN is public).</summary>
    [HttpGet("status")]
    [AllowAnonymous]
    public async Task<ActionResult<PlayerPortalStatus>> Status()
    {
        var currency = await _db.CurrencyAsync();
        return Ok(new PlayerPortalStatus(_portal.Enabled, _demo.Enabled, _portal.SessionMinutes, currency.Code, currency.Symbol,
            _demo.Enabled && _portal.Enabled ? DemoOptions.PlayerLogin : null, _demo.Enabled && _portal.Enabled ? DemoOptions.PlayerPassword : null));
    }

    [HttpPost("login")]
    [AllowAnonymous]
    [EnableRateLimiting(PlayerAuth.LoginRateLimitPolicy)]
    public async Task<IActionResult> Login([FromBody] PlayerPortalLoginRequest req)
    {
        if (!_portal.Enabled) return NotFound();
        var username = PlayerLoginLimiter.AccountKey(req.Username);
        var now = _clock.UtcNow;
        if (username.Length is 0 or > 100) return LoginFailed.ToActionResult();
        if (_limiter.WebBusyFor(now) != null) return LoginBusy.ToActionResult();
        if (_limiter.LockedForAccount(username, now) is { } wait)
            return LoginLocked.With((int)Math.Ceiling(wait.TotalMinutes)).ToActionResult();

        var user = await _db.Users.FirstOrDefaultAsync(u => u.Username == username);
        var check = PasswordCheck.Failed;
        if (user?.PasswordHash != null)
            check = Passwords.Verify(user.PasswordHash, req.Pin);
        else
            Passwords.VerifyDummy(req.Pin); // the same time for unknown names and accounts without a PIN

        if (check == PasswordCheck.Failed)
        {
            var locked = _limiter.RecordAccountFailure(username, now);
            // A name that is no account is not written down (players type their PIN into the name field)
            var who = user != null ? $"@{user.Username}" : "an unknown user name";
            await _audit.WriteAsync(AuditActions.PlayerLoginFailed, PortalTarget, user?.Id.ToString() ?? "web",
                $"Failed sign-in on the player page for {who}", new { player = user?.Username, page = "player" });
            if (locked)
                await _audit.WriteAsync(AuditActions.PlayerLoginLocked, PortalTarget, user?.Id.ToString() ?? "web",
                    $"Player login locked for {PlayerLoginLimiter.Lockout.TotalMinutes:0} min after failures on the player page: " +
                    (user != null ? $"account @{user.Username}" : "an unknown user name"),
                    new { player = user?.Username, account = true, page = "player" });
            return LoginFailed.ToActionResult();
        }

        _limiter.RecordAccountSuccess(username);
        if (check == PasswordCheck.SuccessRehashNeeded)
        {
            user!.PasswordHash = Passwords.Hash(req.Pin!);
            await _db.SaveChangesAsync();
        }
        await HttpContext.SignInAsync(PlayerAuth.Scheme, PlayerAuth.CreatePrincipal(user!),
            new AuthenticationProperties { IsPersistent = false, AllowRefresh = false });
        await _audit.WriteAsync(AuditActions.PlayerPortalLogin, "player", user!.Id, $"@{user.Username} signed in on the player page",
            new { player = user.Username });
        return Ok(new { username = user.Username, displayName = user.DisplayName });
    }

    [HttpPost("logout")]
    [AllowAnonymous]
    public async Task<IActionResult> Logout()
    {
        await HttpContext.SignOutAsync(PlayerAuth.Scheme);
        return NoContent();
    }

    /// <summary>The own account of the signed-in player (never another one: the id comes from the cookie only).</summary>
    [HttpGet("me")]
    public async Task<ActionResult<PlayerPortalView>> Me()
    {
        if (!_portal.Enabled) return NotFound();
        if (PlayerAuth.PlayerId(User) is not { } id) return Unauthorized();
        var user = await _db.Users.AsNoTracking().FirstOrDefaultAsync(u => u.Id == id);
        if (user == null) return Unauthorized();
        var now = _clock.UtcNow;
        var currency = await _db.CurrencyAsync();
        var tier = await Loyalty.OfPlayerAsync(_db, id, now);

        var running = await _db.Sessions.AsNoTracking().Where(s => s.UserId == id && s.Status == "active").ToListAsync();
        var deviceIds = running.Select(s => s.DeviceId).ToList();
        var devices = await _db.Devices.AsNoTracking().Where(d => deviceIds.Contains(d.Id)).ToDictionaryAsync(d => d.Id, d => d.Hostname);
        var packageIds = running.Where(s => s.PackageId.HasValue).Select(s => s.PackageId!.Value).ToList();
        var packages = await _db.Packages.AsNoTracking().Where(p => packageIds.Contains(p.Id)).ToDictionaryAsync(p => p.Id, p => p.Name);
        var tariffIds = running.Where(s => s.TariffId.HasValue).Select(s => s.TariffId!.Value).ToList();
        var tariffs = await _db.Tariffs.AsNoTracking().Where(t => tariffIds.Contains(t.Id)).ToDictionaryAsync(t => t.Id, t => t.Name);
        var sessions = running.Where(s => !SessionService.IsDue(s, now)).OrderBy(s => s.StartUtc.UtcTicks).Select(s => new PortalSessionView(
            devices.GetValueOrDefault(s.DeviceId) ?? "?", s.PackageId is { } p ? packages.GetValueOrDefault(p) : null,
            s.TariffId is { } t ? tariffs.GetValueOrDefault(t) : null, s.StartUtc, s.EndUtc ?? s.BalanceEndUtc, s.IsPrepaid, s.PausedUtc.HasValue,
            s.DiscountPercent)).ToList();

        // The last rows of the own account; texts that staff typed (reasons) stay out
        var rows = await _db.Ledger.AsNoTracking().Where(l => l.UserId == id).OrderByDescending(l => l.Id).Take(LedgerRows).ToListAsync();
        var ledger = rows.Select(l => new PortalLedgerLine(l.Id, l.CreatedUtc, l.Type, l.Amount, l.BalanceDelta, l.BonusDelta, l.DebtDelta,
            l.BalanceAfter, l.BonusAfter, StaffText.Contains(l.Type) ? null : l.Description)
        {
            MessageKey = StaffText.Contains(l.Type) ? null : l.MessageKey,
            MessageArgs = StaffText.Contains(l.Type) ? null : l.MessageArgs
        }).ToList();

        var today = DateOnly.FromDateTime(_clock.ToLocal(now).DateTime).DayNumber;
        var reservations = (await _db.Reservations.AsNoTracking().Where(r => r.UserId == id && r.StartDay >= today - 30).ToListAsync())
            .OrderByDescending(r => r.StartUtc.UtcTicks).Take(20).ToList();
        var resvDevices = reservations.SelectMany(r => new[] { r.DeviceId, r.AssignedDeviceId }).Where(d => d.HasValue).Select(d => d!.Value).Distinct().ToList();
        var resvHosts = await _db.Devices.AsNoTracking().Where(d => resvDevices.Contains(d.Id)).ToDictionaryAsync(d => d.Id, d => d.Hostname);
        var zones = await _db.Zones.AsNoTracking().ToDictionaryAsync(z => z.Id, z => z.Name);
        var resv = reservations.Select(r => new PortalReservationView(r.Id, r.Status, r.StartUtc, r.EndUtc,
            (r.AssignedDeviceId ?? r.DeviceId) is { } d ? resvHosts.GetValueOrDefault(d) : null,
            r.ZoneId is { } z ? zones.GetValueOrDefault(z) : null, r.Deposit)).ToList();

        return Ok(new PlayerPortalView(user.Username, user.DisplayName, user.Balance, user.BonusPoints, user.Debt, tier?.Tier?.Name,
            currency.Code, currency.Symbol, _clock.Zone.Id, sessions, ledger, resv));
    }

    /// <summary>Ledger types whose description carries a reason that staff typed.</summary>
    private static readonly HashSet<string> StaffText = new()
    {
        LedgerTypes.Adjustment, LedgerTypes.Refund, LedgerTypes.DebtWriteOff, LedgerTypes.CashPayout, LedgerTypes.BarRefund
    };
}

public record PlayerPortalLoginRequest(string? Username, string? Pin);
public record PlayerPortalStatus(bool Enabled, bool Demo, int SessionMinutes, string Currency, string CurrencySymbol, string? DemoUsername, string? DemoPin);
public record PortalSessionView(string Pc, string? Package, string? Tariff, DateTimeOffset StartUtc, DateTimeOffset? EndUtc, bool Prepaid, bool Paused,
    decimal DiscountPercent);
public record PortalLedgerLine(long Id, DateTimeOffset CreatedUtc, string Type, decimal Amount, decimal BalanceDelta, decimal BonusDelta, decimal DebtDelta,
    decimal? BalanceAfter, decimal? BonusAfter, string? Description)
{
    /// <summary>The description as a key and arguments for the page (UA / EN); null in older rows and in rows with a staff text.</summary>
    public string? MessageKey { get; init; }
    public string? MessageArgs { get; init; }
}
public record PortalReservationView(long Id, string Status, DateTimeOffset StartUtc, DateTimeOffset EndUtc, string? Pc, string? Zone, decimal Deposit);
public record PlayerPortalView(string Username, string DisplayName, decimal Balance, decimal Bonus, decimal Debt, string? Tier, string Currency,
    string CurrencySymbol, string TimeZone, IReadOnlyList<PortalSessionView> Sessions, IReadOnlyList<PortalLedgerLine> Ledger,
    IReadOnlyList<PortalReservationView> Reservations);
