using System.Collections.Concurrent;
using System.Net;
using System.Net.Http.Json;
using System.Text.Json;
using Cms.Server.Auth;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.Mvc.Testing;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;
using Xunit;

namespace Cms.Server.Tests;

/// <summary>
/// A club with an enrollment token (made up for the tests) and a high limit for the proof, so each test can call it often.
/// Every log line of the server is kept, so a test can check that no secret is in the log.
/// </summary>
public class EnrollProofFactory : CmsFactory
{
    /// <summary>Made up. The known answers below come from an independent implementation (Python hashlib and hmac).</summary>
    public const string Token = "kat-Made-Up-Token-42";

    public ConcurrentQueue<string> LogLines { get; } = new();

    protected virtual string? PerMinute => "1000";

    /// <summary>The server address that each connection reached (TestServer sets none). Loopback: a client on the server PC.</summary>
    protected virtual IPAddress LocalAddress => IPAddress.Loopback;

    /// <summary>Hosts that the admin lists for the proof (Devices:EnrollProofHosts): the addresses of the known answers.</summary>
    protected virtual string? ProofHosts => "192.168.1.10, Club-Server, [fe80::1]";

    protected override IDictionary<string, string?> Settings
    {
        get
        {
            var settings = new Dictionary<string, string?>(base.Settings) { ["Devices:EnrollmentToken"] = Token };
            if (PerMinute != null) settings["Devices:EnrollProofPerMinute"] = PerMinute;
            if (ProofHosts != null) settings["Devices:EnrollProofHosts"] = ProofHosts;
            return settings;
        }
    }

    protected override void ConfigureWebHost(IWebHostBuilder builder)
    {
        base.ConfigureWebHost(builder);
        builder.ConfigureServices(services => services.AddSingleton<IStartupFilter>(new LocalAddressFilter(LocalAddress)));
        builder.ConfigureLogging(logging =>
        {
            logging.SetMinimumLevel(LogLevel.Trace);
            // A rule for this provider wins over the levels of appsettings.json: every line of every category is kept
            logging.AddFilter<ListLoggerProvider>(null, LogLevel.Trace);
            logging.AddProvider(new ListLoggerProvider(LogLines));
        });
    }

    /// <summary>An agent or the setup: no cookie, no CSRF header, the given server address.</summary>
    public HttpClient Anonymous(string baseAddress = "http://localhost") =>
        CreateClient(new WebApplicationFactoryClientOptions { BaseAddress = new Uri(baseAddress), HandleCookies = false, AllowAutoRedirect = false });
}

/// <summary>Sets the local address of each connection, like Kestrel does for a real connection.</summary>
public sealed class LocalAddressFilter : IStartupFilter
{
    private readonly IPAddress _local;
    public LocalAddressFilter(IPAddress local) => _local = local;

    public Action<IApplicationBuilder> Configure(Action<IApplicationBuilder> next) => app =>
    {
        app.Use((context, nextMiddleware) =>
        {
            context.Connection.LocalIpAddress = _local;
            return nextMiddleware(context);
        });
        next(app);
    };
}

/// <summary>A server on the club LAN at 10.3.3.1 without a list of hosts: only its own address gets a proof.</summary>
public sealed class EnrollProofLanFactory : EnrollProofFactory
{
    protected override IPAddress LocalAddress => IPAddress.Parse("::ffff:10.3.3.1"); // Kestrel on [::] sees IPv4 like this
    protected override string? ProofHosts => null;
}

/// <summary>A club with an enrollment token and the default limit of the proof (10 a minute per client IP).</summary>
public sealed class EnrollProofLimitFactory : EnrollProofFactory
{
    protected override string? PerMinute => null;
}

/// <summary>Keeps every log line (message and exception) of the server in a list.</summary>
public sealed class ListLoggerProvider : ILoggerProvider
{
    private readonly ConcurrentQueue<string> _lines;
    public ListLoggerProvider(ConcurrentQueue<string> lines) => _lines = lines;
    public ILogger CreateLogger(string categoryName) => new ListLogger(_lines, categoryName);
    public void Dispose() { }

