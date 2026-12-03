using Cms.Setup.Core;
using Xunit;

namespace Cms.Setup.Tests;

/// <summary>Core/FormRefusal: the red text next to the main button of the PC setup goes when the address or the code changes.</summary>
public class FormRefusalTests
{
    private const string Local = "http://127.0.0.1:5081";
    private const string Server = "http://10.77.78.20:5081";

    [Fact]
    public void The_local_address_refusal_goes_when_a_network_address_is_typed()
    {
        // Windows test 2026-12-03, defect 2: http://127.0.0.1:5081, Update, then http://10.77.78.20:5081 and Check: the red
        // local-address text stayed next to the green "Found on this network"
        var refusal = new FormRefusal();
        Assert.Equal(ServerAddress.LocalAddressError, refusal.Refuse(ServerAddress.LocalAddressError, Local, ""));
        Assert.False(refusal.ClearIfStale(Local, ""));
        Assert.Equal(ServerAddress.LocalAddressError, refusal.Text);

        Assert.True(refusal.ClearIfStale(Server, ""));
        Assert.Equal("", refusal.Text);
        Assert.False(refusal.ClearIfStale("http://10.77.78.21:5081", "")); // nothing is left to remove
    }

    [Theory]
    [InlineData(ServerAddress.LocalAddressError)]
    [InlineData(CodeCheck.RefusedText)]
    public void An_edit_that_gives_the_same_address_and_code_keeps_the_refusal(string text)
    {
        // The ruling of LOW 5 (Windows test 2026-12-01): the next press gives the same answer
        var refusal = new FormRefusal();
        refusal.Refuse(text, Server, "code-1");
        Assert.False(refusal.ClearIfStale("10.77.78.20:5081", " code-1 "));
        Assert.Equal(text, refusal.Text);
    }

    [Theory]
    [InlineData(ServerAddress.LocalAddressError)]
    [InlineData(CodeCheck.RefusedText)]
    public void An_edit_of_the_address_or_the_code_removes_the_refusal(string text)
    {
        var refusal = new FormRefusal();
        refusal.Refuse(text, Server, "code-1");
        Assert.True(refusal.ClearIfStale("http://10.77.78.20:5080", "code-1")); // another address
        Assert.Equal("", refusal.Text);

        refusal.Refuse(text, Server, "code-1");
        Assert.True(refusal.ClearIfStale(Server, "code-2")); // another code
        Assert.Equal("", refusal.Text);

        refusal.Refuse(text, Server, null);
        Assert.True(refusal.ClearIfStale("", "")); // the address field is empty
        Assert.Equal("", refusal.Text);
    }

    [Fact]
    public void A_new_press_starts_without_a_refusal()
    {
        var refusal = new FormRefusal();
        refusal.Refuse(ServerAddress.LocalAddressError, Local, null);
        refusal.Reset();
        Assert.Equal("", refusal.Text);
        Assert.False(refusal.ClearIfStale(Server, ""));
    }
}
