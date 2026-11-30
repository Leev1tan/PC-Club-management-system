using System.Collections.Generic;
using System.Linq;

namespace Cms.Setup.Core;

/// <summary>
/// The addresses that answered a search in this run of the PC setup, with the PC that answered. Any PC on the network can
/// answer the search (a player PC too), and the enrollment code lets a device in without approval: a code for an address
/// that equals one of them, in any spelling, needs the confirmation of staff. The rule compares the content, not the
/// history of the field (security reviews 2026-11-30: an empty later search, then any edit of the field, removed the
/// confirmation in earlier versions).
/// </summary>
public sealed class AddressOrigin
{
    private readonly List<KeyValuePair<string, string>> _answered = new(); // url, the address of the PC that answered

    public void Remember(string url, string from)
    {
        if (!_answered.Any(a => ServerAddress.Same(a.Key, url))) _answered.Add(new KeyValuePair<string, string>(url, from ?? ""));
    }

    /// <summary>The PC that answered the search with this address, or "".</summary>
    public string AnsweredFrom(string url) => _answered.FirstOrDefault(a => ServerAddress.Same(a.Key, url)).Value ?? "";

    public bool CodeNeedsConfirmation(string url, string? enrollmentCode) =>
        !string.IsNullOrWhiteSpace(enrollmentCode) && _answered.Any(a => ServerAddress.Same(a.Key, url));
}
