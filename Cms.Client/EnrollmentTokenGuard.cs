using Cms.Shared.Enrollment;

namespace Cms.Client;

/// <summary>What the agent does with its enrollment token after the proof. Message: a log line without the token (null: nothing to log).</summary>
public sealed record TokenDecision(bool Send, string? Message);

/// <summary>The agent kept its enrollment token: the server did not prove that it knows it. The message is the warning line.</summary>
public sealed class EnrollmentTokenWithheldException : Exception
{
    public EnrollmentTokenWithheldException(string message) : base(message) { }
}

/// <summary>
/// The agent sends the enrollment token only to an explicit server URL (never to a server found by the search), and since
/// phase 21 only to a server that first proves that it knows the token (Cms.Shared.Enrollment; POST
/// /api/devices/enroll-proof with a new nonce, so the token never leaves the PC for the check):
///   Proven       send the token
///   NotSupported an older server (401 of v1.0.0-rc.2 and older, 404, 405): send the token, like before
///   Wrong        keep the token: a warning line, then the normal registration retry
///   Failed       no usable answer (no connection, 429, 5xx): keep the token until the next try
/// The guard keeps K of the last token, so the 200000 PBKDF2 iterations run once per token, not on every try.
/// </summary>
public sealed class EnrollmentTokenGuard
{
    private string? _token;
    private byte[]? _key;

    /// <summary>Checks the server at the base address of <paramref name="http"/> (the agent's server URL).</summary>
    public async Task<TokenDecision> CheckAsync(HttpClient http, string token, CancellationToken ct)
    {
        var serverUrl = http.BaseAddress?.ToString() ?? throw new InvalidOperationException("The HttpClient has no server URL.");
        var result = await EnrollProofCheck.CheckAsync(http, serverUrl, KeyFor(token), ct).ConfigureAwait(false);
        return Decide(result, serverUrl.TrimEnd('/'));
    }

    public static TokenDecision Decide(EnrollProofResult result, string serverUrl) => result.Outcome switch
    {
        EnrollProofOutcome.Proven => new TokenDecision(true, null),
        EnrollProofOutcome.NotSupported => new TokenDecision(true,
            $"The server at {serverUrl} cannot prove that it knows the enrollment token (an older server, {result.Detail}); the token is sent like before"),
        EnrollProofOutcome.Wrong => new TokenDecision(false,
            $"The server at {serverUrl} did not prove that it knows the enrollment token: the token was not sent. " +
            "Check the server address (-ServerUrl) and the token (-EnrollmentToken)"),
        _ => new TokenDecision(false,
            $"The proof of the enrollment token at {serverUrl} did not work ({result.Detail}): the token was not sent"),
    };

    private byte[] KeyFor(string token)
    {
        var trimmed = token.Trim();
        if (_key == null || _token != trimmed)
        {
            _key = EnrollProof.DeriveKey(trimmed);
            _token = trimmed;
        }
        return _key;
    }
}
