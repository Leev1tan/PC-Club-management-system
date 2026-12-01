using System.Net;
using System.Text;
using System.Text.Json;
using Cms.Client;
using Cms.Shared.Enrollment;
using Xunit;

namespace Cms.Client.Tests;

/// <summary>
/// The agent sends the enrollment token only to a server that proves that it knows it (phase 21). A stub HTTP handler plays
/// the server; the tokens are made up.
/// </summary>
public class EnrollmentTokenGuardTests
{
    private const string Token = "agent-made-up-token-7";
    private const string ServerUrl = "http://10.3.3.1:5081/";

    private sealed class Stub : HttpMessageHandler
    {
        private readonly Func<HttpRequestMessage, string, HttpResponseMessage> _answer;
        public Stub(Func<HttpRequestMessage, string, HttpResponseMessage> answer) => _answer = answer;
        public List<string> Bodies { get; } = new();
        public List<Uri> Uris { get; } = new();

        protected override async Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
        {
            var body = request.Content == null ? "" : await request.Content.ReadAsStringAsync(cancellationToken);
            Bodies.Add(body);
            Uris.Add(request.RequestUri!);
            return _answer(request, body);
        }
    }

    private static HttpResponseMessage Answer(int status, string body = "") =>
        new((HttpStatusCode)status) { Content = new StringContent(body, Encoding.UTF8, "application/json") };

    /// <summary>A club server with this token, like Cms.Server.</summary>
    private static HttpResponseMessage Server(string token, HttpRequestMessage request, string body)
    {
        var nonce = JsonDocument.Parse(body).RootElement.GetProperty("nonce").GetString()!;
        var proof = EnrollProof.Compute(EnrollProof.DeriveKey(token), nonce, EnrollProof.Authority(request.RequestUri!));
        return Answer(200, "{\"v\":1,\"proof\":\"" + proof + "\"}");
    }

    /// <summary>An agent HttpClient: the base address is the server URL, like in Worker.ConnectAndServeAsync.</summary>
    private static HttpClient Agent(Stub stub) => new(stub) { BaseAddress = new Uri(ServerUrl), Timeout = TimeSpan.FromSeconds(10) };

    [Fact]
    public async Task A_server_that_proves_the_token_gets_it()
    {
        var stub = new Stub((r, b) => Server(Token, r, b));
        var decision = await new EnrollmentTokenGuard().CheckAsync(Agent(stub), Token, CancellationToken.None);

        Assert.True(decision.Send);
        Assert.Null(decision.Message);
        Assert.Equal("http://10.3.3.1:5081/api/devices/enroll-proof", Assert.Single(stub.Uris).ToString());
        Assert.DoesNotContain(Token, Assert.Single(stub.Bodies));
    }

    [Fact]
    public async Task A_wrong_proof_keeps_the_token_and_the_warning_has_no_token()
    {
        var stub = new Stub((r, b) => Server("another-made-up-token", r, b));
        var decision = await new EnrollmentTokenGuard().CheckAsync(Agent(stub), Token, CancellationToken.None);

        Assert.False(decision.Send);
        Assert.Contains("did not prove", decision.Message);
        Assert.Contains("http://10.3.3.1:5081", decision.Message);
        Assert.DoesNotContain(Token, decision.Message);
        Assert.DoesNotContain(Token, Assert.Single(stub.Bodies));
    }

    [Theory]
    [InlineData(401)] // v1.0.0-rc.2 and older
    [InlineData(404)] // a server without an enrollment token
    [InlineData(405)]
    public async Task An_older_server_gets_the_token_like_before(int status)
    {
        var decision = await new EnrollmentTokenGuard().CheckAsync(Agent(new Stub((_, _) => Answer(status))), Token, CancellationToken.None);

        Assert.True(decision.Send);
        Assert.Contains("older", decision.Message);
        Assert.Contains("HTTP " + status, decision.Message);
        Assert.DoesNotContain(Token, decision.Message);
    }

    [Theory]
    [InlineData(429)]
    [InlineData(500)]
    [InlineData(200)] // a body that is no proof
    public async Task No_usable_answer_keeps_the_token_until_the_next_try(int status)
    {
        var decision = await new EnrollmentTokenGuard().CheckAsync(Agent(new Stub((_, _) => Answer(status, "{}"))), Token, CancellationToken.None);

        Assert.False(decision.Send);
        Assert.Contains("not sent", decision.Message);
        Assert.DoesNotContain(Token, decision.Message);
    }

    [Fact]
    public async Task No_connection_keeps_the_token_until_the_next_try()
    {
        var stub = new Stub((_, _) => throw new HttpRequestException("Connection refused"));
        var decision = await new EnrollmentTokenGuard().CheckAsync(Agent(stub), Token, CancellationToken.None);

        Assert.False(decision.Send);
        Assert.Contains("Connection refused", decision.Message);
    }

    [Fact]
    public async Task A_new_token_gets_its_own_key()
    {
        // The guard keeps K of the last token (200000 PBKDF2 iterations once); another token must not use it
        var guard = new EnrollmentTokenGuard();
        var http = Agent(new Stub((r, b) => Server(Token, r, b)));
        Assert.True((await guard.CheckAsync(http, Token, CancellationToken.None)).Send);
        Assert.False((await guard.CheckAsync(http, "another-made-up-token", CancellationToken.None)).Send);
        Assert.True((await guard.CheckAsync(http, " " + Token + "\n", CancellationToken.None)).Send); // trimmed, like the server
    }

    [Fact]
    public void The_exception_of_a_kept_token_carries_the_warning()
    {
        var ex = new EnrollmentTokenWithheldException("The server did not prove it.");
        Assert.Equal("The server did not prove it.", ex.Message);
    }
}
