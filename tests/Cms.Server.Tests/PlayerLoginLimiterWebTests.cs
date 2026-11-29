using Cms.Server.Devices;
using Xunit;

namespace Cms.Server.Tests;

/// <summary>The counters of the player page (/player) beside the lock-screen counters (security review 2026-11-29).</summary>
public class PlayerLoginLimiterWebTests
{
    private static readonly DateTimeOffset T0 = new(2026, 11, 30, 10, 0, 0, TimeSpan.Zero);

    [Fact]
    public void Failures_on_the_page_lock_the_page_but_never_the_lock_screens()
    {
        var limiter = new PlayerLoginLimiter();
        var pc = Guid.NewGuid();
        for (var i = 0; i < PlayerLoginLimiter.AccountMaxFailures; i++) limiter.RecordAccountFailure("Olena", T0);

        Assert.NotNull(limiter.LockedForAccount("olena", T0));
        Assert.Null(limiter.LockedFor(pc, "olena", T0));
    }

    [Fact]
    public void A_lockout_on_the_lock_screens_also_locks_the_page()
    {
        var limiter = new PlayerLoginLimiter();
        var pc = Guid.NewGuid();
        for (var i = 0; i < PlayerLoginLimiter.AccountMaxFailures; i++) limiter.RecordFailure(pc, "taras", T0);

        Assert.NotNull(limiter.LockedForAccount("Taras", T0));
    }

    [Fact]
    public void Staff_see_and_clear_a_lockout_of_the_page()
    {
        var limiter = new PlayerLoginLimiter();
        for (var i = 0; i < PlayerLoginLimiter.AccountMaxFailures; i++) limiter.RecordAccountFailure("olena", T0);

        Assert.Contains(limiter.LockedAccounts(T0), a => a.Name == "olena");
        Assert.Equal("olena", limiter.ClearAccount("olena", null, T0));
        Assert.Null(limiter.LockedForAccount("olena", T0));
    }

    [Fact]
    public void Many_failures_on_the_page_from_anywhere_pause_the_page_for_a_minute()
    {
        var limiter = new PlayerLoginLimiter();
        for (var i = 0; i < PlayerLoginLimiter.WebMaxFailuresPerMinute - 1; i++) limiter.RecordAccountFailure("name" + i, T0);
        Assert.Null(limiter.WebBusyFor(T0));

        limiter.RecordAccountFailure("one-more", T0.AddSeconds(30));

        Assert.NotNull(limiter.WebBusyFor(T0.AddSeconds(30)));
        Assert.Null(limiter.LockedFor(Guid.NewGuid(), "name1", T0.AddSeconds(30))); // the PCs are not paused
        Assert.Null(limiter.WebBusyFor(T0.AddSeconds(30) + PlayerLoginLimiter.WebBusyPause));
    }
}
