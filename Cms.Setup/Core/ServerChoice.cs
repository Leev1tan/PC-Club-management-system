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

    public static bool UsesSearch(string url, string? found, string? enrollmentCode) =>
        found != null && string.IsNullOrWhiteSpace(enrollmentCode) && ServerAddress.Same(url, found);

    /// <summary>
    /// True when an enrollment code would go to an address that came from the search. Anybody on the network can answer the
    /// search (a player PC too), and the code lets a device in without approval: the window asks staff to confirm the
    /// address first (security review 2026-11-30).
    /// </summary>
    public static bool CodeNeedsConfirmation(string url, string? found, string? enrollmentCode) =>
        found != null && !string.IsNullOrWhiteSpace(enrollmentCode) && ServerAddress.Same(url, found);
}
