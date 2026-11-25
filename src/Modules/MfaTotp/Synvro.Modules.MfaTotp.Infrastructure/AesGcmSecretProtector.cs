using System.Security.Cryptography;
using Synvro.Modules.MfaTotp.Application;

namespace Synvro.Modules.MfaTotp.Infrastructure;

/// <summary>
/// The keys that seal authenticator secrets: <c>Mfa:SecretKey</c> (base64, exactly 32 bytes) with its version <c>Mfa:SecretKeyVersion</c> (1 to 255, default 1), and
/// <c>Mfa:RetiredSecretKeys:&lt;version&gt;</c> for earlier keys that stored records still need. Interim until module 006 keeps them in OpenBao.
/// </summary>
public sealed record MfaSecretKeyOptions(string? Base64Key, string? Version = null, IReadOnlyDictionary<string, string?>? Retired = null);

/// <summary>
/// AES-256-GCM. Stored forms: <c>1 | nonce (12) | tag (16) | ciphertext</c> for key version 1 (the form used before keys had versions, so records and the previous release stay compatible),
/// otherwise <c>2 | key version (1) | nonce | tag | ciphertext</c>. The context (organization and user) is authenticated data, so a row copied to another user does not open.
/// Construction fails on any missing or unusable key, which stops the host (FR-FND-005); messages name the setting and never its value.
/// </summary>
public sealed class AesGcmSecretProtector : ISecretProtector
{
    private const byte KeyVersionOneForm = 1;
    private const byte VersionedForm = 2;
    private const int KeySize = 32;
    private const int NonceSize = 12;
    private const int TagSize = 16;
    private readonly Dictionary<byte, byte[]> _keys = [];
    private readonly byte _current;

    public AesGcmSecretProtector(MfaSecretKeyOptions options)
    {
        ArgumentNullException.ThrowIfNull(options);
        _current = string.IsNullOrWhiteSpace(options.Version) ? (byte)1 : VersionOf(options.Version, "Mfa:SecretKeyVersion");
        _keys[_current] = KeyOf(options.Base64Key, "Mfa:SecretKey");
        foreach (var (version, value) in options.Retired ?? new Dictionary<string, string?>())
        {
            var name = "Mfa:RetiredSecretKeys:" + version;
            if (!_keys.TryAdd(VersionOf(version, name), KeyOf(value, name)))
            {
                throw new InvalidOperationException($"Setting '{name}' has the version of another configured key.");
            }
        }
    }

    public byte[] Protect(byte[] plain, byte[] context)
    {
        ArgumentNullException.ThrowIfNull(plain);
        byte[] header = _current == 1 ? [KeyVersionOneForm] : [VersionedForm, _current];
        var result = new byte[header.Length + NonceSize + TagSize + plain.Length];
        header.CopyTo(result, 0);
        var nonce = result.AsSpan(header.Length, NonceSize);
        RandomNumberGenerator.Fill(nonce);
        using var aes = new AesGcm(_keys[_current], TagSize);
        aes.Encrypt(nonce, plain, result.AsSpan(header.Length + NonceSize + TagSize), result.AsSpan(header.Length + NonceSize, TagSize), context);
        return result;
    }

    public byte[] Unprotect(byte[] sealedValue, byte[] context)
    {
        ArgumentNullException.ThrowIfNull(sealedValue);
        var (header, version) = sealedValue switch
        {
            [KeyVersionOneForm, ..] => (1, (byte)1),
            [VersionedForm, var v, ..] => (2, v),
            _ => throw Invalid(),
        };
        if (sealedValue.Length < header + NonceSize + TagSize)
        {
            throw Invalid();
        }

        if (!_keys.TryGetValue(version, out var key))
        {
            throw new CryptographicException($"The record was sealed with MFA key version {version}, which is not configured. Restore it as 'Mfa:RetiredSecretKeys:{version}'.");
        }

        var plain = new byte[sealedValue.Length - header - NonceSize - TagSize];
        using var aes = new AesGcm(key, TagSize);
        aes.Decrypt(sealedValue.AsSpan(header, NonceSize), sealedValue.AsSpan(header + NonceSize + TagSize), sealedValue.AsSpan(header + NonceSize, TagSize), plain, context);
        return plain;

        static CryptographicException Invalid() => new("The sealed value is not valid.");
    }

    private static byte VersionOf(string value, string name) =>
        byte.TryParse(value, System.Globalization.NumberStyles.None, System.Globalization.CultureInfo.InvariantCulture, out var version) && version > 0
            ? version
            : throw new InvalidOperationException($"Setting '{name}' must be a key version from 1 to 255.");

    private static byte[] KeyOf(string? value, string name)
    {
        var invalid = new InvalidOperationException($"Setting '{name}' is required: base64 of exactly {KeySize} random bytes.");
        if (string.IsNullOrWhiteSpace(value))
        {
            throw invalid;
        }

        var buffer = new byte[value.Length];
        return Convert.TryFromBase64String(value, buffer, out var written) && written == KeySize ? buffer[..written] : throw invalid;
    }
}