    private sealed class ListLogger : ILogger
    {
        private readonly ConcurrentQueue<string> _lines;
        private readonly string _category;
        public ListLogger(ConcurrentQueue<string> lines, string category) { _lines = lines; _category = category; }
        public IDisposable? BeginScope<TState>(TState state) where TState : notnull => null;
        public bool IsEnabled(LogLevel logLevel) => true;
        public void Log<TState>(LogLevel logLevel, EventId eventId, TState state, Exception? exception, Func<TState, Exception?, string> formatter) =>
            _lines.Enqueue(_category + " " + formatter(state, exception) + " " + exception);
    }
}

/// <summary>
/// POST /api/devices/enroll-proof: the server proves that it knows the enrollment token before a PC sends it.
/// proof = HMAC-SHA256(K, "ccms-enroll-proof-v1\n" + nonce + "\n" + host:port), K = PBKDF2-SHA256(token,
/// "ccms-enroll-proof-v1", 200000, 32 bytes).
/// </summary>
public sealed class EnrollProofTests : IClassFixture<EnrollProofFactory>
{
    /// <summary>Base64 of the bytes 0, 1, ..., 31.</summary>
    public const string KatNonce = "AAECAwQFBgcICQoLDA0ODxAREhMUFRYXGBkaGxwdHh8=";

    private readonly EnrollProofFactory _factory;

    public EnrollProofTests(EnrollProofFactory factory) => _factory = factory;

    private static async Task<(HttpStatusCode Status, JsonElement Body)> ProveAsync(HttpClient client, object body)
    {
        var res = await client.PostAsJsonAsync("/api/devices/enroll-proof", body);
        var text = await res.Content.ReadAsStringAsync();
        return (res.StatusCode, text.Length > 0 && text.TrimStart().StartsWith('{') ? JsonDocument.Parse(text).RootElement.Clone() : default);
    }

    [Theory]
    [InlineData("http://localhost", "Z9j3tAV+8+sNxt4cJmC2UbQL1kzBfta9q+VFANJZRkQ=")]      // no port in the Host header: http is 80
    [InlineData("http://localhost:80", "Z9j3tAV+8+sNxt4cJmC2UbQL1kzBfta9q+VFANJZRkQ=")]
    [InlineData("http://192.168.1.10:5081", "DZZkNVtwqZvFoZbq3Y2g4vnQ8EhhoruFnhjbhDCbldo=")]
    [InlineData("http://Club-Server:5081", "7Gc4qeHZ2oGP1/eiYszEME8DtX844DiHkX4bh9jcH7A=")]  // the host is not case-sensitive
    [InlineData("http://[fe80::1]:6000", "2/+doSaInUverWLIwdta7OclRpoMt4drGgTk7y0et/0=")]
    public async Task The_proof_is_the_known_answer_for_the_address_that_the_client_used(string address, string proof)
    {
        var (status, body) = await ProveAsync(_factory.Anonymous(address), new { nonce = KatNonce });

        Assert.Equal(HttpStatusCode.OK, status);
        Assert.Equal(1, body.GetProperty("v").GetInt32());
        Assert.Equal(proof, body.GetProperty("proof").GetString());
    }

    [Fact]
    public async Task Each_nonce_gives_another_proof_and_the_answer_has_no_secret()
    {
        var client = _factory.Anonymous();
        var nonce1 = Convert.ToBase64String(System.Security.Cryptography.RandomNumberGenerator.GetBytes(32));
        var nonce2 = Convert.ToBase64String(System.Security.Cryptography.RandomNumberGenerator.GetBytes(32));
        var res = await client.PostAsJsonAsync("/api/devices/enroll-proof", new { nonce = nonce1 });
        var text = await res.Content.ReadAsStringAsync();
        var (_, second) = await ProveAsync(client, new { nonce = nonce2 });

        Assert.Equal(HttpStatusCode.OK, res.StatusCode);
        var first = JsonDocument.Parse(text).RootElement;
        Assert.Equal(new[] { "v", "proof" }, first.EnumerateObject().Select(p => p.Name));
        Assert.Equal(32, Convert.FromBase64String(first.GetProperty("proof").GetString()!).Length);
        Assert.NotEqual(first.GetProperty("proof").GetString(), second.GetProperty("proof").GetString());
        // The same computation as the setup program and the agent (Cms.Shared.Enrollment.EnrollProof)
        var key = Cms.Shared.Enrollment.EnrollProof.DeriveKey(EnrollProofFactory.Token);
        Assert.True(Cms.Shared.Enrollment.EnrollProof.Matches(key, nonce1, "localhost:80", first.GetProperty("proof").GetString()));
        Assert.True(Cms.Shared.Enrollment.EnrollProof.Matches(key, nonce2, "localhost:80", second.GetProperty("proof").GetString()));
        Assert.DoesNotContain(EnrollProofFactory.Token, text);
    }

