using System.Diagnostics;
using System.Net;
using System.Net.Sockets;
using System.Text;
using Cms.Shared.Discovery;
using Xunit;

namespace Cms.Setup.Tests;

/// <summary>
/// The search for the club server (UDP "CMS_DISCOVER", answer "CMS_SERVER:url"; server side: Cms.Server/DiscoveryService).
/// Windows sends 255.255.255.255 on one network card only, so the search also sends to the broadcast address of each card.
/// </summary>
public class LanDiscoveryTests
{
    [Theory]
    [InlineData("CMS_SERVER:http://192.168.1.10:5081", "http://192.168.1.10:5081")]
    [InlineData("CMS_SERVER:http://192.168.1.10:5081\r\n", "http://192.168.1.10:5081")]
    [InlineData("cms_server:http://srv:5081", "http://srv:5081")]
    [InlineData("CMS_SERVER:https://club.example.com", "https://club.example.com")]
    public void The_answer_of_a_server_gives_its_url(string answer, string expected)
    {
        var bytes = Encoding.UTF8.GetBytes(answer);
        Assert.Equal(expected, LanDiscovery.ParseAnswer(bytes, bytes.Length));
    }

    [Theory]
    [InlineData("CMS_SERVER:")]
    [InlineData("CMS_SERVER:ftp://srv")]
    [InlineData("CMS_SERVER:not a url")]
    [InlineData("CMS_DISCOVER")]
    [InlineData("HELLO")]
    public void Another_packet_is_not_an_answer(string answer)
    {
        var bytes = Encoding.UTF8.GetBytes(answer);
        Assert.Null(LanDiscovery.ParseAnswer(bytes, bytes.Length));
    }

    [Fact]
    public void The_search_goes_to_all_networks_and_to_each_card_subnet()
    {
        var networks = new[]
        {
            new LocalNetwork(IPAddress.Parse("192.168.1.10"), IPAddress.Parse("255.255.255.0")),
            new LocalNetwork(IPAddress.Parse("10.0.5.7"), IPAddress.Parse("255.255.0.0")),
            new LocalNetwork(IPAddress.Parse("127.0.0.1"), IPAddress.Parse("255.0.0.0")),       // loopback: no
            new LocalNetwork(IPAddress.Parse("169.254.3.4"), IPAddress.Parse("255.255.0.0")),   // no DHCP answer: no
            new LocalNetwork(IPAddress.Parse("172.16.0.2"), IPAddress.Parse("255.255.255.255")), // a /32 VPN: no
            new LocalNetwork(IPAddress.Parse("172.16.9.2"), IPAddress.Parse("255.255.255.254")), // a /31 link: no
            new LocalNetwork(IPAddress.Parse("192.168.1.11"), IPAddress.Parse("255.255.255.0")), // the same subnet once
        };

        var targets = LanDiscovery.BroadcastTargets(networks).Select(a => a.ToString()).ToList();

        Assert.Equal(new[] { "255.255.255.255", "192.168.1.255", "10.0.255.255" }, targets);
    }

    [Fact]
    public async Task A_server_that_answers_is_found()
    {
        using var server = new FakeServer("CMS_SERVER:http://127.0.0.1:5081");

        var found = await LanDiscovery.FindAsync(TimeSpan.FromSeconds(3), firstOnly: false, port: server.Port,
            targets: new[] { IPAddress.Loopback });

        var one = Assert.Single(found);
        Assert.Equal("http://127.0.0.1:5081", one.Url);
        Assert.Equal(IPAddress.Loopback, one.From);
        Assert.Equal(1, server.Requests);
    }

    [Fact]
    public async Task The_first_answer_ends_a_search_for_one_server_at_once()
    {
        using var server = new FakeServer("CMS_SERVER:http://127.0.0.1:5081");
        var watch = Stopwatch.StartNew();

        var found = await LanDiscovery.FindAsync(TimeSpan.FromSeconds(10), firstOnly: true, port: server.Port,
            targets: new[] { IPAddress.Loopback });

        Assert.Single(found);
        Assert.True(watch.Elapsed < TimeSpan.FromSeconds(5), $"took {watch.Elapsed}");
    }

    [Fact]
    public async Task The_same_server_found_twice_is_one_server()
    {
        using var server = new FakeServer("CMS_SERVER:http://127.0.0.1:5081", answers: 2);

        var found = await LanDiscovery.FindAsync(TimeSpan.FromSeconds(2), firstOnly: false, port: server.Port,
            targets: new[] { IPAddress.Loopback, IPAddress.Loopback });

        Assert.Single(found);
    }

    [Fact]
    public async Task No_answer_is_an_empty_list_after_the_wait()
    {
        using var silent = new UdpClient(new IPEndPoint(IPAddress.Loopback, 0)); // takes the packet, never answers
        var port = ((IPEndPoint)silent.Client.LocalEndPoint!).Port;
        var watch = Stopwatch.StartNew();

        var found = await LanDiscovery.FindAsync(TimeSpan.FromMilliseconds(600), port: port, targets: new[] { IPAddress.Loopback });

        Assert.Empty(found);
        Assert.True(watch.Elapsed >= TimeSpan.FromMilliseconds(500), $"took {watch.Elapsed}");
    }

    /// <summary>Answers each "CMS_DISCOVER" on 127.0.0.1 like Cms.Server/DiscoveryService.</summary>
    private sealed class FakeServer : IDisposable
    {
        private readonly UdpClient _udp = new(new IPEndPoint(IPAddress.Loopback, 0));
        private readonly CancellationTokenSource _stop = new();
        private int _requests;

        public FakeServer(string answer, int answers = 1)
        {
            var bytes = Encoding.UTF8.GetBytes(answer);
            _ = Task.Run(async () =>
            {
                while (!_stop.IsCancellationRequested)
                {
                    UdpReceiveResult r;
                    try { r = await _udp.ReceiveAsync(_stop.Token); } catch { return; }
                    if (Encoding.UTF8.GetString(r.Buffer) != "CMS_DISCOVER") continue;
                    Interlocked.Increment(ref _requests);
                    for (var i = 0; i < answers; i++) await _udp.SendAsync(bytes, bytes.Length, r.RemoteEndPoint);
                }
            });
        }

        public int Port => ((IPEndPoint)_udp.Client.LocalEndPoint!).Port;
        public int Requests => Volatile.Read(ref _requests);

        public void Dispose()
        {
            _stop.Cancel();
            _udp.Dispose();
        }
    }
}
