namespace Cms.Setup.Core;

/// <summary>
/// Search mode or a fixed server address for the agent. A server that the search found, unchanged, without an enrollment
/// code: search mode (-AutoDiscovery), so the PC follows the server when the server gets a new address (the agent searches
/// again after a connection error). A typed address, or an enrollment code: that fixed address (-ServerUrl). The agent
/// sends the enrollment code only to a fixed address, never to a server found by the search (anybody on the network can
/// answer a search).
/// </summary>
public static class ServerChoice
{
    /// <summary>The address for install-client.ps1 -ServerUrl, or null for -AutoDiscovery. <paramref name="url"/> is normalised.</summary>
    public static string? ScriptServerUrl(string url, string? found, string? enrollmentCode) =>
        UsesSearch(url, found, enrollmentCode) ? null : url;

    /// <summary>
    /// The error when the agent would get a fixed address that it cannot use (ServerAddress.IsLocal), else null. Search
    /// mode does not use the address, so a found local address without a code is no error.
    /// </summary>
    public static string? FixedAddressError(string url, string? found, string? enrollmentCode) =>
        ScriptServerUrl(url, found, enrollmentCode) is string fixedUrl && ServerAddress.IsLocal(fixedUrl) ? ServerAddress.LocalAddressError : null;

    public static bool UsesSearch(string url, string? found, string? enrollmentCode) =>
        found != null && string.IsNullOrWhiteSpace(enrollmentCode) && ServerAddress.Same(url, found);

    /// <summary>
    /// True when an enrollment code would go to an address that came from the search. Anybody on the network can answer the
    /// search (a player PC too), and the code lets a device in without approval: the window asks staff to confirm the
    /// address first (security review 2026-11-30).
    /// </summary>
    public static bool CodeNeedsConfirmation(string url, string? found, string? enrollmentCode) =>
        found != null && !string.IsNullOrWhiteSpace(enrollmentCode) && ServerAddress.Same(url, found);

    /// <summary>
    /// The hint under the address field. With a code and a typed address it states the design limit of Core/CodeCheck before
    /// the click: a server that cannot prove the code gets it with no question (Windows test 2026-12-01, LOW 1).
    /// </summary>
    /// <param name="codeNeedsConfirmation">The address answered a search in this run (Core/AddressOrigin), and there is a code.</param>
    public static string Hint(bool usesSearch, bool hasCode, bool codeNeedsConfirmation)
    {
        if (usesSearch) return "This PC finds the server by itself, also when the server gets a new address.";
        if (!hasCode) return "This PC always uses this address.";
        return codeNeedsConfirmation
            ? "With an enrollment code, this PC always uses this address. The code goes there only when the server proves that it knows the code, or after your confirmation."
            : "With an enrollment code, this PC always uses this address. The code goes there when the server proves that it knows the code. " +
              "A server that cannot prove it (an older server) gets the code without a question, because you typed the address. " +
              "Type only the address of your club server.";
    }
}
