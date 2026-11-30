using Cms.Setup.Core;
using Xunit;

namespace Cms.Setup.Tests;

/// <summary>
/// Search mode or a fixed address: a server found by the search and not changed, without an enrollment code, keeps the PC in
/// search mode (the agent follows the server when its address changes). A typed address or an enrollment code gives a
/// fixed address (the agent sends the code only to a fixed address: Cms.Agent.Service/Worker.cs).
/// </summary>
public class ServerChoiceTests
{
    [Fact]
    public void A_found_server_without_a_code_keeps_search_mode()
    {
        Assert.Null(ServerChoice.ScriptServerUrl("http://192.168.1.10:5081", found: "http://192.168.1.10:5081", enrollmentCode: null));
        Assert.Null(ServerChoice.ScriptServerUrl("http://192.168.1.10:5081", found: "http://192.168.1.10:5081/", enrollmentCode: "  "));
        Assert.True(ServerChoice.UsesSearch("http://192.168.1.10:5081", "http://192.168.1.10:5081", null));
    }

    [Fact]
    public void A_found_server_with_a_code_becomes_a_fixed_address()
    {
        Assert.Equal("http://192.168.1.10:5081", ServerChoice.ScriptServerUrl("http://192.168.1.10:5081", "http://192.168.1.10:5081", "code"));
    }

    [Fact]
    public void A_typed_address_is_fixed()
    {
        Assert.Equal("http://10.0.0.5:5081", ServerChoice.ScriptServerUrl("http://10.0.0.5:5081", found: "http://192.168.1.10:5081", enrollmentCode: null));
        Assert.Equal("http://10.0.0.5:5081", ServerChoice.ScriptServerUrl("http://10.0.0.5:5081", found: null, enrollmentCode: null));
        Assert.False(ServerChoice.UsesSearch("http://10.0.0.5:5081", null, null));
    }

    [Fact]
    public void A_code_for_a_found_address_needs_a_confirmation()
    {
        // Anybody on the network can answer the search (a player PC too): the code must not go to a found address silently
        Assert.True(ServerChoice.CodeNeedsConfirmation("http://192.168.1.10:5081", found: "http://192.168.1.10:5081/", enrollmentCode: "code"));
    }

    [Fact]
    public void No_confirmation_without_a_code_or_for_a_typed_address()
    {
        Assert.False(ServerChoice.CodeNeedsConfirmation("http://192.168.1.10:5081", "http://192.168.1.10:5081", null));
        Assert.False(ServerChoice.CodeNeedsConfirmation("http://192.168.1.10:5081", "http://192.168.1.10:5081", "  "));
        Assert.False(ServerChoice.CodeNeedsConfirmation("http://10.0.0.5:5081", "http://192.168.1.10:5081", "code"));
        Assert.False(ServerChoice.CodeNeedsConfirmation("http://10.0.0.5:5081", null, "code"));
    }
}
