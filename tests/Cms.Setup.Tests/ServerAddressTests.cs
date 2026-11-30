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
}
