using System.Net;
using System.Text;
using System.Text.Json;
using Cms.Shared.Enrollment;
using Xunit;

namespace Cms.Setup.Tests;

/// <summary>
/// Cms.Shared/Enrollment/EnrollProofCheck.cs: the client side of the proof, used by the setup program and the agent. A stub
/// HTTP handler plays the server. The token is made up.
/// </summary>
public class EnrollProofCheckTests
{
    private const string Code = EnrollProofTests.Token;

    private sealed class Stub : HttpMessageHandler
    {
        private readonly Func<HttpRequestMessage, string, Task<HttpResponseMessage>> _answer;
        public Stub(Func<HttpRequestMessage, string, Task<HttpResponseMessage>> answer) => _answer = answer;
        public Stub(Func<HttpRequestMessage, string, HttpResponseMessage> answer) => _answer = (r, b) => Task.FromResult(answer(r, b));
        public List<(HttpMethod Method, Uri Uri, string? ContentType, string Body)> Requests { get; } = new();

        protected override async Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
        {
            var body = request.Content == null ? "" : await request.Content.ReadAsStringAsync(cancellationToken);
            Requests.Add((request.Method, request.RequestUri!, request.Content?.Headers.ContentType?.MediaType, body));
            return await _answer(request, body);
        }
    }

    private static HttpResponseMessage Answer(int status, string body, string type = "application/json") =>
        new((HttpStatusCode)status) { Content = new StringContent(body, Encoding.UTF8, type) };

    /// <summary>A club server with this token: it answers like Cms.Server (the nonce, the host and port of the request).</summary>
    private static HttpResponseMessage Server(string token, HttpRequestMessage request, string body, string? authority = null)
    {
        var nonce = JsonDocument.Parse(body).RootElement.GetProperty("nonce").GetString()!;
        var proof = EnrollProof.Compute(EnrollProof.DeriveKey(token), nonce, authority ?? EnrollProof.Authority(request.RequestUri!));
        return Answer(200, "{\"v\":1,\"proof\":\"" + proof + "\"}");
    }

    private static Task<EnrollProofResult> CheckAsync(Stub stub, string url = "http://192.168.1.10:5081", string code = Code, TimeSpan? timeout = null) =>
        EnrollProofCheck.CheckAsync(new HttpClient(stub) { Timeout = timeout ?? TimeSpan.FromSeconds(10) }, url, code, CancellationToken.None);

    [Fact]
    public async Task A_server_that_knows_the_code_is_proven_and_the_code_never_leaves_the_pc()
    {
        var stub = new Stub((r, b) => Server(Code, r, b));
        var result = await CheckAsync(stub);

        Assert.Equal(EnrollProofOutcome.Proven, result.Outcome);
        var request = Assert.Single(stub.Requests);
        Assert.Equal(HttpMethod.Post, request.Method);
        Assert.Equal("http://192.168.1.10:5081/api/devices/enroll-proof", request.Uri.ToString());
        Assert.Equal("application/json", request.ContentType);
        var json = JsonDocument.Parse(request.Body).RootElement;
        Assert.Equal(new[] { "nonce" }, json.EnumerateObject().Select(p => p.Name));
        Assert.Equal(32, Convert.FromBase64String(json.GetProperty("nonce").GetString()!).Length);
        Assert.DoesNotContain(Code, request.Body);
    }

    [Fact]
    public async Task A_server_address_with_a_path_keeps_the_path_and_each_check_has_a_new_nonce()
    {
        var stub = new Stub((r, b) => Server(Code, r, b));
        Assert.Equal(EnrollProofOutcome.Proven, (await CheckAsync(stub, "http://club-server:5081/club/")).Outcome);
        Assert.Equal(EnrollProofOutcome.Proven, (await CheckAsync(stub, "http://club-server:5081/club")).Outcome);

        Assert.All(stub.Requests, r => Assert.Equal("http://club-server:5081/club/api/devices/enroll-proof", r.Uri.ToString()));
        Assert.NotEqual(stub.Requests[0].Body, stub.Requests[1].Body);
    }

    [Fact]
    public async Task A_server_with_another_code_gives_a_wrong_proof()
    {
        var result = await CheckAsync(new Stub((r, b) => Server("another-made-up-token", r, b)));
        Assert.Equal(EnrollProofOutcome.Wrong, result.Outcome);
    }

