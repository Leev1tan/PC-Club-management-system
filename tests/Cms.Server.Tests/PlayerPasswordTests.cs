using System.Net;
using System.Net.Http.Json;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using Cms.Server.Auth;
using Cms.Server.Data;
using Cms.Server.Devices;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using Xunit;

namespace Cms.Server.Tests;

public sealed class PlayerPasswordTests : IClassFixture<CmsFactory>
{
    private readonly CmsFactory _factory;

    public PlayerPasswordTests(CmsFactory factory) => _factory = factory;

    /// <summary>The lock screen (Cms.Launcher) calls this without a cookie.</summary>
    private Task<HttpResponseMessage> PlayerLoginAsync(string username, string? password) =>
        _factory.NewClient(csrfHeader: false).PostAsJsonAsync("/api/users/login", new { username, password });

    private async Task<Guid> AddPlayerAsync(string username, string? storedHash)
    {
        using var scope = _factory.Services.CreateScope();
        var db = scope.ServiceProvider.GetRequiredService<CmsDbContext>();
        var user = new UserEntity { Id = Guid.NewGuid(), Username = username, DisplayName = username, PasswordHash = storedHash };
        db.Users.Add(user);
        await db.SaveChangesAsync();
        return user.Id;
    }

    private async Task<string?> StoredHashAsync(Guid id)
    {
        using var scope = _factory.Services.CreateScope();
        var db = scope.ServiceProvider.GetRequiredService<CmsDbContext>();
        return (await db.Users.AsNoTracking().SingleAsync(u => u.Id == id)).PasswordHash;
    }

    private static string LegacySha256(string password) =>
        Convert.ToBase64String(SHA256.HashData(Encoding.UTF8.GetBytes(password)));

    [Fact]
    public async Task A_legacy_sha256_hash_is_replaced_by_a_salted_hash_at_the_next_login()
    {
        var legacy = LegacySha256("old-pin-7788");
        var id = await AddPlayerAsync("legacy-player", legacy);
        Assert.True(Passwords.IsLegacyHash(legacy));

        Assert.Equal(HttpStatusCode.Unauthorized, (await PlayerLoginAsync("legacy-player", "wrong")).StatusCode);
        Assert.Equal(legacy, await StoredHashAsync(id)); // a failed login changes nothing

        Assert.Equal(HttpStatusCode.OK, (await PlayerLoginAsync("legacy-player", "old-pin-7788")).StatusCode);
        var upgraded = await StoredHashAsync(id);
        Assert.NotEqual(legacy, upgraded);
        Assert.False(Passwords.IsLegacyHash(upgraded));
        Assert.Equal(PasswordCheck.Success, Passwords.Verify(upgraded, "old-pin-7788"));

        Assert.Equal(HttpStatusCode.OK, (await PlayerLoginAsync("legacy-player", "old-pin-7788")).StatusCode);
        Assert.Equal(upgraded, await StoredHashAsync(id));
    }

    [Fact]
    public async Task A_player_without_a_password_cannot_log_in_with_any_password()
    {
        var id = await AddPlayerAsync("no-password", null);
        Assert.Equal(HttpStatusCode.Unauthorized, (await PlayerLoginAsync("no-password", "anything")).StatusCode);
        Assert.Equal(HttpStatusCode.Unauthorized, (await PlayerLoginAsync("no-password", null)).StatusCode);
        Assert.Equal(HttpStatusCode.Unauthorized, (await PlayerLoginAsync("no-password", "")).StatusCode);

        // Staff set a PIN; then the login works with exactly that PIN
        var owner = await _factory.LoginOwnerAsync();
        Assert.Equal(HttpStatusCode.BadRequest, (await owner.PostAsJsonAsync($"/api/users/{id}/password", new { password = "12" })).StatusCode);
        Assert.Equal(HttpStatusCode.NoContent, (await owner.PostAsJsonAsync($"/api/users/{id}/password", new { password = "4321" })).StatusCode);
        Assert.Equal(HttpStatusCode.OK, (await PlayerLoginAsync("no-password", "4321")).StatusCode);
        Assert.Equal(HttpStatusCode.Unauthorized, (await PlayerLoginAsync("no-password", "anything")).StatusCode);
    }

