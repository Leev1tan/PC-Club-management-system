using System.Net;
using System.Net.Http.Json;
using System.Text.Json;
using Cms.Server.Auth;
using Cms.Server.Data;
using Cms.Server.Devices;
using Microsoft.AspNetCore.Mvc.Testing;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using Xunit;

namespace Cms.Server.Tests;

/// <summary>A club with the player page on.</summary>
public sealed class PlayerPortalFactory : CmsFactory
{
    protected override IDictionary<string, string?> Settings => new Dictionary<string, string?>
    {
        ["Setup:OwnerUsername"] = OwnerUsername,
        ["Setup:OwnerPassword"] = OwnerPassword,
        ["Shifts:RequireOpenShift"] = "false",
        ["PlayerPortal:Enabled"] = "true",
        ["PlayerPortal:LoginsPerIpPerMinute"] = "1000",
    };
}

/// <summary>The player page with a low per-IP limit of the sign-in.</summary>
public sealed class PlayerPortalLimitFactory : CmsFactory
{
    protected override IDictionary<string, string?> Settings => new Dictionary<string, string?>
    {
        ["Setup:OwnerUsername"] = OwnerUsername,
        ["Setup:OwnerPassword"] = OwnerPassword,
        ["PlayerPortal:Enabled"] = "true",
        ["PlayerPortal:LoginsPerIpPerMinute"] = "3",
    };
}

/// <summary>The self-service page of players (spec area 3): sign-in, the own data only, and its separation from the staff login.</summary>
public sealed class PlayerPortalTests : ApiTestBase, IClassFixture<PlayerPortalFactory>
{
    public PlayerPortalTests(PlayerPortalFactory factory) : base(factory) { }

    private const string Pin = "2468";

    private async Task<(string Id, string Username)> NewPlayerAsync(HttpClient staff, decimal topUp = 0m)
    {
        var username = "pp" + Guid.NewGuid().ToString("N")[..10];
        var player = await JsonAsync(await staff.PostAsJsonAsync("/api/users/register", new { username, password = Pin }));
        var id = player.GetProperty("id").GetString()!;
        if (topUp > 0) await JsonAsync(await staff.PostAsJsonAsync($"/api/users/{id}/topup", new { amount = topUp, method = "cash" }));
        return (id, username);
    }

    private async Task<HttpResponseMessage> SignInAsync(HttpClient client, string username, string pin) =>
        await client.PostAsJsonAsync("/api/player/login", new { username, pin });

    private async Task<HttpClient> PlayerClientAsync(string username, string pin = Pin)
    {
        var client = _factory.NewClient();
        Assert.Equal(HttpStatusCode.OK, (await SignInAsync(client, username, pin)).StatusCode);
        return client;
    }

    [Fact]
    public async Task Each_player_reads_only_his_own_account()
    {
        var owner = await _factory.LoginOwnerAsync();
        var a = await NewPlayerAsync(owner);
        for (var i = 0; i < 52; i++) await JsonAsync(await owner.PostAsJsonAsync($"/api/users/{a.Id}/topup", new { amount = 1m, method = "cash" }));
        var b = await NewPlayerAsync(owner, 77m);
        var zone = (await JsonAsync(await owner.PostAsJsonAsync("/api/zones", new { name = "PP " + Guid.NewGuid().ToString("N")[..6] }))).GetProperty("id").GetString()!;
        var pc = await AddDeviceAsync(Guid.Parse(zone));
        var date = DateTime.UtcNow.AddDays(2).ToString("yyyy-MM-dd");
        await JsonAsync(await owner.PostAsJsonAsync("/api/reservations", new { deviceId = pc, date, time = "12:00", durationMinutes = 120, userId = b.Id }));

        var asA = await PlayerClientAsync(a.Username);
        var asB = await PlayerClientAsync(b.Username);

        var meA = await JsonAsync(await asA.GetAsync($"/api/player/me?userId={b.Id}")); // a query cannot pick another account
        Assert.Equal((a.Username, 52m), (meA.GetProperty("username").GetString(), Dec(meA, "balance")));
        var linesA = meA.GetProperty("ledger").EnumerateArray().ToList();
        Assert.Equal(50, linesA.Count);
        Assert.All(linesA, l => Assert.Equal(1m, Dec(l, "amount")));
        Assert.Empty(meA.GetProperty("reservations").EnumerateArray());

        var meB = await JsonAsync(await asB.GetAsync("/api/player/me"));
        Assert.Equal((b.Username, 77m), (meB.GetProperty("username").GetString(), Dec(meB, "balance")));
        Assert.Equal(77m, Dec(Assert.Single(meB.GetProperty("ledger").EnumerateArray()), "amount"));
        var resv = Assert.Single(meB.GetProperty("reservations").EnumerateArray());
        Assert.Equal("confirmed", resv.GetProperty("status").GetString());
        Assert.DoesNotContain("guestName", meB.ToString());
    }