    [Fact]
    public async Task A_proof_for_another_address_or_an_old_nonce_is_wrong()
    {
        // The proof of another host:port (for example a proof that a PC got from the server for its own address)
        Assert.Equal(EnrollProofOutcome.Wrong, (await CheckAsync(new Stub((r, b) => Server(Code, r, b, "192.168.1.66:5081")))).Outcome);
        // A recorded answer: the proof of another nonce
        var old = EnrollProof.Compute(EnrollProof.DeriveKey(Code), EnrollProofTests.KatNonce, "192.168.1.10:5081");
        Assert.Equal(EnrollProofOutcome.Wrong, (await CheckAsync(new Stub((_, _) => Answer(200, "{\"v\":1,\"proof\":\"" + old + "\"}")))).Outcome);
        // A v1 answer with a proof that is no proof
        Assert.Equal(EnrollProofOutcome.Wrong, (await CheckAsync(new Stub((_, _) => Answer(200, "{\"v\":1,\"proof\":\"x\"}")))).Outcome);
        // The JSON reader of .NET Framework and .NET 8 also reads the version "1" as text: a version 1 answer, so the stricter outcome
        Assert.Equal(EnrollProofOutcome.Wrong, (await CheckAsync(new Stub((_, _) => Answer(200, "{\"v\":\"1\",\"proof\":\"AAAA\"}")))).Outcome);
    }

    [Theory]
    [InlineData(401, "")]                               // v1.0.0-rc.2 and older: the fallback authorization policy covers the unknown route
    [InlineData(404, "")]                               // a server without an enrollment token, or another web server
    [InlineData(405, "")]
    [InlineData(404, "<html>Not found</html>")]
    public async Task A_server_without_the_proof_is_not_supported(int status, string body)
    {
        var result = await CheckAsync(new Stub((_, _) => Answer(status, body, "text/html")));
        Assert.Equal(EnrollProofOutcome.NotSupported, result.Outcome);
        Assert.Equal("HTTP " + status, result.Detail);
    }

    [Theory]
    [InlineData(429, "")]
    [InlineData(500, "")]
    [InlineData(502, "Bad gateway")]
    [InlineData(400, "{\"error\":\"The nonce must be base64 of 32 bytes.\"}")]
    [InlineData(200, "<html>router</html>")]
    [InlineData(200, "{}")]
    [InlineData(200, "{\"v\":1}")]
    [InlineData(200, "{\"v\":2,\"proof\":\"AAAA\"}")]
    [InlineData(200, "[1,2]")]
    public async Task An_answer_that_is_not_a_proof_is_a_failed_check(int status, string body)
    {
        var result = await CheckAsync(new Stub((_, _) => Answer(status, body)));
        Assert.Equal(EnrollProofOutcome.Failed, result.Outcome);
        Assert.NotEqual("", result.Detail);
    }

    [Fact]
    public async Task No_connection_is_a_failed_check_with_the_reason()
    {
        var result = await CheckAsync(new Stub((_, _) => Task.FromException<HttpResponseMessage>(new HttpRequestException("No connection could be made"))));
        Assert.Equal(EnrollProofOutcome.Failed, result.Outcome);
        Assert.Contains("No connection could be made", result.Detail);
    }

    [Fact]
    public async Task No_answer_in_time_is_a_failed_check()
    {
        var stub = new Stub(async (_, _) =>
        {
            await Task.Delay(TimeSpan.FromSeconds(30));
            return Answer(200, "{}");
        });
        var result = await CheckAsync(stub, timeout: TimeSpan.FromMilliseconds(300));
        Assert.Equal(EnrollProofOutcome.Failed, result.Outcome);
        Assert.Contains("no answer", result.Detail);
    }

    [Fact]
    public async Task A_cancel_by_the_caller_is_not_a_result()
    {
        using var cancel = new CancellationTokenSource();
        var stub = new Stub(async (_, _) =>
        {
            cancel.Cancel();
            await Task.Delay(TimeSpan.FromSeconds(30), cancel.Token);
            return Answer(200, "{}");
        });
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() =>
            EnrollProofCheck.CheckAsync(new HttpClient(stub), "http://srv:5081", Code, cancel.Token));
    }

    [Fact]
    public async Task A_key_that_is_computed_once_gives_the_same_result()
    {
        var stub = new Stub((r, b) => Server(Code, r, b));
        var key = EnrollProof.DeriveKey(Code);
        var result = await EnrollProofCheck.CheckAsync(new HttpClient(stub), "http://srv:5081", key, CancellationToken.None);
        Assert.Equal(EnrollProofOutcome.Proven, result.Outcome);
    }
}
