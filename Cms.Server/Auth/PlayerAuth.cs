using System.Security.Claims;
using System.Security.Cryptography;
using System.Text;
using Cms.Server.Data;
using Microsoft.AspNetCore.Authentication;
using Microsoft.AspNetCore.Authentication.Cookies;
using Microsoft.EntityFrameworkCore;

namespace Cms.Server.Auth;

/// <summary>
/// Sign-in of a player on the self-service page /player (spec area 3). It is separate from the staff login:
///  - its own cookie scheme and cookie ccms_player (HttpOnly, SameSite=Strict, Secure over HTTPS or with
///    Auth:CookieSecure=always, path /api/player, a short fixed lifetime PlayerPortal:SessionMinutes);
///  - the policy Player reads only this scheme, and the staff policies read only the staff scheme, so a staff
///    cookie is never valid for a player endpoint and a player cookie never for a staff endpoint;
///  - the player claims carry no staff stamp, so the audit log never takes a player for a staff member;
///  - the cookie holds a stamp of the PIN hash: a new PIN set by staff ends the sessions of the page at once.
/// </summary>
public static class PlayerAuth
{
    public const string Scheme = "Player";
    public const string CookieName = "ccms_player";
    public const string CookiePath = "/api/player";
    public const string Policy = "Player";
    public const string PlayerIdClaim = "ccms:player_id";
    public const string PlayerStampClaim = "ccms:player_stamp";
    /// <summary>Sign-ins of the player page per client IP (PlayerPortal:LoginsPerIpPerMinute, default 10 a minute).</summary>
    public const string LoginRateLimitPolicy = "player-login";

    /// <summary>16 hex characters of SHA-256 of the stored PIN hash (never the PIN).</summary>
    public static string Stamp(string? passwordHash) =>
        passwordHash == null ? string.Empty : Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(passwordHash)))[..16];

    public static ClaimsPrincipal CreatePrincipal(UserEntity user) => new(new ClaimsIdentity(new[]
    {
        new Claim(PlayerIdClaim, user.Id.ToString()),
        new Claim(PlayerStampClaim, Stamp(user.PasswordHash)),
    }, Scheme));

    public static Guid? PlayerId(ClaimsPrincipal? principal) =>
        Guid.TryParse(principal?.FindFirstValue(PlayerIdClaim), out var id) ? id : null;

    public static void Configure(CookieAuthenticationOptions options, bool secureAlways, TimeSpan lifetime)
    {
        options.Cookie.Name = CookieName;
        options.Cookie.HttpOnly = true;
        options.Cookie.SameSite = SameSiteMode.Strict;
        options.Cookie.SecurePolicy = secureAlways ? CookieSecurePolicy.Always : CookieSecurePolicy.SameAsRequest;
        options.Cookie.Path = CookiePath;
        options.ExpireTimeSpan = lifetime;
        options.SlidingExpiration = false;
        options.Events.OnRedirectToLogin = ctx => { ctx.Response.StatusCode = StatusCodes.Status401Unauthorized; return Task.CompletedTask; };
        options.Events.OnRedirectToAccessDenied = ctx => { ctx.Response.StatusCode = StatusCodes.Status403Forbidden; return Task.CompletedTask; };
        options.Events.OnValidatePrincipal = ValidateAsync;
    }

    /// <summary>The account must exist and keep the PIN of the sign-in, and the page must still be on.</summary>
    private static async Task ValidateAsync(CookieValidatePrincipalContext ctx)
    {
        var valid = false;
        var portal = ctx.HttpContext.RequestServices.GetRequiredService<PlayerPortalOptions>();
        if (portal.Enabled && PlayerId(ctx.Principal) is { } id)
        {
            var db = ctx.HttpContext.RequestServices.GetRequiredService<CmsDbContext>();
            var hash = await db.Users.AsNoTracking().Where(u => u.Id == id).Select(u => u.PasswordHash).FirstOrDefaultAsync();
            valid = hash != null && Stamp(hash) == ctx.Principal!.FindFirstValue(PlayerStampClaim);
        }
        if (!valid)
        {
            ctx.RejectPrincipal();
            await ctx.HttpContext.SignOutAsync(Scheme);
        }
    }
}

/// <summary>
/// The self-service page of players (/player). Off by default; DEMO_MODE turns it on.
///   PlayerPortal:Enabled              - true / false (default: the value of DEMO_MODE)
///   PlayerPortal:SessionMinutes       - lifetime of a sign-in, fixed, 5 to 240 (default 30)
///   PlayerPortal:LoginsPerIpPerMinute - sign-in attempts per client IP and minute (default 10)
/// </summary>
public sealed record PlayerPortalOptions(bool Enabled, int SessionMinutes, int LoginsPerIpPerMinute)
{
    public static PlayerPortalOptions FromConfiguration(IConfiguration config, bool demoMode) => new(
        config.GetValue("PlayerPortal:Enabled", demoMode),
        Math.Clamp(config.GetValue("PlayerPortal:SessionMinutes", 30), 5, 240),
        Math.Max(1, config.GetValue("PlayerPortal:LoginsPerIpPerMinute", 10)));
}
