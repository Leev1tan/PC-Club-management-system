using Cms.Setup.Core;
using Xunit;

namespace Cms.Setup.Tests;

/// <summary>
/// Where the text of the address field came from. Security review 2026-11-30: a first search filled the field, "Search
/// again" found nothing and cleared the found address, the field kept the text, and a code then went to it without the
/// confirmation. The text counts as "from the search" until staff edit the field.
/// </summary>
public class AddressOriginTests
{
    [Fact]
    public void A_searched_address_needs_the_confirmation_also_after_an_empty_search()
    {
        var origin = new AddressOrigin();
        origin.FromSearch("http://192.168.1.66:5081", "192.168.1.66");
        // "Search again" finds nothing: the window does not touch the field or the origin

        Assert.True(origin.CodeNeedsConfirmation("http://192.168.1.66:5081", "code"));
        Assert.Equal("192.168.1.66", origin.SearchFrom);
    }

    [Fact]
    public void An_address_that_staff_edit_or_that_an_earlier_install_gave_needs_none()
    {
        var origin = new AddressOrigin();
        origin.FromSearch("http://192.168.1.66:5081", "192.168.1.66");
        origin.EditedByStaff();
        Assert.False(origin.CodeNeedsConfirmation("http://192.168.1.66:5081", "code"));

        origin.FromSearch("http://192.168.1.66:5081", "192.168.1.66");
        origin.FromEarlierInstall();
        Assert.False(origin.CodeNeedsConfirmation("http://192.168.1.66:5081", "code"));
        Assert.Equal("", origin.SearchFrom);
    }

    [Fact]
    public void No_code_needs_no_confirmation()
    {
        var origin = new AddressOrigin();
        origin.FromSearch("http://192.168.1.66:5081", "192.168.1.66");

        Assert.False(origin.CodeNeedsConfirmation("http://192.168.1.66:5081", " "));
    }
}