    [Fact]
    public async Task Registration_requires_a_password_and_stores_a_salted_hash()
    {
        var owner = await _factory.LoginOwnerAsync();
        Assert.Equal(HttpStatusCode.BadRequest, (await owner.PostAsJsonAsync("/api/users/register", new { username = "nopass" })).StatusCode);

        var res = await owner.PostAsJsonAsync("/api/users/register", new { username = "NewPlayer", password = "pass-5566", displayName = "New" });
        Assert.Equal(HttpStatusCode.OK, res.StatusCode);
        var id = (await res.Content.ReadFromJsonAsync<JsonElement>()).GetProperty("id").GetGuid();
        var hash = await StoredHashAsync(id);
        Assert.StartsWith("AQAAAA", hash); // ASP.NET Core Identity v3 format
        Assert.Equal(HttpStatusCode.OK, (await PlayerLoginAsync("newplayer", "pass-5566")).StatusCode);
    }

    [Fact]
    public async Task Pin_guessing_is_locked_after_five_failures()
    {
        await AddPlayerAsync("pin-guess", Passwords.Hash("2580"));
        for (var i = 0; i < PlayerLoginLimiter.AccountMaxFailures; i++)
            Assert.Equal(HttpStatusCode.Unauthorized, (await PlayerLoginAsync("pin-guess", $"000{i}")).StatusCode);
        Assert.Equal(HttpStatusCode.TooManyRequests, (await PlayerLoginAsync("pin-guess", "2580")).StatusCode);
    }
}

/// <summary>
/// POST /api/users/login (older launchers) counted failures per name and IP only, so one IP could try a PIN on every name
/// (audit v1.0.0, must fix 2). It now has the limits of the player page: per IP, per name and for all failures together.
/// </summary>
public sealed class UsersLoginLimitTests
{
    private static Task<HttpResponseMessage> LoginAsync(CmsFactory factory, string username, string password) =>
        factory.NewClient(csrfHeader: false).PostAsJsonAsync("/api/users/login", new { username, password });

    private static async Task<string> PlayerAsync(CmsFactory factory, string pin)
    {
        var owner = await factory.LoginOwnerAsync();
        var username = "ul" + Guid.NewGuid().ToString("N")[..10];
        Assert.Equal(HttpStatusCode.OK, (await owner.PostAsJsonAsync("/api/users/register", new { username, password = pin })).StatusCode);
        return username;
    }

    [Fact]
    public async Task One_ip_cannot_try_a_pin_on_many_names()
    {
        await using var factory = new PlayerPortalLimitFactory(); // 3 sign-ins per IP and minute
        var codes = new List<HttpStatusCode>();
        for (var i = 0; i < 4; i++) codes.Add((await LoginAsync(factory, $"name{i}", "1234")).StatusCode);
        Assert.Equal(new[] { HttpStatusCode.Unauthorized, HttpStatusCode.Unauthorized, HttpStatusCode.Unauthorized, (HttpStatusCode)429 }, codes);
    }

    [Fact]
    public async Task Failures_lock_the_name_with_the_counters_of_the_player_page_but_never_the_club_pcs()
    {
        await using var factory = new PlayerPortalFactory();
        var username = await PlayerAsync(factory, "2580");
        for (var i = 0; i < PlayerLoginLimiter.AccountMaxFailures; i++)
            Assert.Equal(HttpStatusCode.Unauthorized, (await LoginAsync(factory, username, $"000{i}")).StatusCode);

        Assert.Equal((HttpStatusCode)429, (await LoginAsync(factory, username, "2580")).StatusCode);
        var page = await factory.NewClient().PostAsJsonAsync("/api/player/login", new { username, pin = "2580" });
        Assert.Equal((HttpStatusCode)429, page.StatusCode); // the same lockout as the player page
        Assert.Null(factory.Services.GetRequiredService<PlayerLoginLimiter>().LockedFor(Guid.NewGuid(), username, DateTimeOffset.UtcNow));
    }

    [Fact]
    public async Task Many_failures_from_anywhere_pause_the_login()
    {
        await using var factory = new PlayerPortalFactory(); // 1000 sign-ins per IP and minute: only the cap of all failures stops
        var username = await PlayerAsync(factory, "2580");
        for (var i = 0; i < PlayerLoginLimiter.WebMaxFailuresPerMinute; i++)
            Assert.Equal(HttpStatusCode.Unauthorized, (await LoginAsync(factory, $"guess{i}", "2580")).StatusCode);

        Assert.Equal((HttpStatusCode)429, (await LoginAsync(factory, username, "2580")).StatusCode);
    }
}
