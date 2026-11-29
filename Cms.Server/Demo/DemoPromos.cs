using Cms.Server.Auth;
using Cms.Server.Billing;
using Cms.Server.Data;
using Microsoft.EntityFrameworkCore;

namespace Cms.Server.Demo;

/// <summary>
/// Demo promo codes (spec area 2): one code of each kind and state, created as the demo manager, and some uses of the
/// bonus codes through the real use path (the claim, the bonus, the ledger row promo_use, the audit row) as the demo
/// cashier. The cashier can try the active codes at a session start in the demo.
/// </summary>
public static class DemoPromos
{
    public static async Task SeedAsync(CmsDbContext db, DateTimeOffset now, TimeZoneInfo zone, CancellationToken ct = default)
    {
        var manager = await db.StaffUsers.AsNoTracking().FirstOrDefaultAsync(s => s.Username == "demo-manager", ct);
        var cashier = await db.StaffUsers.AsNoTracking().FirstOrDefaultAsync(s => s.Username == "demo-cashier", ct);
        if (manager == null || cashier == null) return;
        var today = DateOnly.FromDateTime(TimeZoneInfo.ConvertTime(now, zone).DateTime);
        var vip = await db.Zones.AsNoTracking().Where(z => z.Name == "VIP").Select(z => (Guid?)z.Id).FirstOrDefaultAsync(ct);
        var audit = new AuditLogger(db, new HttpContextAccessor());
        var cur = await db.CurrencySymbolAsync(ct);

        var codes = new List<PromoCodeEntity>();
        foreach (var input in new[]
                 {
                     new PromoCodeInput("WELCOME50", PromoKinds.BonusMoney, 50m, MaxUses: 500, Note: "Перший візит: +50 ₴ бонусу"),
                     new PromoCodeInput("HAPPY20", PromoKinds.Percent, 20m, today.AddDays(-7), today.AddDays(30), Note: "-20% на час ПК цього місяця"),
                     new PromoCodeInput("VIP60", PromoKinds.BonusMinutes, 60m, MaxUses: 100, ZoneId: vip, Note: "Година у VIP бонусом"),
                     new PromoCodeInput("LAUNCH100", PromoKinds.BonusMoney, 100m, MaxUses: 3, Note: "Відкриття клубу"),
                     new PromoCodeInput("NIGHT25", PromoKinds.Percent, 25m, today.AddDays(-40), today.AddDays(-10), Note: "Нічна акція минулого місяця"),
                     new PromoCodeInput("TEST50", PromoKinds.Percent, 50m, Enabled: false, Note: "Тест персоналу"),
                 })
        {
            var created = await PromoCodes.CreateAsync(db, input, manager.Username, now.AddDays(-12), ct);
            if (!created.Ok) continue;
            codes.Add(created.Value!);
            await audit.WriteAsync(AuditActions.PromoCreated, "promo_code", created.Value!.Id,
                $"Promo code {created.Value.Code} created: {PromoCodes.Describe(created.Value, cur)}", new { created.Value.Code, created.Value.Kind, created.Value.Value },
                manager, ct);
        }

        // Uses of the bonus codes by players of the demo club (the demo player keeps them free to try)
        var players = (await db.Users.AsNoTracking().Where(u => u.Username != DemoOptions.PlayerLogin).ToListAsync(ct)).OrderBy(u => u.Username).ToList();
        async Task UseAsync(string code, UserEntity player)
        {
            var promo = codes.FirstOrDefault(c => c.Code == code);
            if (promo == null) return;
            await using var tx = await db.Database.BeginTransactionAsync(ct);
            var error = await PromoCodes.RedeemAsync(db, audit, null, promo, player, null, null, null, promo.Value, 0m, now, cur, cashier, ct);
            if (error == null) await tx.CommitAsync(ct);
            db.ChangeTracker.Clear();
        }
        foreach (var player in players.Take(6)) await UseAsync("WELCOME50", player);
        foreach (var player in players.Skip(6).Take(3)) await UseAsync("LAUNCH100", player);
    }
}