    [Fact]
    public async Task The_page_hides_the_reason_that_staff_typed_for_a_bar_refund()
    {
        // Review phase 23, finding 3: the bar refund row stores the reason in its text and in its message arguments
        var owner = await _factory.LoginOwnerAsync();
        var p = await NewPlayerAsync(owner, 100m);
        var product = (await JsonAsync(await owner.PostAsJsonAsync("/api/products",
            new { name = "Чіпси " + Guid.NewGuid().ToString("N")[..6], category = "Снеки", price = 30m, trackStock = false }))).GetProperty("id").GetString();
        var sale = await JsonAsync(await owner.PostAsJsonAsync("/api/sales", new { items = new[] { new { productId = product, quantity = 1 } }, userId = p.Id, paymentMethod = "balance" }));
        await JsonAsync(await owner.PostAsJsonAsync($"/api/sales/{sale.GetProperty("id").GetInt64()}/refund", new { reason = "касир Петро помилився" }));

        var me = await JsonAsync(await (await PlayerClientAsync(p.Username)).GetAsync("/api/player/me"));
        var refund = me.GetProperty("ledger").EnumerateArray().Single(l => l.GetProperty("type").GetString() == "bar_refund");
        Assert.Equal((30m, 30m), (Dec(refund, "amount"), Dec(refund, "balanceDelta")));
        Assert.Equal(JsonValueKind.Null, refund.GetProperty("description").ValueKind);
        Assert.Equal(JsonValueKind.Null, refund.GetProperty("messageKey").ValueKind);
        Assert.Equal(JsonValueKind.Null, refund.GetProperty("messageArgs").ValueKind);
        Assert.DoesNotContain("Петро", me.ToString());
        // The sale row keeps its text: no staff typed it
        var bought = me.GetProperty("ledger").EnumerateArray().Single(l => l.GetProperty("type").GetString() == "bar_sale");
        Assert.Equal(JsonValueKind.String, bought.GetProperty("messageKey").ValueKind);
    }

    [Fact]
    public async Task The_staff_cookie_and_the_player_cookie_are_never_valid_for_each_other()
    {
        var owner = await _factory.LoginOwnerAsync();
        var p = await NewPlayerAsync(owner, 10m);
        var player = _factory.NewClient();
        var signIn = await SignInAsync(player, p.Username, Pin);
        Assert.Equal(HttpStatusCode.OK, signIn.StatusCode);

        // Each client with its own cookie only
        Assert.Equal(HttpStatusCode.Unauthorized, (await owner.GetAsync("/api/player/me")).StatusCode);
        Assert.Equal(HttpStatusCode.Unauthorized, (await player.GetAsync("/api/users")).StatusCode);
        Assert.Equal(HttpStatusCode.Unauthorized, (await player.GetAsync("/api/auth/me")).StatusCode);

        // The cookie of one login under the name of the other: refused (a different scheme cannot read it)
        var playerCookie = CookieValue(signIn, PlayerAuth.CookieName);
        var staffLogin = await _factory.NewClient().PostAsJsonAsync("/api/auth/login", new { username = CmsFactory.OwnerUsername, password = CmsFactory.OwnerPassword });
        var staffCookie = CookieValue(staffLogin, AuthConstants.CookieName);
        Assert.Equal(HttpStatusCode.Unauthorized, (await Raw($"{AuthConstants.CookieName}={playerCookie}").GetAsync("/api/users")).StatusCode);
        Assert.Equal(HttpStatusCode.Unauthorized, (await Raw($"{PlayerAuth.CookieName}={staffCookie}").GetAsync("/api/player/me")).StatusCode);
        Assert.Equal(HttpStatusCode.OK, (await Raw($"{PlayerAuth.CookieName}={playerCookie}").GetAsync("/api/player/me")).StatusCode);
    }

