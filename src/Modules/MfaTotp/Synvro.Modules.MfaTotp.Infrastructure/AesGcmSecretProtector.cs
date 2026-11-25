using System.Security.Cryptography;
using Synvro.Modules.MfaTotp.Application;

namespace Synvro.Modules.MfaTotp.Infrastructure;

/// <summary>The 32-byte key of <c>Mfa:SecretKey</c> (base64). Interim until module 006 keeps it in OpenBao; without it nothing can be sealed or opened (fail closed).</summary>
public sealed record MfaSecretKeyOptions(string? Base64Key);

/// <summary>AES-256-GCM. Stored form: version (1) | nonce (12) | tag (16) | ciphertext. The context (organization and user) is authenticated data, so a row copied to another user does not open.</summary>
public sealed class AesGcmSecretProtector : ISecretProtector
{
    private const byte Version = 1;
    private const int NonceSize = 12;
    private const int TagSize = 16;
    private readonly byte[]? _key;

    public AesGcmSecretProtector(MfaSecretKeyOptions options)
    {
        ArgumentNullException.ThrowIfNull(options);
        if (!string.IsNullOrWhiteSpace(options.Base64Key))
        {
            try
            {
                var key = Convert.FromBase64String(options.Base64Key);
                _key = key.Length == 32 ? key : null;
            }
            catch (FormatException)
            {
                _key = null;
            }
        }
    }

    public byte[] Protect(byte[] plain, byte[] context)
    {
        var key = Key();
        var result = new byte[1 + NonceSize + TagSize + plain.Length];
        result[0] = Version;
        var nonce = result.AsSpan(1, NonceSize);
        RandomNumberGenerator.Fill(nonce);
        using var aes = new AesGcm(key, TagSize);
        aes.Encrypt(nonce, plain, result.AsSpan(1 + NonceSize + TagSize), result.AsSpan(1 + NonceSize, TagSize), context);
        return result;
    }

    public byte[] Unprotect(byte[] sealedValue, byte[] context)
    {
        var key = Key();
        if (sealedValue.Length < 1 + NonceSize + TagSize || sealedValue[0] != Version)
        {
            throw new CryptographicException("The sealed value is not valid.");
        }

        var plain = new byte[sealedValue.Length - 1 - NonceSize - TagSize];
        using var aes = new AesGcm(key, TagSize);
        aes.Decrypt(sealedValue.AsSpan(1, NonceSize), sealedValue.AsSpan(1 + NonceSize + TagSize), sealedValue.AsSpan(1 + NonceSize, TagSize), plain, context);
        return plain;
    }

    private byte[] Key() => _key ?? throw new InvalidOperationException("Setting 'Mfa:SecretKey' (base64, exactly 32 bytes) is required to enrol or verify authenticators.");
}
