using System.Net;
using System.Net.Http.Json;
using System.Text.Json;
using Cms.Server.Auth;
using Cms.Server.Data;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using Xunit;

namespace Cms.Server.Tests;

/// <summary>
/// Receipts of an earlier shift (UX review open 2): the receipt search finds them; only a manager or the owner refunds
/// a receipt of a closed shift; the money goes out of the open shift; the closed shift and its Z-report stay as they
/// were; a receipt older than the club setting (30 days) needs the owner.
/// </summary>
[Collection(ShiftCollection.Name)]
public sealed class ReceiptRefundTests : ApiTestBase
{
    public ReceiptRefundTests(ShiftFactory factory) : base(factory) { }

    private async Task<long> OpenShiftAsync(HttpClient cashier, decimal openingFloat)
    {
        var owner = await _factory.LoginOwnerAsync();
        var current = await owner.GetFromJsonAsync<JsonElement>("/api/shifts/current");
        if (current.GetProperty("shift").ValueKind == JsonValueKind.Object)
            await JsonAsync(await owner.PostAsJsonAsync($"/api/shifts/{current.GetProperty("shift").GetProperty("id").GetInt64()}/close", new { countedCash = 0 }));
        return (await JsonAsync(await cashier.PostAsJsonAsync("/api/shifts", new { openingFloat }))).GetProperty("id").GetInt64();
    }

    private static string ClubToday() =>
        TimeZoneInfo.ConvertTime(DateTimeOffset.UtcNow, Cms.Server.Billing.ClubTimeZone.Default).ToString("yyyy-MM-dd");

    private static async Task<(int Status, string? Code)> FailAsync(HttpResponseMessage res)
    {
        var body = await res.Content.ReadAsStringAsync();
        var code = body.Length > 0 ? JsonDocument.Parse(body).RootElement.GetProperty("code").GetString() : null;
        return ((int)res.StatusCode, code);
    }

    [Fact]
    public async Task A_receipt_of_a_closed_shift_is_found_and_a_manager_refunds_it_from_the_open_shift()
    {
        var owner = await _factory.LoginOwnerAsync();
        var manager = await StaffAsync(StaffRoles.Manager);
        var cashier = await StaffAsync(StaffRoles.Cashier);
        var cola = (await JsonAsync(await manager.PostAsJsonAsync("/api/products",
            new { name = "Cola " + Guid.NewGuid().ToString("N")[..4], category = "Напої", price = 30m, trackStock = true, initialStock = 50 }))).GetProperty("id").GetString();
        var first = await OpenShiftAsync(cashier, 200m);
        var cashSale = await JsonAsync(await cashier.PostAsJsonAsync("/api/sales", new { items = new[] { new { productId = cola, quantity = 2 } }, paymentMethod = "cash" }));
        var player = await PlayerAsync(cashier);
        await JsonAsync(await cashier.PostAsJsonAsync($"/api/users/{player}/topup", new { amount = 100, method = "card" }));
        var balanceSale = await JsonAsync(await cashier.PostAsJsonAsync("/api/sales", new { items = new[] { new { productId = cola, quantity = 1 } }, userId = player }));
        var (cashId, balanceId) = (cashSale.GetProperty("id").GetInt64(), balanceSale.GetProperty("id").GetInt64());
        await JsonAsync(await cashier.PostAsJsonAsync($"/api/shifts/{first}/close", new { countedCash = 260 }));
        var closedReport = await owner.GetStringAsync($"/api/shifts/{first}/report");
        var second = await OpenShiftAsync(cashier, 100m);

        // The search: by the receipt number, by the player, by the club date; the shift of the receipt is closed
        var byNumber = (await cashier.GetFromJsonAsync<JsonElement>($"/api/sales/search?number={cashId}")).GetProperty("items");
        var found = Assert.Single(byNumber.EnumerateArray());
        Assert.Equal((cashId, first, true), (found.GetProperty("id").GetInt64(), found.GetProperty("shiftId").GetInt64(), found.GetProperty("shiftClosed").GetBoolean()));
        var byPlayer = (await cashier.GetFromJsonAsync<JsonElement>($"/api/sales/search?userId={player}")).GetProperty("items");
        Assert.Equal(balanceId, Assert.Single(byPlayer.EnumerateArray()).GetProperty("id").GetInt64());
        var today = ClubToday();
        var byDate = (await cashier.GetFromJsonAsync<JsonElement>($"/api/sales/search?from={today}&to={today}&take=200")).GetProperty("items");
        Assert.Contains(byDate.EnumerateArray(), s => s.GetProperty("id").GetInt64() == cashId);
        Assert.Equal("bad_range", (await FailAsync(await cashier.GetAsync("/api/sales/search?from=2026-13-01"))).Code);

        // A cashier gets a clear refusal; a manager refunds it from the open shift
        Assert.Equal((403, "refund_closed_shift"), await FailAsync(await cashier.PostAsJsonAsync($"/api/sales/{cashId}/refund", new { reason = "Не той товар" })));
        var refund = await JsonAsync(await manager.PostAsJsonAsync($"/api/sales/{cashId}/refund", new { reason = "Не той товар" }));
        Assert.Equal((second, cashId, first), (refund.GetProperty("shiftId").GetInt64(), refund.GetProperty("refundOfSaleId").GetInt64(),
            refund.GetProperty("refundOfShiftId").GetInt64()));
        Assert.Equal(40m, Dec(await manager.GetFromJsonAsync<JsonElement>("/api/shifts/current"), "expectedCash")); // 100 - 60

        // The closed shift and its Z-report do not change; the refund line names the receipt and its shift
        Assert.Equal(Strip(closedReport), Strip(await owner.GetStringAsync($"/api/shifts/{first}/report")));
        var row = (await owner.GetFromJsonAsync<JsonElement>("/api/ledger?type=bar_refund&take=500")).EnumerateArray()
            .Single(r => r.GetProperty("saleId").GetInt64() == refund.GetProperty("id").GetInt64());
        Assert.Equal((second, "l.bar_refund+l.p.of_shift"), (row.GetProperty("shiftId").GetInt64(), row.GetProperty("messageKey").GetString()));
        Assert.Equal(first, JsonDocument.Parse(row.GetProperty("messageArgs").GetString()!).RootElement.GetProperty("shift").GetInt64());
        var audit = (await owner.GetFromJsonAsync<JsonElement>("/api/audit?action=sale.refunded&take=50")).EnumerateArray()
            .Single(e => e.GetProperty("targetId").GetString() == cashId.ToString());
        Assert.Contains($"shift #{first}", audit.GetProperty("summary").GetString());
        var details = JsonDocument.Parse(audit.GetProperty("detailsJson").GetString()!).RootElement;
        Assert.Equal((first, second, true), (details.GetProperty("saleShift").GetInt64(), details.GetProperty("refundShift").GetInt64(),
            details.GetProperty("otherShift").GetBoolean()));
        Assert.True((await owner.GetFromJsonAsync<JsonElement>("/api/audit/verify")).GetProperty("ok").GetBoolean());
    }