    [Theory]
    [InlineData(null)]
    [InlineData("")]
    [InlineData("not base64 !")]
    [InlineData("AAECAwQFBgcICQoLDA0ODxAREhMUFRYXGBkaGxwdHg==")]     // 31 bytes
    [InlineData("AAECAwQFBgcICQoLDA0ODxAREhMUFRYXGBkaGxwdHh8g")]     // 33 bytes
    public async Task A_nonce_that_is_not_32_bytes_is_refused_with_400(string? nonce)
    {
        var (status, _) = await ProveAsync(_factory.Anonymous(), new { nonce });
        Assert.Equal(HttpStatusCode.BadRequest, status);
    }

    [Fact]
    public async Task A_body_without_a_nonce_is_refused_with_400()
    {
        var (status, _) = await ProveAsync(_factory.Anonymous(), new { });
        Assert.Equal(HttpStatusCode.BadRequest, status);
    }

    [Fact]
    public async Task The_log_has_no_token_no_key_and_no_proof()
    {
        var (status, body) = await ProveAsync(_factory.Anonymous(), new { nonce = KatNonce });
        Assert.Equal(HttpStatusCode.OK, status);
        var proof = body.GetProperty("proof").GetString()!;

        var log = string.Join("\n", _factory.LogLines);
        Assert.Contains("enroll-proof", log); // the capture works: the request is in the log
        Assert.DoesNotContain(EnrollProofFactory.Token, log);
        Assert.DoesNotContain("mwzh/OkZkeuo5lWr0Hxj51Gm78Fp10zZUiUukJSLbAA=", log); // K (base64) of the made-up token
        Assert.DoesNotContain(proof, log);
    }
}

public sealed class EnrollProofWithoutTokenTests : IClassFixture<CmsFactory>
{
    private readonly CmsFactory _factory;

    public EnrollProofWithoutTokenTests(CmsFactory factory) => _factory = factory;

    [Fact]
    public async Task Without_an_enrollment_token_the_proof_is_404()
    {
        var client = _factory.NewClient(csrfHeader: false);
        var res = await client.PostAsJsonAsync("/api/devices/enroll-proof", new { nonce = EnrollProofTests.KatNonce });
        Assert.Equal(HttpStatusCode.NotFound, res.StatusCode);
    }
}

public sealed class EnrollProofLimitTests : IClassFixture<EnrollProofLimitFactory>
{
    private readonly EnrollProofLimitFactory _factory;

    public EnrollProofLimitTests(EnrollProofLimitFactory factory) => _factory = factory;

    [Fact]
    public async Task The_eleventh_proof_in_a_minute_from_one_client_ip_is_refused_with_429()
    {
        var client = _factory.Anonymous();
        var codes = new List<HttpStatusCode>();
        for (var i = 0; i < 11; i++)
            codes.Add((await client.PostAsJsonAsync("/api/devices/enroll-proof", new { nonce = EnrollProofTests.KatNonce })).StatusCode);
        Assert.Equal(Enumerable.Repeat(HttpStatusCode.OK, 10).Append(HttpStatusCode.TooManyRequests), codes);
    }
}

/// <summary>
/// The server proves the token only for an address of its own: the address that the connection reached, localhost on a
/// loopback connection, or a host that the admin lists (Devices:EnrollProofHosts, the host of Discovery:ServerUrl). A PC
/// that relays the request of the setup to the server keeps the Host header of its own address: the server answers 404,
/// and the setup asks staff like for an older server.
/// </summary>
public sealed class EnrollProofHostTests : IClassFixture<EnrollProofLanFactory>
{
    private readonly EnrollProofLanFactory _factory;

    public EnrollProofHostTests(EnrollProofLanFactory factory) => _factory = factory;

