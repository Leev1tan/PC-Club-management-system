using Cms.Server.Auth;
using Cms.Server.Billing;
using Cms.Server.Controllers;
using Cms.Server.Data;
using Cms.Server.Repositories;
using Microsoft.AspNetCore.Mvc;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Infrastructure;
using Microsoft.EntityFrameworkCore.Migrations;
using Npgsql;
using Xunit;

namespace Cms.Server.Tests;

/// <summary>
/// The PostgreSQL side of phase 20: the migration MessageKeys on a database with rows of 1.0.0-rc.2 (the public demo
/// upgrades in place), and the searches that run in SQL on PostgreSQL (ILIKE, dates, paging).
/// </summary>
public sealed class PostgresPhase20Tests
{
    [PostgresFact]
    public async Task The_migration_keeps_the_rows_of_rc2_and_their_hash_chain()
    {
        using var pg = new PostgresDb(migrate: false);
        await using (var db = pg.NewContext())
            await db.GetService<IMigrator>().MigrateAsync("20261129190919_HappyHour"); // the schema of 1.0.0-rc.2

        // A ledger row and an audit row as rc.2 wrote them (no message columns yet)
        var old = new AuditLogEntity { CreatedUtc = AuditChain.Normalize(DateTimeOffset.UtcNow), Action = "auth.login", Summary = "Login of owner", ActorUsername = "owner" };
        old.PrevHash = AuditChain.Genesis;
        old.Hash = AuditChain.Compute(old.PrevHash, old);
        await using (var db = pg.NewContext())
        {
            await db.Database.ExecuteSqlInterpolatedAsync(
                $"INSERT INTO \"AuditLog\" (\"CreatedUtc\", \"ActorUsername\", \"Action\", \"Summary\", \"PrevHash\", \"Hash\") VALUES ({old.CreatedUtc}, {old.ActorUsername}, {old.Action}, {old.Summary}, {old.PrevHash}, {old.Hash})");
            await db.Database.ExecuteSqlInterpolatedAsync(
                $"INSERT INTO \"LedgerEntries\" (\"CreatedUtc\", \"Type\", \"Method\", \"Amount\", \"BalanceDelta\", \"BonusDelta\", \"DeskAmount\", \"DebtDelta\", \"Description\") VALUES ({DateTimeOffset.UtcNow}, 'session_charge', 'cash', 45, 0, 0, 45, 0, 'Сесія на STD-01 (60 хв) — 45.00 ₴')");
        }

        await using (var db = pg.NewContext())
        {
            await db.Database.MigrateAsync();
            Assert.Empty(await db.Database.GetPendingMigrationsAsync());
            var row = await db.Ledger.AsNoTracking().SingleAsync();
            Assert.Equal(("Сесія на STD-01 (60 хв) — 45.00 ₴", null), (row.Description, row.MessageKey));
            // A new row after the upgrade (v2) links to the old one (v1); the whole chain verifies
            await new AuditLogger(db, new Microsoft.AspNetCore.Http.HttpContextAccessor()).WriteAsync(AuditActions.DeviceCommand, "device", "x", "Command lock",
                new { device = "STD-01" }, message: TextMessage.Of("a.session.paused", new { host = "STD-01" }));
            var check = await AuditChain.VerifyAsync(db);
            Assert.True(check.Ok, check.Problem);
            Assert.Equal(2, check.Rows);
        }
    }

    [PostgresFact]
    public async Task The_player_session_and_receipt_searches_run_in_sql()
    {
        using var pg = new PostgresDb();
        var clock = BillingTestKit.Clock(BillingTestKit.Local(0, 12));
        Guid taras, pc;
        await using (var db = pg.NewContext())
        {
            taras = Guid.NewGuid();
            db.Users.AddRange(
                new UserEntity { Id = taras, Username = "kozak_100", DisplayName = "Тарас Шевченко" },
                new UserEntity { Id = Guid.NewGuid(), Username = "x%y", DisplayName = "Знак відсотка" },
                new UserEntity { Id = Guid.NewGuid(), Username = "olena", DisplayName = "Олена Тарасова" });
            pc = Guid.NewGuid();
            db.Devices.Add(new DeviceEntity { Id = pc, Hostname = "STD-07", DeviceKey = "k", Status = "approved" });
            for (var i = 0; i < 12; i++)
            {
                var start = BillingTestKit.Local(i < 6 ? -1 : 0, 9, i * 5);
                db.Sessions.Add(new SessionEntity { Id = Guid.NewGuid(), DeviceId = pc, UserId = i % 2 == 0 ? taras : null, StartUtc = start, EndUtc = start.AddMinutes(30), Status = "ended", TotalCost = i, IsPrepaid = true });
            }
            db.Sales.AddRange(
                new SaleEntity { CreatedUtc = BillingTestKit.Local(-1, 10), Kind = SaleKinds.Sale, Method = "cash", Total = 10m, UserId = taras },
                new SaleEntity { CreatedUtc = BillingTestKit.Local(0, 10), Kind = SaleKinds.Sale, Method = "cash", Total = 20m });
            await db.SaveChangesAsync();
        }

        await using (var db = pg.NewContext())
        {
            // ILIKE: any case, Cyrillic too; a nickname that starts with the text comes first; % is a plain character
            var found = await PlayerSearch.FindAsync(db, "ТАРАС", 20);
            Assert.Equal(2, found.Count);
            Assert.Equal(taras, found[0]);
            Assert.Single(await PlayerSearch.FindAsync(db, "x%", 20));

            var sessions = new SessionsController(db, new EfDeviceRepository(db), null, clock);
            var page = Assert.IsType<SessionPage>(Assert.IsType<OkObjectResult>((await sessions.Search(player: "тарас", from: "2026-11-23", to: "2026-11-23", pageSize: 2, page: 2)).Result).Value);
            Assert.Equal((3, 1), (page.Total, page.Items.Count)); // Monday: sessions 6, 8, 10 of the player; page 2 of 2
            Assert.Equal(BillingTestKit.Local(0, 9, 30), page.Items[0].StartUtc);

            var sales = new SalesController(db, null, clock);
            var day = Assert.IsType<SaleSearchView>(Assert.IsType<OkObjectResult>((await sales.Search(from: "2026-11-22", to: "2026-11-22")).Result).Value);
            Assert.Equal(10m, Assert.Single(day.Items).Total);
        }
    }
}
