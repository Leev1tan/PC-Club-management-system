using Cms.Shared.Enrollment;
using Xunit;

namespace Cms.Setup.Tests;

/// <summary>
/// Cms.Shared/Enrollment/EnrollProof.cs, compiled here for .NET 8 like the setup program compiles it for .NET Framework 4.8.
/// The known answers come from an independent implementation (Python hashlib.pbkdf2_hmac and hmac), the same as in
/// tests/Cms.Server.Tests/EnrollProofTests.cs. The token is made up.
/// </summary>
public class EnrollProofTests
{
    public const string Token = "kat-Made-Up-Token-42";
    public const string KatNonce = "AAECAwQFBgcICQoLDA0ODxAREhMUFRYXGBkaGxwdHh8="; // bytes 0..31

    [Fact]
    public void The_key_is_pbkdf2_sha256_with_200000_iterations()
    {
        Assert.Equal("mwzh/OkZkeuo5lWr0Hxj51Gm78Fp10zZUiUukJSLbAA=", Convert.ToBase64String(EnrollProof.DeriveKey(Token)));
        // The token is trimmed, like the server trims it
        Assert.Equal(EnrollProof.DeriveKey(Token), EnrollProof.DeriveKey("  " + Token + "\r\n"));
    }

    [Theory]
    [InlineData("192.168.1.10:5081", "DZZkNVtwqZvFoZbq3Y2g4vnQ8EhhoruFnhjbhDCbldo=")]
    [InlineData("club-server:5081", "7Gc4qeHZ2oGP1/eiYszEME8DtX844DiHkX4bh9jcH7A=")]
    [InlineData("[fe80::1]:6000", "2/+doSaInUverWLIwdta7OclRpoMt4drGgTk7y0et/0=")]
    [InlineData("localhost:80", "Z9j3tAV+8+sNxt4cJmC2UbQL1kzBfta9q+VFANJZRkQ=")]
    public void The_proof_is_the_known_answer(string authority, string proof)
    {
        var key = EnrollProof.DeriveKey(Token);
        Assert.Equal(proof, EnrollProof.Compute(key, KatNonce, authority));
        Assert.True(EnrollProof.Matches(key, KatNonce, authority, proof));
    }

    [Theory]
    [InlineData("http://192.168.1.10:5081", "192.168.1.10:5081")]
    [InlineData("http://192.168.1.10:5081/club", "192.168.1.10:5081")]
    [InlineData("http://Club-Server:5081/", "club-server:5081")]
    [InlineData("http://srv", "srv:80")]
    [InlineData("http://srv:80", "srv:80")]
    [InlineData("https://club.example.com", "club.example.com:443")]
    [InlineData("https://club.example.com:8443/x", "club.example.com:8443")]
    [InlineData("http://[FE80::1]:6000", "[fe80::1]:6000")]
    [InlineData("http://клуб.укр:5081", "xn--90ard6a.xn--j1amh:5081")] // the ASCII form, as in the Host header
    public void The_authority_is_the_host_and_port_of_the_host_header(string url, string authority) =>
        Assert.Equal(authority, EnrollProof.Authority(new Uri(url)));

    [Theory]
    [InlineData(null, 80, "http", ":80")]
    [InlineData("LocalHost", null, "http", "localhost:80")]
    [InlineData("srv", null, "https", "srv:443")]
    [InlineData("[fe80::1]", 6000, "http", "[fe80::1]:6000")]
    public void The_server_side_authority_uses_the_default_port_of_the_scheme(string? host, int? port, string scheme, string authority) =>
        Assert.Equal(authority, EnrollProof.Authority(host!, port, scheme));

    [Theory]
    [InlineData("192.168.1.10:5081")] // another port: the proof of 5081 is not the proof of 5082
    [InlineData("192.168.1.11:5081")]
    public void A_proof_for_another_address_or_another_token_does_not_match(string authority)
    {
        var key = EnrollProof.DeriveKey(Token);
        var proof = EnrollProof.Compute(key, KatNonce, "192.168.1.10:5082");
        Assert.False(EnrollProof.Matches(key, KatNonce, authority, proof));
        Assert.False(EnrollProof.Matches(EnrollProof.DeriveKey("another-made-up-token"), KatNonce, "192.168.1.10:5082", proof));
        Assert.False(EnrollProof.Matches(key, EnrollProof.NewNonce(), "192.168.1.10:5082", proof));
    }

    [Theory]
    [InlineData(null)]
    [InlineData("")]
    [InlineData("not base64 !")]
    [InlineData("AAAA")]
    [InlineData("DZZkNVtwqZvFoZbq3Y2g4vnQ8EhhoruFnhjbhDCbldo=AAAA")]
    public void A_missing_or_broken_proof_does_not_match(string? proof) =>
        Assert.False(EnrollProof.Matches(EnrollProof.DeriveKey(Token), KatNonce, "192.168.1.10:5081", proof));

    [Fact]
    public void A_nonce_is_32_new_random_bytes()
    {
        var a = EnrollProof.NewNonce();
        Assert.Equal(32, Convert.FromBase64String(a).Length);
        Assert.NotEqual(a, EnrollProof.NewNonce());
        Assert.True(EnrollProof.TryReadNonce(a, out var read));
        Assert.Equal(a, read);
    }

    [Theory]
    [InlineData(null)]
    [InlineData("")]
    [InlineData("not base64 !")]
    [InlineData("AAECAwQFBgcICQoLDA0ODxAREhMUFRYXGBkaGxwdHg==")] // 31 bytes
    [InlineData("AAECAwQFBgcICQoLDA0ODxAREhMUFRYXGBkaGxwdHh8g")] // 33 bytes
    public void A_nonce_that_is_not_32_bytes_is_refused(string? text) => Assert.False(EnrollProof.TryReadNonce(text, out _));
}
