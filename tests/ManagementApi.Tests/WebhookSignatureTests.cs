using System.Security.Cryptography;
using System.Text;
using Synvro.Modules.ManagementApi.Domain;

namespace Synvro.ManagementApi.Tests;

/// <summary>FR-API-005: a delivery is signed with HMAC-SHA256 over <c>timestamp.body</c>; the sample verifier refuses a wrong signature and one outside the 5 minute replay window (AB-17).</summary>
[Trait("FR", "FR-API-005")]
[Trait("AS", "AS-API-06")]
public sealed class WebhookSignatureTests
{
    private static readonly byte[] Secret = Encoding.UTF8.GetBytes("an-endpoint-secret-of-enough-length");
    private static readonly byte[] Body = Encoding.UTF8.GetBytes("""{"id":"1","type":"user.created"}""");
    private static readonly DateTimeOffset Now = DateTimeOffset.FromUnixTimeSeconds(1_800_000_000);

    [Fact]
    public void The_signature_is_the_hex_HMAC_of_timestamp_dot_body()
    {
        var expected = Convert.ToHexStringLower(HMACSHA256.HashData(Secret, (byte[])[.. Encoding.ASCII.GetBytes("1800000000."), .. Body]));

        Assert.Equal(expected, WebhookSignature.Sign(Secret, Now.ToUnixTimeSeconds(), Body));
        Assert.True(WebhookSignature.Verify(Secret, Now.ToUnixTimeSeconds(), Body, expected, Now));
    }

    [Theory]
    [InlineData(-300, true)]
    [InlineData(-301, false)]
    [InlineData(300, true)]
    [InlineData(301, false)]
    public void A_signature_outside_the_replay_window_is_refused(int offsetSeconds, bool accepted)
    {
        var signedAt = Now.ToUnixTimeSeconds() + offsetSeconds;
        var signature = WebhookSignature.Sign(Secret, signedAt, Body);

        Assert.Equal(accepted, WebhookSignature.Verify(Secret, signedAt, Body, signature, Now));
    }

    [Fact]
    public void A_changed_body_timestamp_secret_or_signature_is_refused()
    {
        var at = Now.ToUnixTimeSeconds();
        var signature = WebhookSignature.Sign(Secret, at, Body);

        Assert.False(WebhookSignature.Verify(Secret, at, Encoding.UTF8.GetBytes("{}"), signature, Now));
        Assert.False(WebhookSignature.Verify(Secret, at + 1, Body, signature, Now));
        Assert.False(WebhookSignature.Verify(Encoding.UTF8.GetBytes("another-secret"), at, Body, signature, Now));
        Assert.False(WebhookSignature.Verify(Secret, at, Body, "not-hex", Now));
        Assert.False(WebhookSignature.Verify(Secret, at, Body, string.Empty, Now));
        Assert.False(WebhookSignature.Verify(Secret, long.MinValue, Body, signature, Now));
    }
}