    [Fact]
    public async Task The_player_cookie_is_http_only_strict_short_and_secure_over_https()
    {
        var owner = await _factory.LoginOwnerAsync();
        var p = await NewPlayerAsync(owner);
        var http = await SignInAsync(_factory.NewClient(), p.Username, Pin);
        var cookie = http.Headers.GetValues("Set-Cookie").Single(c => c.StartsWith(PlayerAuth.CookieName + "=")).ToLowerInvariant();
        Assert.Contains("httponly", cookie);
        Assert.Contains("samesite=strict", cookie);
        Assert.Contains("path=/api/player", cookie);
        Assert.DoesNotContain("expires=", cookie); // a browser session cookie; the ticket inside ends after PlayerPortal:SessionMinutes
        Assert.DoesNotContain("secure", cookie);

        var https = _factory.CreateClient(new WebApplicationFactoryClientOptions { BaseAddress = new Uri("https://localhost"), HandleCookies = false });
        https.DefaultRequestHeaders.Add(AuthConstants.CsrfHeader, "1");
        var secure = await https.PostAsJsonAsync("/api/player/login", new { username = p.Username, pin = Pin });
        Assert.Contains("secure", secure.Headers.GetValues("Set-Cookie").Single(c => c.StartsWith(PlayerAuth.CookieName + "=")).ToLowerInvariant());
    }

    [Fact]
    public async Task A_post_without_the_csrf_header_is_refused()
    {
        var owner = await _factory.LoginOwnerAsync();
        var p = await NewPlayerAsync(owner);
        var noHeader = _factory.NewClient(csrfHeader: false);
        Assert.Equal(HttpStatusCode.Forbidden, (await SignInAsync(noHeader, p.Username, Pin)).StatusCode);
        var player = await PlayerClientAsync(p.Username);
        var logout = new HttpRequestMessage(HttpMethod.Post, "/api/player/logout");
        logout.Headers.Add("Origin", "https://evil.example");
        Assert.Equal(HttpStatusCode.Forbidden, (await player.SendAsync(logout)).StatusCode);
        Assert.Equal(HttpStatusCode.NoContent, (await player.PostAsync("/api/player/logout", null)).StatusCode);
        Assert.Equal(HttpStatusCode.Unauthorized, (await player.GetAsync("/api/player/me")).StatusCode);
    }

    [Fact]
    public async Task Failed_pins_lock_the_account_on_the_page_only_and_unknown_names_leave_no_trace()
    {
        var owner = await _factory.LoginOwnerAsync();
        var p = await NewPlayerAsync(owner);
        var client = _factory.NewClient();
        for (var i = 0; i < PlayerLoginLimiter.AccountMaxFailures; i++)
            Assert.Equal(HttpStatusCode.Unauthorized, (await SignInAsync(client, p.Username, "0000")).StatusCode);
        var locked = await SignInAsync(client, p.Username, Pin);
        Assert.Equal(((HttpStatusCode)429, "login_locked"), (locked.StatusCode, await CodeAsync(locked)));

        // Own counters of the page: failures from the internet never lock the account on the club PCs
        var pc = await TestPc.AddAsync(_factory, null);
        var onPc = await pc.PostAsync($"/api/devices/{pc.Id}/player-login", new { username = p.Username, secret = Pin });
        Assert.NotEqual("login_locked", await CodeAsync(onPc));
        Assert.NotEqual((HttpStatusCode)429, onPc.StatusCode);
        _factory.Services.GetRequiredService<PlayerLoginLimiter>().ClearAccount(p.Username, null, DateTimeOffset.UtcNow);
        Assert.Equal(HttpStatusCode.OK, (await SignInAsync(client, p.Username, Pin)).StatusCode);

        // A typed PIN in the name field: the audit rows hold nothing of it
        var typed = "pin-" + Guid.NewGuid().ToString("N")[..8];
        Assert.Equal(HttpStatusCode.Unauthorized, (await SignInAsync(client, typed, Pin)).StatusCode);
        using var scope = _factory.Services.CreateScope();
        var db = scope.ServiceProvider.GetRequiredService<CmsDbContext>();
        var rows = await db.AuditLog.AsNoTracking().Where(a => a.TargetType == "player_portal").ToListAsync();
        Assert.Contains(rows, r => r.Action == AuditActions.PlayerLoginFailed && r.TargetId == "web");
        Assert.All(rows, r => Assert.DoesNotContain(typed, $"{r.TargetId} {r.Summary} {r.DetailsJson}"));
        Assert.Contains(await db.AuditLog.AsNoTracking().Where(a => a.Action == AuditActions.PlayerPortalLogin).ToListAsync(), r => r.Summary!.Contains(p.Username));
    }

