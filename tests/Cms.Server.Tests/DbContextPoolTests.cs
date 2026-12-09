using Cms.Server.Billing;
using Cms.Server.Data;
using Cms.Server.Devices;
using Microsoft.Extensions.DependencyInjection;
using Xunit;

namespace Cms.Server.Tests;

/// <summary>
/// The server takes its CmsDbContext from a pool (Program.cs). One instance serves many requests, so the state of
/// CmsDbContext (shift check, cached currency, agent hot path changes) must never pass from one request to the next.
/// </summary>
public sealed class DbContextPoolTests : ApiTestBase, IClassFixture<CmsFactory>
{
    public DbContextPoolTests(CmsFactory factory) : base(factory) { }

    [Fact]
    public async Task A_context_from_the_pool_starts_every_request_clean()
    {
        _ = _factory.CreateClient(); // start the server
        var shift = _factory.Services.GetRequiredService<ShiftOptions>();
        var dirtied = new HashSet<CmsDbContext>(ReferenceEqualityComparer.Instance);
        var reused = 0;
        for (var i = 0; i < 60; i++)
        {
            using var scope = _factory.Services.CreateScope();
            var db = scope.ServiceProvider.GetRequiredService<CmsDbContext>();
            if (dirtied.Contains(db)) reused++;

            Assert.False(db.SkipShiftCheck);
            Assert.Null(db.HotPathSaving);
            Assert.Null(db.HotPathAtCommit);
            Assert.Equal(shift.RequireOpenShift, db.RequireOpenShift);
            Assert.Equal(ClubCurrency.Uah.Code, (await db.CurrencyAsync()).Code); // read from the database, not left over

            // What one request can leave behind
            db.SkipShiftCheck = true;
            db.SetCurrency(ClubCurrency.Pln);
            db.HotPathSaving = new AgentHotPath.Changes();
            db.HotPathAtCommit = new AgentHotPath.Changes();
            dirtied.Add(db);
        }
        Assert.True(reused > 0, "the pool never gave an instance back: the test proves nothing");
    }
}
