using Cms.Setup.Core;
using Xunit;

namespace Cms.Setup.Tests;

/// <summary>
/// The addresses that answered a search in this run of the setup. An enrollment code for any of them needs the
/// confirmation of staff, whatever happened to the field in between. Security reviews 2026-11-30: (1) "Search again" found
/// nothing, the window forgot the found address, and the code went to the searched text without the confirmation;
/// (2) after that fix any edit (one character and back, a "/") cleared the mark. The rule now compares the content.
/// </summary>
public class AddressOriginTests
{
    [Fact]
    public void A_searched_address_needs_the_confirmation_also_after_an_empty_search()
    {
        var origin = new AddressOrigin();
        origin.Remember("http://192.168.1.66:5081", "192.168.1.66");

        Assert.True(origin.CodeNeedsConfirmation("http://192.168.1.66:5081", "code"));
        Assert.Equal("192.168.1.66", origin.AnsweredFrom("http://192.168.1.66:5081"));
    }

    [Theory]
    [InlineData("http://192.168.1.66:5081/")]
    [InlineData("192.168.1.66")]
    [InlineData("HTTP://192.168.1.66:5081")]
    public void Another_spelling_of_a_searched_address_needs_it_too(string typed)
    {
        var origin = new AddressOrigin();
        origin.Remember("http://192.168.1.66:5081", "192.168.1.66");

        Assert.True(origin.CodeNeedsConfirmation(typed, "code"));
    }

    [Fact]
    public void Every_search_of_the_run_counts()
    {
        var origin = new AddressOrigin();
        origin.Remember("http://192.168.1.66:5081", "192.168.1.66");
        origin.Remember("http://192.168.1.10:5081", "192.168.1.10");

        Assert.True(origin.CodeNeedsConfirmation("http://192.168.1.66:5081", "code"));
        Assert.True(origin.CodeNeedsConfirmation("http://192.168.1.10:5081", "code"));
    }

    [Fact]
    public void A_typed_address_that_no_search_gave_needs_none()
    {
        var origin = new AddressOrigin();
        origin.Remember("http://192.168.1.66:5081", "192.168.1.66");

        Assert.False(origin.CodeNeedsConfirmation("http://10.0.0.5:5081", "code"));
        Assert.Equal("", origin.AnsweredFrom("http://10.0.0.5:5081"));
    }

    [Fact]
    public void No_code_needs_no_confirmation()
    {
        var origin = new AddressOrigin();
        origin.Remember("http://192.168.1.66:5081", "192.168.1.66");

        Assert.False(origin.CodeNeedsConfirmation("http://192.168.1.66:5081", " "));
        Assert.False(origin.CodeNeedsConfirmation("http://192.168.1.66:5081", null));
    }
}
