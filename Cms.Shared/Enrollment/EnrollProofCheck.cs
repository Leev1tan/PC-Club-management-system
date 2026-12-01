using System;
using System.IO;
using System.Net.Http;
using System.Runtime.Serialization;
using System.Runtime.Serialization.Json;
using System.Text;
using System.Threading;
using System.Threading.Tasks;

namespace Cms.Shared.Enrollment;

public enum EnrollProofOutcome
{
    /// <summary>The server proved that it knows the enrollment code: the code may go there.</summary>
    Proven,
    /// <summary>A version 1 answer with a wrong proof: this server does not know this code (another code, or a false server).</summary>
    Wrong,
    /// <summary>
    /// No proof endpoint: an older server (v1.0.0-rc.2 and older answer 401, because the fallback authorization policy
    /// covers a route that does not exist), a server without an enrollment token (404), or another web server (404, 405).
    /// </summary>
    NotSupported,
    /// <summary>No usable answer: no connection, no answer in time, 429, 5xx, or a body that is not a version 1 proof.</summary>
    Failed,
}

/// <summary>The outcome of a check and a short reason ("HTTP 404", "no answer in 6 s"). It never holds the code.</summary>
public sealed class EnrollProofResult
{
    public EnrollProofResult(EnrollProofOutcome outcome, string detail)
    {
        Outcome = outcome;
        Detail = detail ?? "";
    }

    public EnrollProofOutcome Outcome { get; }
    public string Detail { get; }
}

/// <summary>
/// The client side of the proof (EnrollProof): a new nonce to POST &lt;server URL&gt;/api/devices/enroll-proof, then the
/// comparison of the answer with the own computation. Only the nonce goes to the server, never the code. Used by the setup
/// program (Cms.Setup, .NET Framework 4.8) and by the agent (Cms.Client.EnrollmentTokenGuard). DataContractJsonSerializer
/// is part of .NET Framework 4.8 and of .NET 8, so no JSON library is needed.
/// </summary>
public static class EnrollProofCheck
{
    /// <summary>Checks the server at this URL (it can have a path) for this code. The key computation takes about a second on .NET Framework.</summary>
    public static async Task<EnrollProofResult> CheckAsync(HttpClient http, string serverUrl, string code, CancellationToken cancel)
    {
        var key = await Task.Run(() => EnrollProof.DeriveKey(code), cancel).ConfigureAwait(false);
        return await CheckAsync(http, serverUrl, key, cancel).ConfigureAwait(false);
    }

    /// <summary>The same with K computed before (EnrollProof.DeriveKey), for a caller that checks more than once.</summary>
    public static async Task<EnrollProofResult> CheckAsync(HttpClient http, string serverUrl, byte[] key, CancellationToken cancel)
    {
        var url = new Uri(serverUrl.Trim().TrimEnd('/') + "/" + EnrollProof.Route);
        var authority = EnrollProof.Authority(url);
        var nonce = EnrollProof.NewNonce();
        try
        {
            using (var content = new StringContent(RequestBody(nonce), Encoding.UTF8, "application/json"))
            using (var response = await http.PostAsync(url, content, cancel).ConfigureAwait(false))
            {
                var body = await response.Content.ReadAsStringAsync().ConfigureAwait(false);
                return Evaluate((int)response.StatusCode, body, key, nonce, authority);
            }
        }
        catch (OperationCanceledException) when (!cancel.IsCancellationRequested)
        {
            // HttpClient reports its timeout as a cancel
            return new EnrollProofResult(EnrollProofOutcome.Failed, "no answer in " + http.Timeout.TotalSeconds + " s");
        }
        catch (HttpRequestException ex)
        {
            return new EnrollProofResult(EnrollProofOutcome.Failed, (ex.InnerException ?? ex).Message);
        }
        catch (InvalidOperationException ex)
        {
            return new EnrollProofResult(EnrollProofOutcome.Failed, ex.Message);
        }
    }

    /// <summary>{"nonce":"&lt;base64&gt;"}: base64 has no character that JSON must escape.</summary>
    public static string RequestBody(string nonce) => "{\"nonce\":\"" + nonce + "\"}";

    /// <summary>What an answer of the server means for this key, nonce and "host:port".</summary>
    public static EnrollProofResult Evaluate(int status, string? body, byte[] key, string nonce, string authority)
    {
        if (status == 401 || status == 404 || status == 405) return new EnrollProofResult(EnrollProofOutcome.NotSupported, "HTTP " + status);
        if (status != 200) return new EnrollProofResult(EnrollProofOutcome.Failed, "HTTP " + status);

        var answer = Parse(body);
        if (answer == null || answer.Version == null || answer.Proof == null)
            return new EnrollProofResult(EnrollProofOutcome.Failed, "the answer is not a proof");
        if (answer.Version != EnrollProof.Version)
            return new EnrollProofResult(EnrollProofOutcome.Failed, "unknown proof version " + answer.Version);
        return EnrollProof.Matches(key, nonce, authority, answer.Proof)
            ? new EnrollProofResult(EnrollProofOutcome.Proven, "")
            : new EnrollProofResult(EnrollProofOutcome.Wrong, "wrong proof");
    }

    private static Answer? Parse(string? body)
    {
        var text = (body ?? "").Trim();
        if (!text.StartsWith("{", StringComparison.Ordinal)) return null;
        try
        {
            using (var stream = new MemoryStream(Encoding.UTF8.GetBytes(text)))
                return (Answer?)new DataContractJsonSerializer(typeof(Answer)).ReadObject(stream);
        }
        catch (SerializationException) { return null; }
        catch (InvalidCastException) { return null; }
        catch (System.Xml.XmlException) { return null; }
    }

    [DataContract]
    private sealed class Answer
    {
        [DataMember(Name = "v")] public int? Version { get; set; }
        [DataMember(Name = "proof")] public string? Proof { get; set; }
    }
}
