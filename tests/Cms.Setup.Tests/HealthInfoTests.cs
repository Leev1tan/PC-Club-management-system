using Cms.Setup.Core;
using Xunit;

namespace Cms.Setup.Tests;

/// <summary>The setup checks a found or typed address with GET /health of the club server (Cms.Server/Program.cs).</summary>
public class HealthInfoTests
{
    [Fact]
    public void The_health_answer_of_the_club_server_is_read()
    {
        var info = HealthInfo.Parse("{\"status\":\"healthy\",\"timestamp\":\"2026-11-30T10:00:00+00:00\",\"version\":\"1.0.0.0\",\"demoMode\":false}");

        Assert.NotNull(info);
        Assert.True(info!.IsHealthy);
        Assert.Equal("1.0.0", info.DisplayVersion);
        Assert.False(info.DemoMode);
    }

    [Fact]
    public void A_demo_server_is_marked()
    {
        var info = HealthInfo.Parse("{\"status\":\"healthy\",\"version\":\"1.2.3.4\",\"demoMode\":true}");

        Assert.True(info!.DemoMode);
        Assert.Equal("1.2.3.4", info.DisplayVersion);
    }

    [Theory]
    [InlineData("<html><body>router login</body></html>")]
    [InlineData("{\"ok\":true}")]
    [InlineData("")]
    [InlineData("[1,2]")]
    public void Another_web_server_is_not_a_club_server(string body)
    {
        Assert.Null(HealthInfo.Parse(body));
    }
}
