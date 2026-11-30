using System;
using System.Collections.Generic;
using System.Linq;

namespace Cms.Setup.Core;

/// <summary>
/// The hosts that answered a search in this run of the PC setup. Any PC on the network can answer the search (a player PC
/// too), and the enrollment code lets a device in without approval: a code for an address whose HOST is the host of an
/// answer, or the PC that sent an answer, needs the confirmation of staff. The host decides where the code goes, so the
/// scheme, the port and the path do not matter. Security reviews 2026-11-30: an empty later search, then any edit of the
/// field, then an answer with a path ("/x", removed by staff) avoided the confirmation in earlier versions.
/// </summary>
public sealed class AddressOrigin
{
    private sealed class Answer
    {
        public Answer(string urlHost, string from)
        {
            UrlHost = urlHost;
            From = from;
        }

        public string UrlHost { get; }
        public string From { get; }
        public bool Matches(string host) =>
            string.Equals(host, UrlHost, StringComparison.OrdinalIgnoreCase) || string.Equals(host, From, StringComparison.OrdinalIgnoreCase);
    }

    private readonly List<Answer> _answered = new();

    public void Remember(string url, string from)
    {
        var host = Host(url);
        var pc = (from ?? "").Trim().Trim('[', ']');
        if (host.Length > 0 || pc.Length > 0) _answered.Add(new Answer(host, pc));
    }

    /// <summary>The PC that answered the search for the host of this address, or "".</summary>
    public string AnsweredFrom(string url)
    {
        var host = Host(url);
        return host.Length == 0 ? "" : _answered.FirstOrDefault(a => a.Matches(host))?.From ?? "";
    }

    public bool CodeNeedsConfirmation(string url, string? enrollmentCode)
    {
        if (string.IsNullOrWhiteSpace(enrollmentCode)) return false;
        var host = Host(url);
        return host.Length > 0 && _answered.Any(a => a.Matches(host));
    }

    /// <summary>The host as the agent will use it: from the normalised address (the same parser), without IPv6 brackets.</summary>
    private static string Host(string? url) =>
        ServerAddress.TryNormalize(url, out var normal, out _) ? new Uri(normal).Host.Trim('[', ']') : "";
}
