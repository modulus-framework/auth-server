using System.Security.Cryptography;
using Synvro.Modules.Applications.Domain;

namespace Synvro.Applications.Tests;

/// <summary>What may be registered as a client key (FR-APP-002, AS-APP-40).</summary>
[Trait("FR", "FR-APP-002")]
[Trait("AS", "AS-APP-40")]
public sealed class ClientKeyTests
{
    private static string Rsa(int bits, bool withPrivate = false)
    {
        using var rsa = RSA.Create(bits);
        var p = rsa.ExportParameters(withPrivate);
        var d = withPrivate ? $",\"d\":\"{System.Buffers.Text.Base64Url.EncodeToString(p.D!)}\"" : "";
        return $"{{\"kty\":\"RSA\",\"n\":\"{System.Buffers.Text.Base64Url.EncodeToString(p.Modulus!)}\",\"e\":\"{System.Buffers.Text.Base64Url.EncodeToString(p.Exponent!)}\",\"kid\":\"k1\",\"x5u\":\"https://evil.example/\"{d}}}";
    }

    private static string Ec(ECCurve curve)
    {
        using var ec = ECDsa.Create(curve);
        var p = ec.ExportParameters(false);
        return $"{{\"kty\":\"EC\",\"crv\":\"P-256\",\"x\":\"{System.Buffers.Text.Base64Url.EncodeToString(p.Q.X!)}\",\"y\":\"{System.Buffers.Text.Base64Url.EncodeToString(p.Q.Y!)}\"}}";
    }

    [Fact]
    public void A_public_rsa_or_p256_key_is_kept_without_the_members_that_are_not_part_of_it()
    {
        var rsa = ClientKeyRules.Normalize(Rsa(2048));
        Assert.True(rsa.IsSuccess);
        Assert.Contains("\"kid\":\"k1\"", rsa.Value, StringComparison.Ordinal);
        Assert.DoesNotContain("x5u", rsa.Value, StringComparison.Ordinal);
        Assert.True(ClientKeyRules.Normalize(Ec(ECCurve.NamedCurves.nistP256)).IsSuccess);
    }

    [Fact]
    public void Private_keys_weak_keys_and_anything_unreadable_are_refused()
    {
        Assert.Equal("application.key_is_private", ClientKeyRules.Normalize(Rsa(2048, withPrivate: true)).Error.Code);
        Assert.Equal("application.key_is_private", ClientKeyRules.Normalize("{\"kty\":\"oct\",\"k\":\"AAAA\"}").Error.Code);
        foreach (var bad in new[] { Rsa(1024), Ec(ECCurve.NamedCurves.nistP384), "{}", "[]", "not json", "{\"kty\":\"EC\",\"crv\":\"P-256\",\"x\":\"AAAA\",\"y\":\"AAAA\"}", "{\"kty\":5}", null })
        {
            Assert.Equal("application.key_invalid", ClientKeyRules.Normalize(bad).Error.Code);
        }
    }
}
