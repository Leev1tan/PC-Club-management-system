using Cms.Server.Controllers;
using Cms.Server.Data;
using Cms.Server.Repositories;
using Microsoft.AspNetCore.Mvc;
using Xunit;

namespace Cms.Server.Tests;

/// <summary>
/// Review phase 23, finding 4: a big club with many players that match the text. The session search keeps every session of
/// every matching player, and the typeahead puts the nicknames (then the names) that start with the text first, also when
/// hundreds of other players match (SQLite and PostgreSQL).
/// </summary>
public abstract class PlayerSearchTestsBase : IDisposable
{
    private readonly Lazy<IParallelDb> _lazy;

    protected PlayerSearchTestsBase(Func<IParallelDb> create) => _lazy = new Lazy<IParallelDb>(create);

    private IParallelDb Db => _lazy.Value;

    public void Dispose()
    {
        if (_lazy.IsValueCreated) _lazy.Value.Dispose();
    }

    protected async Task Many_matching_players_keep_every_session_and_the_best_names_first()
    {
        var clock = BillingTestKit.Clock(BillingTestKit.Local(0, 12));
        Guid starts = Guid.NewGuid(), byName = Guid.NewGuid(), late = Guid.NewGuid(), other = Guid.NewGuid(), pc = Guid.NewGuid();
        await using (var db = Db.NewContext())
        {
            // 2100 players whose nickname contains "al" and sorts before the others ("aal_0000" < "al...")
            db.Users.AddRange(Enumerable.Range(0, 2100).Select(i => new UserEntity { Id = Guid.NewGuid(), Username = $"aal_{i:0000}", DisplayName = "Гравець" }));
            db.Users.AddRange(
                new UserEntity { Id = starts, Username = "alina", DisplayName = "Аліна" },
                new UserEntity { Id = byName, Username = "zz_9", DisplayName = "Alla Ivanenko" },
                new UserEntity { Id = late, Username = "zeta_al", DisplayName = "Зета" },
                new UserEntity { Id = other, Username = "bob", DisplayName = "Боб" });
            db.Devices.Add(new DeviceEntity { Id = pc, Hostname = "STD-09", DeviceKey = "k-09", Status = "approved" });
            for (var i = 0; i < 4; i++)
            {
                var start = BillingTestKit.Local(0, 9, i * 10);
                db.Sessions.Add(new SessionEntity { Id = Guid.NewGuid(), DeviceId = pc, UserId = i < 3 ? late : other, StartUtc = start, EndUtc = start.AddMinutes(5),
                    Status = "ended", IsPrepaid = true });
            }
            await db.SaveChangesAsync();
        }

        await using (var db = Db.NewContext())
        {
            var found = await PlayerSearch.FindAsync(db, "AL", 20);
            Assert.Equal(20, found.Count);
            Assert.Equal(new[] { starts, byName }, found.Take(2)); // the nickname that starts with "al", then the name

            var sessions = new SessionsController(db, new EfDeviceRepository(db), null, clock);
            var page = Assert.IsType<SessionPage>(Assert.IsType<OkObjectResult>((await sessions.Search(player: "al")).Result).Value);
            Assert.Equal(3, page.Total); // the 3 sessions of zeta_al: never cut off by the number of matching players
            Assert.All(page.Items, s => Assert.Equal(late, s.UserId));
            var none = Assert.IsType<SessionPage>(Assert.IsType<OkObjectResult>((await sessions.Search(player: "qq")).Result).Value);
            Assert.Equal(0, none.Total);
        }
    }
}

public sealed class SqlitePlayerSearchTests : PlayerSearchTestsBase
{
    public SqlitePlayerSearchTests() : base(() => new SqliteFileDb()) { }

    [Fact] public Task Many_matches() => Many_matching_players_keep_every_session_and_the_best_names_first();
}

public sealed class PostgresPlayerSearchTests : PlayerSearchTestsBase
{
    public PostgresPlayerSearchTests() : base(() => new PostgresDb()) { }

    [PostgresFact] public Task Many_matches() => Many_matching_players_keep_every_session_and_the_best_names_first();
}
