namespace Cms.Setup.Core;

/// <summary>
/// Where the text of the address field of the PC setup came from. The text counts as "from the search" from the moment
/// the search puts it there until staff edit the field; an earlier install's address is not from the search. A later
/// search that finds nothing does not change it (security review 2026-11-30: the window cleared its found address then,
/// the field kept the text, and an enrollment code went to it without the confirmation).
/// </summary>
public sealed class AddressOrigin
{
    /// <summary>The URL that the search put into the field, or null.</summary>
    public string? SearchUrl { get; private set; }

    /// <summary>The address of the PC that answered the search for SearchUrl ("" when none).</summary>
    public string SearchFrom { get; private set; } = "";

    public void FromSearch(string url, string from)
    {
        SearchUrl = url;
        SearchFrom = from ?? "";
    }

    public void FromEarlierInstall() => Clear();

    public void EditedByStaff() => Clear();

    /// <summary>An enrollment code for the address in the field needs the confirmation of staff (ServerChoice).</summary>
    public bool CodeNeedsConfirmation(string url, string? enrollmentCode) =>
        ServerChoice.CodeNeedsConfirmation(url, SearchUrl, enrollmentCode);

    private void Clear()
    {
        SearchUrl = null;
        SearchFrom = "";
    }
}