    [Fact]
    public async Task The_address_that_the_connection_reached_gets_the_proof()
    {
        var res = await _factory.Anonymous("http://10.3.3.1:5081").PostAsJsonAsync("/api/devices/enroll-proof", new { nonce = EnrollProofTests.KatNonce });
        Assert.Equal(HttpStatusCode.OK, res.StatusCode);
        var proof = (await res.Content.ReadFromJsonAsync<JsonElement>()).GetProperty("proof").GetString();
        var key = Cms.Shared.Enrollment.EnrollProof.DeriveKey(EnrollProofFactory.Token);
        Assert.True(Cms.Shared.Enrollment.EnrollProof.Matches(key, EnrollProofTests.KatNonce, "10.3.3.1:5081", proof));
    }

    [Theory]
    [InlineData("http://10.3.3.66:5081")]   // a relay: the setup used the address of another PC
    [InlineData("http://club-server:5081")] // a name that the admin did not list
    [InlineData("http://localhost")]        // localhost, but the connection came from the network
    public async Task Another_host_gets_404_like_a_server_without_the_proof(string address)
    {
        var res = await _factory.Anonymous(address).PostAsJsonAsync("/api/devices/enroll-proof", new { nonce = EnrollProofTests.KatNonce });
        Assert.Equal(HttpStatusCode.NotFound, res.StatusCode);
        var body = await res.Content.ReadAsStringAsync();
        Assert.Contains("not_this_server", body);
        Assert.DoesNotContain("proof", body);
    }
}

public sealed class EnrollProofHostRuleTests
{
    private static DeviceEnrollmentOptions Options(params string[] hosts) =>
        DeviceEnrollmentOptions.FromConfiguration(new ConfigurationBuilder().AddInMemoryCollection(new Dictionary<string, string?>
        {
            ["Devices:EnrollmentToken"] = EnrollProofFactory.Token,
            ["Devices:EnrollProofHosts"] = string.Join(",", hosts),
        }).Build());

    [Theory]
    [InlineData("10.3.3.1", "10.3.3.1", true)]
    [InlineData("10.3.3.1", "::ffff:10.3.3.1", true)]          // IPv4 on a dual-mode socket
    [InlineData("[fe80::1]", "fe80::1%12", true)]              // the scope of a link-local address is not in the Host header
    [InlineData("[FE80::0:1]", "fe80::1", true)]
    [InlineData("10.3.3.66", "10.3.3.1", false)]
    [InlineData("10.3.3.1", null, false)]                      // no connection address
    [InlineData("localhost", "127.0.0.1", true)]
    [InlineData("localhost", "::1", true)]
    [InlineData("LOCALHOST", "10.3.3.1", false)]
    [InlineData("127.0.0.1", "127.0.0.1", true)]
    [InlineData("club-server", "10.3.3.1", false)]
    [InlineData("", "10.3.3.1", false)]
    public void The_host_must_be_the_address_that_the_connection_reached(string host, string? local, bool allowed) =>
        Assert.Equal(allowed, Options().ProofHostAllowed(host, local == null ? null : IPAddress.Parse(local)));

    [Theory]
    [InlineData("Club-Server")]
    [InlineData("club.example.com")]
    [InlineData("203.0.113.7")]
    [InlineData("[2001:db8::7]")]
    public void A_listed_host_gets_the_proof_from_any_connection(string host) =>
        Assert.True(Options(" club-server ", "Club.Example.com", "203.0.113.7", "[2001:DB8::7]").ProofHostAllowed(host, IPAddress.Parse("172.18.0.3")));

    [Fact]
    public void The_host_of_the_discovery_url_is_listed()
    {
        var options = DeviceEnrollmentOptions.FromConfiguration(new ConfigurationBuilder().AddInMemoryCollection(new Dictionary<string, string?>
        {
            ["Devices:EnrollmentToken"] = EnrollProofFactory.Token,
            ["Discovery:ServerUrl"] = "http://Club-Router:5081",
        }).Build());
        Assert.True(options.ProofHostAllowed("club-router", IPAddress.Parse("172.18.0.3")));
        Assert.False(options.ProofHostAllowed("other", IPAddress.Parse("172.18.0.3")));
    }
}