    /// <summary>The report has its generation time; everything else must be the same.</summary>
    private static string Strip(string report)
    {
        var node = System.Text.Json.Nodes.JsonNode.Parse(report)!.AsObject();
        node.Remove("generatedUtc");
        return node.ToJsonString();
    }

    [Fact]
    public async Task A_receipt_older_than_the_club_setting_needs_the_owner()
    {
        var owner = await _factory.LoginOwnerAsync();
        var manager = await StaffAsync(StaffRoles.Manager);
        var cashier = await StaffAsync(StaffRoles.Cashier);
        await OpenShiftAsync(cashier, 500m);
        var product = (await JsonAsync(await manager.PostAsJsonAsync("/api/products",
            new { name = "Old item " + Guid.NewGuid().ToString("N")[..4], category = "Снеки", price = 25m, trackStock = false }))).GetProperty("id").GetGuid();
        long oldId, olderId;
        using (var scope = _factory.Services.CreateScope())
        {
            var db = scope.ServiceProvider.GetRequiredService<CmsDbContext>();
            SaleEntity Old(int days) => new() { CreatedUtc = DateTimeOffset.UtcNow.AddDays(-days), Kind = SaleKinds.Sale, Method = "cash", Total = 25m, ActorUsername = "old" };
            var (a, b) = (Old(31), Old(45));
            db.Sales.AddRange(a, b);
            await db.SaveChangesAsync();
            db.SaleItems.AddRange(
                new SaleItemEntity { SaleId = a.Id, ProductId = product, Name = "Old item", Category = "Снеки", UnitPrice = 25m, Quantity = 1, LineTotal = 25m },
                new SaleItemEntity { SaleId = b.Id, ProductId = product, Name = "Old item", Category = "Снеки", UnitPrice = 25m, Quantity = 1, LineTotal = 25m });
            await db.SaveChangesAsync();
            (oldId, olderId) = (a.Id, b.Id);
        }

        Assert.Equal((403, "refund_needs_owner"), await FailAsync(await manager.PostAsJsonAsync($"/api/sales/{oldId}/refund", new { reason = "Стара покупка" })));

        // The owner sets 40 days (audited); a manager may refund the 31-day receipt then, not the 45-day one
        Assert.Equal(30, (await owner.GetFromJsonAsync<JsonElement>("/api/settings")).GetProperty("refundOwnerAfterDays").GetInt32());
        Assert.Equal(HttpStatusCode.Forbidden, (await manager.PutAsJsonAsync("/api/settings/refunds", new { ownerAfterDays = 40 })).StatusCode);
        Assert.Equal("bad_refund_days", (await FailAsync(await owner.PutAsJsonAsync("/api/settings/refunds", new { ownerAfterDays = 0 }))).Code);
        await JsonAsync(await owner.PutAsJsonAsync("/api/settings/refunds", new { ownerAfterDays = 40 }));
        await JsonAsync(await manager.PostAsJsonAsync($"/api/sales/{oldId}/refund", new { reason = "Стара покупка" }));
        Assert.Equal((403, "refund_needs_owner"), await FailAsync(await manager.PostAsJsonAsync($"/api/sales/{olderId}/refund", new { reason = "Стара покупка" })));
        await JsonAsync(await owner.PostAsJsonAsync($"/api/sales/{olderId}/refund", new { reason = "Стара покупка" }));
        await JsonAsync(await owner.PutAsJsonAsync("/api/settings/refunds", new { ownerAfterDays = 30 }));
        Assert.Contains((await owner.GetFromJsonAsync<JsonElement>("/api/audit?action=settings.&take=20")).EnumerateArray(),
            e => e.GetProperty("action").GetString() == AuditActions.RefundSettingsChanged);
    }
}
