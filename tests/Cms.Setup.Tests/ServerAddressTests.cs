using Cms.Setup.Core;
using Xunit;

namespace Cms.Setup.Tests;

/// <summary>The address field of the PC setup: what staff type becomes the URL that the agent uses.</summary>
public class ServerAddressTests
{
    [Theory]
    [InlineData("192.168.1.10", "http://192.168.1.10:5081")]
    [InlineData("  192.168.1.10:6000 ", "http://192.168.1.10:6000")]
    [InlineData("club-server", "http://club-server:5081")]
    [InlineData("http://Club-Server", "http://club-server:5081")]
    [InlineData("http://club-server:80", "http://club-server:80")]
    [InlineData("https://club.example.com", "https://club.example.com")]
    [InlineData("https://club.example.com:8443/", "https://club.example.com:8443")]
    [InlineData("http://192.168.1.10:5081/", "http://192.168.1.10:5081")]
    [InlineData("http://srv:5081/club/", "http://srv:5081/club")]
    [InlineData("[fe80::1]", "http://[fe80::1]:5081")]
    [InlineData("http://[fe80::1]:6000", "http://[fe80::1]:6000")]
    public void A_valid_address_becomes_a_url_with_the_server_port(string input, string expected)
    {
        Assert.True(ServerAddress.TryNormalize(input, out var url, out var error), error);
        Assert.Equal(expected, url);
    }

    [Theory]
    [InlineData(null)]
    [InlineData("")]
    [InlineData("   ")]
    [InlineData("ftp://club-server")]
    [InlineData("http://user:secret@club-server")]
    [InlineData("http://club-server:5081/?a=1")]
    [InlineData("http://club-server:5081/#top")]
    [InlineData("club server")]
    [InlineData("http://club-server:99999")]
    [InlineData("http://")]
    public void A_bad_address_is_refused_with_a_message(string? input)
    {
        Assert.False(ServerAddress.TryNormalize(input, out var url, out var error));
        Assert.Equal("", url);
        Assert.False(string.IsNullOrWhiteSpace(error));
    }

    [Fact]
    public void Two_spellings_of_the_same_server_are_the_same_address()
    {
        Assert.True(ServerAddress.Same("http://192.168.1.10:5081/", "192.168.1.10"));
        Assert.False(ServerAddress.Same("http://192.168.1.10:5081", "http://192.168.1.11:5081"));
        Assert.False(ServerAddress.Same(null, "http://192.168.1.10:5081"));
    }
    [Theory]
    [InlineData("http://127.0.0.1:8099")]
    [InlineData("http://localhost:5081")]
    [InlineData("http://LocalHost:5081")]
    [InlineData("http://127.0.0.2:5081")]
    [InlineData("http://[::1]:5081")]
    [InlineData("http://club.localhost:5081")]
    [InlineData("http://srv:5081/127.0.0.1")]
    public void A_local_address_is_one_that_the_agent_cannot_use(string url)
    {
        // The agent ignores a server URL with "localhost" or "127.0.0.1" and searches the network (Worker.cs
        // IsExplicitServerUrl); any loopback address reaches only this PC (Windows test 2026-12-01, LOW 2)
        Assert.True(ServerAddress.IsLocal(url));
    }

    [Theory]
    [InlineData("http://192.168.1.10:5081")]
    [InlineData("http://club-server:5081")]
    [InlineData("http://[fe80::1]:5081")]
    [InlineData("")]
    [InlineData(null)]
    public void A_network_address_is_not_local(string? url) => Assert.False(ServerAddress.IsLocal(url));

    [Fact]
    public void The_local_address_error_says_what_the_agent_does_and_what_to_type()
    {
        Assert.Contains("searches the network", ServerAddress.LocalAddressError);
        Assert.Contains("network address of the server PC", ServerAddress.LocalAddressError);
    }
}
