using Cms.Server.Billing;
using Cms.Server.Data;
using Cms.Server.Demo;
using Cms.Server.Repositories;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging.Abstractions;
using Xunit;

namespace Cms.Server.Tests;

/// <summary>
/// The public demo on a slow k3s node (2026-11-30): the startup reset took 35 s there and threw three times in a row; the
/// unhandled exception ended the server process (exit 139) and the rollout failed. A failed reset must not stop the server.
/// </summary>
public sealed class DemoStartupTests : IDisposable
{
    private readonly TestDb _testDb = new();

    public void Dispose() => _testDb.Dispose();

    private DemoResetter Resetter(ServiceProvider provider, DemoState state) =>
        new(provider.GetRequiredService<IServiceScopeFactory>(), new DemoOptions { Enabled = true, ResetInterval = TimeSpan.FromHours(6) }, state,
            new DemoSimulator(NullLogger<DemoSimulator>.Instance, new DeviceRuntimeState(), new Random(7)), new DeviceRuntimeState(),
            NullLogger<DemoResetter>.Instance, ClubClock.System());

    private ServiceProvider Services()
    {
        var services = new ServiceCollection();
        services.AddScoped(_ => _testDb.NewContext());
        return services.BuildServiceProvider();
    }

    private async Task BreakTheSeedAsync()
    {
        await using var db = _testDb.NewContext();
        await db.Database.ExecuteSqlRawAsync("CREATE TRIGGER fail_seed BEFORE INSERT ON \"Devices\" BEGIN SELECT RAISE(ABORT, 'boom'); END;");
    }

    [Fact]
    public async Task A_failed_startup_reset_keeps_the_server_running_and_tries_again_in_a_minute()
    {
        await BreakTheSeedAsync();
        using var provider = Services();
        var state = new DemoState();
        var before = DateTimeOffset.UtcNow;

        Assert.False(await Resetter(provider, state).ResetOnStartupAsync());

        Assert.Null(state.LastResetUtc);
        Assert.InRange(state.NextResetUtc!.Value, before + DemoResetter.RetryAfterFailure, DateTimeOffset.UtcNow + DemoResetter.RetryAfterFailure);
    }

    [Fact]
    public async Task A_failed_periodic_reset_waits_a_minute_instead_of_every_second()
    {
        using var provider = Services();
        var state = new DemoState();
        var resetter = Resetter(provider, state);
        Assert.True(await resetter.ResetOnStartupAsync());
        await BreakTheSeedAsync();
        var before = DateTimeOffset.UtcNow;

        await using var db = _testDb.NewContext();
        Assert.False(await resetter.TryResetAsync(db));

        Assert.InRange(state.NextResetUtc!.Value, before + DemoResetter.RetryAfterFailure, DateTimeOffset.UtcNow + DemoResetter.RetryAfterFailure);
    }

    [Fact]
    public async Task The_reset_gives_each_database_command_two_minutes()
    {
        using var provider = Services();
        var resetter = Resetter(provider, new DemoState());
        await using var db = _testDb.NewContext();

        Assert.True(await resetter.TryResetAsync(db));

        Assert.Equal(120, db.Database.GetCommandTimeout());
    }

    [Fact]
    public async Task A_database_with_real_data_is_still_refused()
    {
        await using (var db = _testDb.NewContext())
        {
            db.Zones.Add(new ZoneEntity { Id = Guid.NewGuid(), Name = "Real zone" });
            await db.SaveChangesAsync();
        }
        using var provider = Services();

        await Assert.ThrowsAsync<InvalidOperationException>(() => Resetter(provider, new DemoState()).ResetOnStartupAsync());
    }
}
