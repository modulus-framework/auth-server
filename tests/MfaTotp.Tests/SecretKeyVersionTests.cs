using System.Security.Cryptography;
using Synvro.Modules.MfaTotp.Infrastructure;

namespace Synvro.Modules.MfaTotp.Tests;

/// <summary>FR-FND-005, AS-FND-11: the key that seals authenticator secrets is versioned, so a new key can take over while earlier records stay readable.</summary>
public class SecretKeyVersionTests
{
    private static readonly byte[] Plain = [1, 2, 3, 4, 5];
    private static readonly byte[] Context = [9, 9, 9];

    private static string Key(byte fill) => Convert.ToBase64String(Enumerable.Repeat(fill, 32).ToArray());

    private static AesGcmSecretProtector Protector(byte fill, int version = 1, params (string Version, string? Key)[] retired) =>
        new(new MfaSecretKeyOptions(Key(fill), version.ToString(System.Globalization.CultureInfo.InvariantCulture), retired.ToDictionary(r => r.Version, r => r.Key)));

    [Fact]
    [Trait("FR", "FR-FND-005")]
    [Trait("AS", "AS-FND-11")]
    public void A_record_sealed_with_the_old_key_opens_after_rotation_and_new_records_use_the_new_key()
    {
        var old = Protector(1);
        var sealedBefore = old.Protect(Plain, Context);

        var rotated = Protector(2, 2, ("1", Key(1)));
        var sealedAfter = rotated.Protect(Plain, Context);

        Assert.Equal(Plain, rotated.Unprotect(sealedBefore, Context));
        Assert.Equal(Plain, rotated.Unprotect(sealedAfter, Context));
        Assert.Equal(Plain, Protector(2, 2).Unprotect(sealedAfter, Context)); // the new record does not need the old key
        Assert.ThrowsAny<CryptographicException>(() => old.Unprotect(sealedAfter, Context));
    }

    /// <summary>Records written before versioning have the form <c>1 | nonce | tag | ciphertext</c> and are key version 1. While version 1 is current that form is still written, so the previous release can read it.</summary>
    [Fact]
    [Trait("FR", "FR-FND-005")]
    [Trait("AS", "AS-FND-11")]
    public void The_stored_form_of_key_version_one_is_unchanged()
    {
        var nonce = new byte[12];
        var cipher = new byte[Plain.Length];
        var tag = new byte[16];
        using (var aes = new AesGcm(Convert.FromBase64String(Key(1)), 16))
        {
            aes.Encrypt(nonce, Plain, cipher, tag, Context);
        }

        byte[] beforeVersioning = [1, .. nonce, .. tag, .. cipher];

        Assert.Equal(Plain, Protector(1).Unprotect(beforeVersioning, Context));
        Assert.Equal(Plain, Protector(2, 2, ("1", Key(1))).Unprotect(beforeVersioning, Context));
        var written = Protector(1).Protect(Plain, Context);
        Assert.Equal(1, written[0]);
        Assert.Equal(beforeVersioning.Length, written.Length);
    }

    [Fact]
    [Trait("FR", "FR-FND-005")]
    [Trait("AS", "AS-FND-11")]
    public void A_record_whose_key_was_removed_fails_naming_the_setting_to_restore()
    {
        var sealedBefore = Protector(2, 2).Protect(Plain, Context);

        var error = Assert.ThrowsAny<CryptographicException>(() => Protector(3, 3).Unprotect(sealedBefore, Context));

        Assert.Contains("Mfa:RetiredSecretKeys:2", error.Message, StringComparison.Ordinal);
    }

    [Theory]
    [Trait("FR", "FR-FND-005")]
    [Trait("AS", "AS-FND-11")]
    [InlineData("0", "Mfa:SecretKeyVersion")]
    [InlineData("256", "Mfa:SecretKeyVersion")]
    [InlineData("two", "Mfa:SecretKeyVersion")]
    public void An_invalid_key_version_is_refused(string version, string setting)
    {
        var error = Assert.Throws<InvalidOperationException>(() => new AesGcmSecretProtector(new MfaSecretKeyOptions(Key(1), version)));

        Assert.Contains(setting, error.Message, StringComparison.Ordinal);
    }

    [Theory]
    [Trait("FR", "FR-FND-005")]
    [Trait("AS", "AS-FND-11")]
    [InlineData("2", "same version as the current key")]
    [InlineData("x", "not a version")]
    public void A_retired_key_needs_its_own_valid_version(string retiredVersion, string why)
    {
        var error = Assert.Throws<InvalidOperationException>(() => Protector(2, 2, (retiredVersion, Key(1))));

        Assert.True(error.Message.Contains("Mfa:RetiredSecretKeys:" + retiredVersion, StringComparison.Ordinal), why + ": " + error.Message);
        Assert.DoesNotContain(Key(1), error.Message, StringComparison.Ordinal);
    }
}
