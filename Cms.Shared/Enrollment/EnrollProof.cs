using System;
using System.Globalization;
using System.Runtime.CompilerServices;
using System.Security.Cryptography;
using System.Text;

namespace Cms.Shared.Enrollment;

/// <summary>
/// The proof that a club server knows the enrollment token, before a PC sends the token to it (phase 21). Anybody on the
/// network can answer the search for the server (UDP 5082), so the setup program and the agent first send a random nonce
/// to POST /api/devices/enroll-proof and compare the answer with their own computation:
///   K     = PBKDF2-SHA256(token, salt "ccms-enroll-proof-v1", 200000 iterations, 32 bytes)
///   proof = HMAC-SHA256(K, "ccms-enroll-proof-v1\n" + nonce + "\n" + host:port)
/// The nonce in the text is the standard base64 (with padding) of the 32 random bytes. host:port is the address that the
/// client used: the host in lower case (an IPv6 address in brackets), and the port, also when the URL has none (80 for
/// http, 443 for https). The server computes K once at startup, so an offline guess of the token from a captured proof
/// costs 200000 iterations per guess. The token itself never leaves the PC before the proof is correct.
/// Compiled for .NET 8 (Cms.Shared: server, agent) and for .NET Framework 4.8 (Cms.Setup): no API that is new in .NET Core
/// outside the #if blocks.
/// </summary>
public static class EnrollProof
{
    /// <summary>Relative to the server URL (the URL can have a path).</summary>
    public const string Route = "api/devices/enroll-proof";
    public const string Label = "ccms-enroll-proof-v1";
    public const int Version = 1;
    public const int Iterations = 200000;
    public const int NonceLength = 32;
    public const int KeyLength = 32;

    /// <summary>K of the token. The token is trimmed, like the server trims the token of its configuration and of a request.</summary>
    public static byte[] DeriveKey(string token)
    {
        var password = Encoding.UTF8.GetBytes((token ?? "").Trim());
        var salt = Encoding.UTF8.GetBytes(Label);
#if NETFRAMEWORK
        using (var pbkdf2 = new Rfc2898DeriveBytes(password, salt, Iterations, HashAlgorithmName.SHA256))
            return pbkdf2.GetBytes(KeyLength);
#else
        return Rfc2898DeriveBytes.Pbkdf2(password, salt, Iterations, HashAlgorithmName.SHA256, KeyLength);
#endif
    }

    /// <summary>Base64 of 32 new random bytes.</summary>
    public static string NewNonce()
    {
        var bytes = new byte[NonceLength];
        using (var random = RandomNumberGenerator.Create()) random.GetBytes(bytes);
        return Convert.ToBase64String(bytes);
    }

    /// <summary>True when the text is base64 of exactly 32 bytes; <paramref name="nonce"/> is then its standard base64.</summary>
    public static bool TryReadNonce(string? text, out string nonce)
    {
        nonce = "";
        if (text == null || text.Length == 0 || text.Length > 128) return false;
        byte[] bytes;
        try { bytes = Convert.FromBase64String(text); }
        catch (FormatException) { return false; }
        if (bytes.Length != NonceLength) return false;
        nonce = Convert.ToBase64String(bytes);
        return true;
    }

    /// <summary>"host:port" in lower case; without a port the default port of the scheme (443 for https, else 80).</summary>
    public static string Authority(string host, int? port, string scheme)
    {
        var p = port ?? (string.Equals(scheme, "https", StringComparison.OrdinalIgnoreCase) ? 443 : 80);
        return (host ?? "").Trim().ToLowerInvariant() + ":" + p.ToString(CultureInfo.InvariantCulture);
    }

    /// <summary>
    /// The "host:port" that the client sends in its Host header for this URL: a name in its ASCII form (punycode), an IPv6
    /// address in brackets.
    /// </summary>
    public static string Authority(Uri url) =>
        Authority(url.HostNameType == UriHostNameType.Dns ? url.IdnHost : url.Host, url.Port, url.Scheme);

    /// <summary>The proof (base64) for this nonce (standard base64) and this "host:port".</summary>
    public static string Compute(byte[] key, string nonce, string authority) => Convert.ToBase64String(Hmac(key, nonce, authority));

    /// <summary>True when the proof is the one of this key, nonce and "host:port". The comparison takes the same time for any proof of the right length.</summary>
    public static bool Matches(byte[] key, string nonce, string authority, string? proof)
    {
        if (proof == null || proof.Length == 0 || proof.Length > 128) return false;
        byte[] actual;
        try { actual = Convert.FromBase64String(proof); }
        catch (FormatException) { return false; }
        return FixedTimeEquals(Hmac(key, nonce, authority), actual);
    }

    private static byte[] Hmac(byte[] key, string nonce, string authority)
    {
        using (var hmac = new HMACSHA256(key))
            return hmac.ComputeHash(Encoding.UTF8.GetBytes(Label + "\n" + nonce + "\n" + authority));
    }

    [MethodImpl(MethodImplOptions.NoInlining | MethodImplOptions.NoOptimization)]
    private static bool FixedTimeEquals(byte[] expected, byte[] actual)
    {
#if NETFRAMEWORK
        if (expected.Length != actual.Length) return false; // the length of a proof is not a secret
        var difference = 0;
        for (var i = 0; i < expected.Length; i++) difference |= expected[i] ^ actual[i];
        return difference == 0;
#else
        return CryptographicOperations.FixedTimeEquals(expected, actual);
#endif
    }
}