    [Fact]
    public async Task A_new_pin_set_by_staff_ends_the_sign_in_of_the_page()
    {
        var owner = await _factory.LoginOwnerAsync();
        var p = await NewPlayerAsync(owner);
        var player = await PlayerClientAsync(p.Username);
        Assert.Equal(HttpStatusCode.OK, (await player.GetAsync("/api/player/me")).StatusCode);
        Assert.Equal(HttpStatusCode.NoContent, (await owner.PostAsJsonAsync($"/api/users/{p.Id}/password", new { password = "9753" })).StatusCode);
        Assert.Equal(HttpStatusCode.Unauthorized, (await player.GetAsync("/api/player/me")).StatusCode);
    }

    private HttpClient Raw(string cookie)
    {
        var client = _factory.CreateClient(new WebApplicationFactoryClientOptions { HandleCookies = false });
        client.DefaultRequestHeaders.Add("Cookie", cookie);
        return client;
    }

    private static string CookieValue(HttpResponseMessage res, string name)
    {
        var header = res.Headers.GetValues("Set-Cookie").Single(c => c.StartsWith(name + "="));
        return header[(name.Length + 1)..header.IndexOf(';')];
    }
}

/// <summary>The player page is off by default, and its sign-in has a per-IP limit.</summary>
public sealed class PlayerPortalSwitchTests
{
    [Fact]
    public async Task The_player_page_is_off_by_default()
    {
        await using var factory = new CmsFactory();
        var client = factory.NewClient();
        var status = await (await client.GetAsync("/api/player/status")).Content.ReadFromJsonAsync<JsonElement>();
        Assert.False(status.GetProperty("enabled").GetBoolean());
        Assert.Equal(HttpStatusCode.NotFound, (await client.PostAsJsonAsync("/api/player/login", new { username = "x", pin = "1234" })).StatusCode);
    }

    [Fact]
    public async Task The_sign_in_has_a_per_ip_limit()
    {
        await using var factory = new PlayerPortalLimitFactory();
        var client = factory.NewClient();
        var codes = new List<HttpStatusCode>();
        for (var i = 0; i < 4; i++)
            codes.Add((await client.PostAsJsonAsync("/api/player/login", new { username = $"name{i}", pin = "1234" })).StatusCode);
        Assert.Equal(new[] { HttpStatusCode.Unauthorized, HttpStatusCode.Unauthorized, HttpStatusCode.Unauthorized, (HttpStatusCode)429 }, codes);
    }

    [Fact]
    public async Task The_demo_turns_the_page_on_and_its_demo_player_signs_in()
    {
        await using var factory = new DemoFactory();
        var client = factory.NewClient();
        var status = await (await client.GetAsync("/api/player/status")).Content.ReadFromJsonAsync<JsonElement>();
        Assert.True(status.GetProperty("enabled").GetBoolean());
        var username = status.GetProperty("demoUsername").GetString();
        var signIn = await client.PostAsJsonAsync("/api/player/login", new { username, pin = status.GetProperty("demoPin").GetString() });
        Assert.Equal(HttpStatusCode.OK, signIn.StatusCode);
        var me = await (await client.GetAsync("/api/player/me")).Content.ReadFromJsonAsync<JsonElement>();
        Assert.Equal(username, me.GetProperty("username").GetString());
        Assert.NotEmpty(me.GetProperty("ledger").EnumerateArray());
        Assert.NotEmpty(me.GetProperty("reservations").EnumerateArray()); // the demo player has a booking in two days
    }
}
