using System.Net;
using System.Net.Http.Json;
using System.Text.Json;
using Cms.Server.Auth;
using Cms.Server.Data;
using Microsoft.Extensions.DependencyInjection;
using Xunit;

namespace Cms.Server.Tests;

/// <summary>
/// The player search of the dialogs (UX review open 4: at least 2 characters, at most 20 results, by nickname or name)
/// and the sessions tab with paging and a search by player, PC and club date (open 8).
/// </summary>
public sealed class SearchTests : ApiTestBase, IClassFixture<CmsFactory>
{
    public SearchTests(CmsFactory factory) : base(factory) { }

    private static async Task<(int Status, string? Code)> FailAsync(HttpResponseMessage res)
    {
        var body = await res.Content.ReadAsStringAsync();
        return ((int)res.StatusCode, body.Length > 0 ? JsonDocument.Parse(body).RootElement.GetProperty("code").GetString() : null);
    }

    [Fact]
    public async Task The_player_search_finds_nicknames_and_names_case_blind_and_returns_at_most_20()
    {
        var cashier = await StaffAsync(StaffRoles.Cashier);
        var tech = await StaffAsync(StaffRoles.Tech);
        var tag = Guid.NewGuid().ToString("N")[..6];
        var ids = new List<string>();
        for (var i = 0; i < 25; i++)
            ids.Add((await JsonAsync(await cashier.PostAsJsonAsync("/api/users/register",
                new { username = $"s{tag}{i:00}", displayName = $"Гравець {i}", password = "1357" }))).GetProperty("id").GetString()!);
        var taras = (await JsonAsync(await cashier.PostAsJsonAsync("/api/users/register",
            new { username = $"kozak{tag}", displayName = $"Тарас Шевченко {tag}", password = "1357" }))).GetProperty("id").GetString();

        var many = await cashier.GetFromJsonAsync<JsonElement>($"/api/users/search?q=s{tag}");
        Assert.Equal(20, many.GetArrayLength());
        Assert.Equal($"s{tag}00", many[0].GetProperty("username").GetString()); // nicknames that start with the text first, in order
        Assert.True(many[0].TryGetProperty("balance", out _));

        // The name, in any case; Cyrillic too
        var byName = await cashier.GetFromJsonAsync<JsonElement>($"/api/users/search?q={Uri.EscapeDataString("тарас шевченко " + tag)}");
        Assert.Equal(taras, Assert.Single(byName.EnumerateArray()).GetProperty("id").GetString());
        var byNick = await cashier.GetFromJsonAsync<JsonElement>($"/api/users/search?q=KOZAK{tag.ToUpperInvariant()}");
        Assert.Equal(taras, Assert.Single(byNick.EnumerateArray()).GetProperty("id").GetString());

        Assert.Equal((400, "search_too_short"), await FailAsync(await cashier.GetAsync("/api/users/search?q=%20a%20")));
        Assert.Equal(HttpStatusCode.Forbidden, (await tech.GetAsync($"/api/users/search?q=s{tag}")).StatusCode);
    }

    [Fact]
    public async Task The_sessions_tab_pages_on_the_server_and_searches_by_player_pc_and_club_date()
    {
        var owner = await _factory.LoginOwnerAsync();
        var manager = await StaffAsync(StaffRoles.Manager);
        var cashier = await StaffAsync(StaffRoles.Cashier);
        var tag = Guid.NewGuid().ToString("N")[..6];
        var player = (await JsonAsync(await owner.PostAsJsonAsync("/api/users/register", new { username = $"pg{tag}", displayName = $"Pager {tag}", password = "1357" })))
            .GetProperty("id").GetGuid();
        var pcA = await AddDeviceAsync(null);
        var pcB = await AddDeviceAsync(null);
        string hostA;
        // 30 ended sessions on 3 club days (Kyiv): 25 on PC A, 5 of them for the player; 5 on PC B
        var day0 = new DateTimeOffset(2026, 11, 10, 12, 0, 0, TimeSpan.FromHours(2)).ToUniversalTime();
        using (var scope = _factory.Services.CreateScope())
        {
            var db = scope.ServiceProvider.GetRequiredService<CmsDbContext>();
            hostA = db.Devices.Single(d => d.Id == pcA).Hostname;
            for (var i = 0; i < 30; i++)
            {
                var start = day0.AddDays(i / 10).AddMinutes(i * 20);
                db.Sessions.Add(new SessionEntity
                {
                    Id = Guid.NewGuid(), DeviceId = i < 25 ? pcA : pcB, UserId = i % 5 == 0 ? player : null, StartUtc = start, EndUtc = start.AddMinutes(15),
                    Status = "ended", TotalCost = 10m + i, IsPrepaid = true
                });
            }
            await db.SaveChangesAsync();
        }

        var page1 = await manager.GetFromJsonAsync<JsonElement>($"/api/sessions/search?pc={hostA}&pageSize=10");
        Assert.Equal((25, 10), (page1.GetProperty("total").GetInt32(), page1.GetProperty("items").GetArrayLength()));
        var page3 = await manager.GetFromJsonAsync<JsonElement>($"/api/sessions/search?pc={hostA}&pageSize=10&page=3");
        Assert.Equal(5, page3.GetProperty("items").GetArrayLength());
        var starts = page1.GetProperty("items").EnumerateArray().Select(s => s.GetProperty("startUtc").GetDateTimeOffset()).ToList();
        Assert.Equal(starts.OrderByDescending(s => s), starts); // newest first
        Assert.Equal(34m, Dec(page1.GetProperty("items")[0], "totalCost"));

        var mine = await cashier.GetFromJsonAsync<JsonElement>($"/api/sessions/search?player=PG{tag.ToUpperInvariant()}");
        Assert.Equal(6, mine.GetProperty("total").GetInt32());
        Assert.All(mine.GetProperty("items").EnumerateArray(), s => Assert.Equal($"pg{tag}", s.GetProperty("username").GetString()));

        // One club day: 10 sessions of 2026-11-11; with the PC: still 10 (all on PC A)
        var day = await manager.GetFromJsonAsync<JsonElement>($"/api/sessions/search?from=2026-11-11&to=2026-11-11&pc={hostA}");
        Assert.Equal(10, day.GetProperty("total").GetInt32());
        var status = await manager.GetFromJsonAsync<JsonElement>($"/api/sessions/search?status=active&pc={hostA}");
        Assert.Equal(0, status.GetProperty("total").GetInt32());
        Assert.Equal("bad_range", (await FailAsync(await manager.GetAsync("/api/sessions/search?from=11.11.2026"))).Code);
    }
}
