using System;

namespace Cms.Setup.Core;

/// <summary>
/// The address field of the PC setup. Staff type "192.168.1.10", "club-server:6000" or a full URL; the agent needs
/// "http://host:port". Without a port an http address gets the port of the club server (5081); https keeps its own
/// default. No user name, query or fragment. Compiled for .NET Framework 4.8 (the setup) and .NET 8 (the tests).
/// </summary>
public static class ServerAddress
{
    public const int DefaultPort = 5081;

    public static bool TryNormalize(string? input, out string url, out string error)
    {
        url = "";
        var text = (input ?? "").Trim();
        if (text.Length == 0)
        {
            error = "Type the address of the club server, for example 192.168.1.10.";
            return false;
        }
        if (text.IndexOf("://", StringComparison.Ordinal) < 0) text = "http://" + text;

        if (!Uri.TryCreate(text, UriKind.Absolute, out var uri) || uri.Host.Length == 0 ||
            (uri.Scheme != Uri.UriSchemeHttp && uri.Scheme != Uri.UriSchemeHttps))
        {
            error = "This is not a server address. Type an address like 192.168.1.10 or http://club-server:5081.";
            return false;
        }
        if (uri.UserInfo.Length > 0 || uri.Query.Length > 0 || uri.Fragment.Length > 0)
        {
            error = "Type only the server address, without a user name, '?' or '#'.";
            return false;
        }

        var port = uri.Port;
        var explicitPort = HasExplicitPort(text);
        if (!explicitPort && uri.Scheme == Uri.UriSchemeHttp) port = DefaultPort;
        var showPort = explicitPort || uri.Scheme == Uri.UriSchemeHttp;
        var path = uri.AbsolutePath.TrimEnd('/');

        url = uri.Scheme + "://" + uri.Host + (showPort ? ":" + port : "") + path;
        error = "";
        return true;
    }

    /// <summary>True when both texts give the same normalised address.</summary>
    public static bool Same(string? a, string? b) =>
        TryNormalize(a, out var x, out _) && TryNormalize(b, out var y, out _) && string.Equals(x, y, StringComparison.OrdinalIgnoreCase);

    /// <summary>"http://[fe80::1]:6000/x" and "http://srv:80" have a port; "http://srv" and "http://[fe80::1]" have none.</summary>
    private static bool HasExplicitPort(string url)
    {
        var start = url.IndexOf("://", StringComparison.Ordinal) + 3;
        var end = url.IndexOfAny(new[] { '/', '?', '#' }, start);
        var authority = end < 0 ? url.Substring(start) : url.Substring(start, end - start);
        var at = authority.LastIndexOf('@');
        if (at >= 0) authority = authority.Substring(at + 1);
        if (authority.StartsWith("[", StringComparison.Ordinal)) return authority.IndexOf("]:", StringComparison.Ordinal) >= 0;
        return authority.IndexOf(':') >= 0;
    }
}
