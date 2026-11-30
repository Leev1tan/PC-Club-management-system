using System;
using System.Collections.Generic;
using System.Linq;
using System.Net;
using System.Net.NetworkInformation;
using System.Net.Sockets;
using System.Text;
using System.Threading;
using System.Threading.Tasks;

namespace Cms.Shared.Discovery;

/// <summary>An IPv4 address of a network card that is up, with its subnet mask.</summary>
public sealed class LocalNetwork
{
    public LocalNetwork(IPAddress address, IPAddress mask)
    {
        Address = address;
        Mask = mask;
    }

    public IPAddress Address { get; }
    public IPAddress Mask { get; }
}

/// <summary>A club server that answered the search: its URL and the address the answer came from.</summary>
public sealed class FoundServer
{
    public FoundServer(string url, IPAddress from)
    {
        Url = url;
        From = from;
    }

    public string Url { get; }
    public IPAddress From { get; }
}

/// <summary>
/// The search for the club server on the local network: "CMS_DISCOVER" to UDP port 5082, the server answers
/// "CMS_SERVER:&lt;url&gt;" (Cms.Server/DiscoveryService). Windows sends 255.255.255.255 on one network card only (the
/// card of the best route), and gaming PCs often have VPN or Hyper-V cards: so the search also sends to the broadcast
/// address of each card. Used by the agent and by the setup program; this file is compiled for .NET 8 and for
/// .NET Framework 4.8 (Cms.Setup), so it uses no API that is new in .NET Core.
/// </summary>
public static class LanDiscovery
{
    public const int Port = 5082;
    public const string Request = "CMS_DISCOVER";
    public const string AnswerPrefix = "CMS_SERVER:";

    /// <summary>The URL of an answer, or null when the packet is not an answer with an http or https URL.</summary>
    public static string? ParseAnswer(byte[] buffer, int count)
    {
        string text;
        try { text = Encoding.UTF8.GetString(buffer, 0, count).Trim(); }
        catch (ArgumentException) { return null; }
        if (!text.StartsWith(AnswerPrefix, StringComparison.OrdinalIgnoreCase)) return null;
        var url = text.Substring(AnswerPrefix.Length).Trim();
        if (!Uri.TryCreate(url, UriKind.Absolute, out var uri) || uri.Host.Length == 0) return null;
        if (uri.Scheme != Uri.UriSchemeHttp && uri.Scheme != Uri.UriSchemeHttps) return null;
        return url;
    }

    /// <summary>
    /// 255.255.255.255 first, then the broadcast address of each subnet once. No loopback, no link-local card
    /// (169.254.x.x: no DHCP answer), no /31 or /32 (a VPN or a point-to-point link has no broadcast).
    /// </summary>
    public static IReadOnlyList<IPAddress> BroadcastTargets(IEnumerable<LocalNetwork> networks)
    {
        var targets = new List<IPAddress> { IPAddress.Broadcast };
        foreach (var n in networks)
        {
            if (n.Address.AddressFamily != AddressFamily.InterNetwork || n.Mask.AddressFamily != AddressFamily.InterNetwork) continue;
            var a = n.Address.GetAddressBytes();
            var m = n.Mask.GetAddressBytes();
            if (a[0] == 127 || (a[0] == 169 && a[1] == 254)) continue;
            var prefix = m.Sum(b => CountBits(b));
            if (prefix == 0 || prefix >= 31) continue;
            var b = new byte[4];
            for (var i = 0; i < 4; i++) b[i] = (byte)(a[i] | ~m[i]);
            var target = new IPAddress(b);
            if (!targets.Contains(target)) targets.Add(target);
        }
        return targets;
    }

    /// <summary>The IPv4 addresses of the network cards that are up (no loopback card).</summary>
    public static IReadOnlyList<LocalNetwork> LocalNetworks()
    {
        var list = new List<LocalNetwork>();
        try
        {
            foreach (var nic in NetworkInterface.GetAllNetworkInterfaces())
            {
                if (nic.OperationalStatus != OperationalStatus.Up || nic.NetworkInterfaceType == NetworkInterfaceType.Loopback) continue;
                foreach (var ua in nic.GetIPProperties().UnicastAddresses)
                {
                    if (ua.Address.AddressFamily != AddressFamily.InterNetwork || ua.IPv4Mask == null) continue;
                    list.Add(new LocalNetwork(ua.Address, ua.IPv4Mask));
                }
            }
        }
        catch (NetworkInformationException) { }
        return list;
    }

    /// <summary>
    /// Sends the search to each target (default: BroadcastTargets of LocalNetworks) and collects the answers for
    /// <paramref name="wait"/>. firstOnly: returns at the first answer. Each URL once. A target that cannot be reached
    /// (no route, a card that went down) is skipped. Never throws for a network fault: no answer is an empty list.
    /// </summary>
    public static async Task<IReadOnlyList<FoundServer>> FindAsync(TimeSpan wait, bool firstOnly = false, int port = Port,
        IReadOnlyList<IPAddress>? targets = null, CancellationToken ct = default)
    {
        var found = new List<FoundServer>();
        targets ??= BroadcastTargets(LocalNetworks());
        UdpClient udp;
        try
        {
            udp = new UdpClient(new IPEndPoint(IPAddress.Any, 0)) { EnableBroadcast = true };
        }
        catch (SocketException) { return found; }

        using (udp)
        {
            var request = Encoding.UTF8.GetBytes(Request);
            var sent = 0;
            foreach (var target in targets)
            {
                try
                {
                    await udp.SendAsync(request, request.Length, new IPEndPoint(target, port)).ConfigureAwait(false);
                    sent++;
                }
                catch (SocketException) { }
            }
            if (sent == 0) return found;

            var deadline = DateTime.UtcNow + wait;
            using var stop = CancellationTokenSource.CreateLinkedTokenSource(ct);
            var stopped = Task.Delay(Timeout.Infinite, stop.Token);
            try
            {
                while (true)
                {
                    var left = deadline - DateTime.UtcNow;
                    if (left <= TimeSpan.Zero || ct.IsCancellationRequested) break;
                    var receive = udp.ReceiveAsync();
                    var first = await Task.WhenAny(receive, Task.Delay(left), stopped).ConfigureAwait(false);
                    if (first != receive)
                    {
                        Observe(receive);
                        break;
                    }
                    UdpReceiveResult result;
                    try { result = await receive.ConfigureAwait(false); }
                    catch (SocketException) { continue; } // for example "connection reset" (ICMP port unreachable) on Windows
                    var url = ParseAnswer(result.Buffer, result.Buffer.Length);
                    if (url == null || found.Any(f => string.Equals(f.Url, url, StringComparison.OrdinalIgnoreCase))) continue;
                    found.Add(new FoundServer(url, result.RemoteEndPoint.Address));
                    if (firstOnly) break;
                }
            }
            finally
            {
                stop.Cancel();
            }
        }
        return found;
    }

    private static int CountBits(byte b)
    {
        var n = 0;
        for (; b != 0; b >>= 1) n += b & 1;
        return n;
    }

    /// <summary>The receive that lost the race ends with an error when the socket closes: observe it, so it is not unobserved.</summary>
    private static void Observe(Task task) => task.ContinueWith(t => _ = t.Exception, TaskContinuationOptions.OnlyOnFaulted | TaskContinuationOptions.ExecuteSynchronously);
}
