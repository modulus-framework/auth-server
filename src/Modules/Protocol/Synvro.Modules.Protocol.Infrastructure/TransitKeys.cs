using System.Security.Cryptography;
using System.Text.Json;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.IdentityModel.Tokens;
using Synvro.BuildingBlocks.Application.Commands;
using Synvro.Modules.KeyLifecycle.Contracts;

namespace Synvro.Modules.Protocol.Infrastructure;

/// <summary>
/// A signing key whose private half lives in OpenBao (ADR-006). It carries only the public parameters, which is what the JWKS publishes and what validation uses; signing goes through
/// <see cref="TransitCryptoProviderFactory"/>. <see cref="PrivateKeyStatus"/> says <c>Exists</c> because OpenIddict refuses signing credentials it believes cannot sign.
/// </summary>
internal sealed class TransitEcdsaSecurityKey(ECDsa publicKey, string kid, Guid organizationId, IKeyDirectory directory) : ECDsaSecurityKey(publicKey)
{
    public Guid OrganizationId { get; } = organizationId;

    public IKeyDirectory Directory { get; } = directory;

    public override PrivateKeyStatus PrivateKeyStatus => PrivateKeyStatus.Exists;

    public override string KeyId { get; set; } = kid;
}

/// <summary>The RSA counterpart of <see cref="TransitEcdsaSecurityKey"/>, for the organization's <c>RS256</c> key.</summary>
internal sealed class TransitRsaSecurityKey(RSA publicKey, string kid, Guid organizationId, IKeyDirectory directory) : RsaSecurityKey(publicKey)
{
    public Guid OrganizationId { get; } = organizationId;

    public IKeyDirectory Directory { get; } = directory;

    public override PrivateKeyStatus PrivateKeyStatus => PrivateKeyStatus.Exists;

    public override string KeyId { get; set; } = kid;
}

internal sealed class TransitCryptoProviderFactory : CryptoProviderFactory
{
    public override SignatureProvider CreateForSigning(SecurityKey key, string algorithm) => (key, algorithm) switch
    {
        (TransitEcdsaSecurityKey ec, SecurityAlgorithms.EcdsaSha256) => new TransitSignatureProvider(ec, algorithm, ec.OrganizationId, ec.Directory,
            (input, signature) => ec.ECDsa.VerifyData(input, signature, HashAlgorithmName.SHA256, DSASignatureFormat.IeeeP1363FixedFieldConcatenation)),
        (TransitRsaSecurityKey rsa, SecurityAlgorithms.RsaSha256) => new TransitSignatureProvider(rsa, algorithm, rsa.OrganizationId, rsa.Directory,
            (input, signature) => rsa.Rsa.VerifyData(input, signature, HashAlgorithmName.SHA256, RSASignaturePadding.Pkcs1)),
        _ => base.CreateForSigning(key, algorithm),
    };

    public override SignatureProvider CreateForSigning(SecurityKey key, string algorithm, bool cacheProvider) => CreateForSigning(key, algorithm);

    public override void ReleaseSignatureProvider(SignatureProvider signatureProvider)
    {
        if (signatureProvider is TransitSignatureProvider)
        {
            signatureProvider.Dispose();
        }
        else
        {
            base.ReleaseSignatureProvider(signatureProvider);
        }
    }
}

/// <summary>One remote sign call per token. Verification (rarely needed on a signing key) uses the public key.</summary>
internal sealed class TransitSignatureProvider(SecurityKey key, string algorithm, Guid organizationId, IKeyDirectory directory, Func<byte[], byte[], bool> verify) : SignatureProvider(key, algorithm)
{
    public override byte[] Sign(byte[] input) => directory.Sign(organizationId, Key.KeyId, input);

    public override bool Sign(ReadOnlySpan<byte> data, Span<byte> destination, out int bytesWritten)
    {
        var signature = directory.Sign(organizationId, Key.KeyId, data);
        bytesWritten = signature.Length;
        if (destination.Length < signature.Length)
        {
            bytesWritten = 0;
            return false;
        }

        signature.CopyTo(destination);
        return true;
    }

    public override bool Verify(byte[] input, byte[] signature) => verify(input, signature);

    public override bool Verify(byte[] input, int inputOffset, int inputLength, byte[] signature, int signatureOffset, int signatureLength) =>
        verify(input.AsSpan(inputOffset, inputLength).ToArray(), signature.AsSpan(signatureOffset, signatureLength).ToArray());

    protected override void Dispose(bool disposing)
    {
    }
}

/// <summary>
/// Module 006's keys as module 007 consumes them: the Active key first (it signs), Retiring keys after (published, validation only). Codes and refresh tokens are encrypted with the organization's Transit-wrapped data key (see <see cref="EncryptionCredentials"/>).
/// </summary>
/// <summary>Stands in for the data key while OpenBao is unreachable. It can never encrypt or decrypt: every attempt is a <see cref="KeysUnavailableException"/>, so there is no weaker fallback.</summary>
internal sealed class UnavailableEncryptionKey : SymmetricSecurityKey
{
    public UnavailableEncryptionKey()
        : base(new byte[32])
    {
        CryptoProviderFactory = new UnavailableCryptoProviderFactory();
    }

    public override string KeyId { get; set; } = "unavailable";
}

internal sealed class UnavailableCryptoProviderFactory : CryptoProviderFactory
{
    private static KeysUnavailableException Unavailable() => new("The encryption key is not available.");

    public override KeyWrapProvider CreateKeyWrapProvider(SecurityKey key, string algorithm) => throw Unavailable();

    public override KeyWrapProvider CreateKeyWrapProviderForUnwrap(SecurityKey key, string algorithm) => throw Unavailable();

    public override bool IsSupportedAlgorithm(string algorithm, SecurityKey key) => true;
}

internal sealed class KeyChangeSubscription(IKeyDirectory directory, OrganizationOptionsCache cache) : Microsoft.Extensions.Hosting.IHostedService
{
    public Task StartAsync(CancellationToken cancellationToken)
    {
        directory.KeysChanged += cache.Invalidate;
        return Task.CompletedTask;
    }

    public Task StopAsync(CancellationToken cancellationToken)
    {
        directory.KeysChanged -= cache.Invalidate;
        return Task.CompletedTask;
    }
}

public static class TransitKeysExtensions
{
    /// <summary>Signs with the keys of module 006 (OpenBao Transit) instead of the in-memory development keys. Call before <c>AddProtocolModule</c>; needs <c>AddKeyLifecycleModule</c>.</summary>
    public static Microsoft.Extensions.DependencyInjection.IServiceCollection AddTransitSigningKeys(this Microsoft.Extensions.DependencyInjection.IServiceCollection services)
    {
        services.AddSingleton<IOrganizationKeyProvider, TransitOrganizationKeyProvider>();
        // A rotation or revocation rebuilds the issuer options: at once here, and on other instances at their next request (UseOrganizationKeyRefresh).
        services.AddSingleton<OrganizationOptionsCache>();
        services.AddHostedService<KeyChangeSubscription>();
        return services;
    }
}

public static class OrganizationKeyRefreshExtensions
{
    /// <summary>
    /// Before anything signs or validates for an organization, learns whether its keys changed elsewhere (FR-OPS-005, FR-KEY-004, ADR-005). One query per organization request; if PostgreSQL
    /// cannot answer, the request fails. Place it right after organization resolution.
    /// </summary>
    public static Microsoft.AspNetCore.Builder.IApplicationBuilder UseOrganizationKeyRefresh(this Microsoft.AspNetCore.Builder.IApplicationBuilder app) =>
        Microsoft.AspNetCore.Builder.UseExtensions.Use(app, async (Microsoft.AspNetCore.Http.HttpContext http, Microsoft.AspNetCore.Http.RequestDelegate next) =>
        {
            var services = http.RequestServices;
            if (((IOrganizationContextAccessor?)services.GetService(typeof(IOrganizationContextAccessor)))?.Current is { } organization
                && (IKeyDirectory?)services.GetService(typeof(IKeyDirectory)) is { } directory)
            {
                await directory.RefreshAsync(organization.OrganizationId.Value, http.RequestAborted);
            }

            await next(http);
        });
}

public sealed class TransitOrganizationKeyProvider(IKeyDirectory directory) : IOrganizationKeyProvider
{
    private static readonly TransitCryptoProviderFactory Factory = new();

    public IReadOnlyList<SigningCredentials> SigningCredentials(Guid organizationId)
    {
        var credentials = new List<SigningCredentials>();
        foreach (var published in directory.GetPublishedKeys(organizationId))
        {
            using var jwk = JsonDocument.Parse(published.PublicJwk);
            if (published.Algorithm == SecurityAlgorithms.RsaSha256)
            {
                var rsa = RSA.Create(new RSAParameters
                {
                    Modulus = Base64UrlEncoder.DecodeBytes(jwk.RootElement.GetProperty("n").GetString()),
                    Exponent = Base64UrlEncoder.DecodeBytes(jwk.RootElement.GetProperty("e").GetString()),
                });
                credentials.Add(new SigningCredentials(new TransitRsaSecurityKey(rsa, published.Kid, organizationId, directory), SecurityAlgorithms.RsaSha256) { CryptoProviderFactory = Factory });
                continue;
            }

            var ecdsa = ECDsa.Create(new ECParameters
            {
                Curve = ECCurve.NamedCurves.nistP256,
                Q = new ECPoint { X = Base64UrlEncoder.DecodeBytes(jwk.RootElement.GetProperty("x").GetString()), Y = Base64UrlEncoder.DecodeBytes(jwk.RootElement.GetProperty("y").GetString()) },
            });
            credentials.Add(new SigningCredentials(new TransitEcdsaSecurityKey(ecdsa, published.Kid, organizationId, directory), SecurityAlgorithms.EcdsaSha256) { CryptoProviderFactory = Factory });
        }

        return credentials;
    }

    /// <summary>
    /// AES-256 key wrapping (<c>A256KW</c>) with a data key that OpenBao Transit generated and wraps (ADR-006 envelope encryption). The Active key is listed first and encrypts;
    /// Retiring keys stay listed so tokens issued before a rotation still decrypt. The <c>kid</c> in the JWE header selects the key.
    /// </summary>
    public IReadOnlyList<EncryptingCredentials> EncryptionCredentials(Guid organizationId)
    {
        try
        {
            return [.. directory.GetEncryptionKeys(organizationId).Select(k => new EncryptingCredentials(new SymmetricSecurityKey(k.Key) { KeyId = k.Kid }, SecurityAlgorithms.Aes256KW, SecurityAlgorithms.Aes256CbcHmacSha512))];
        }
        catch (KeysUnavailableException)
        {
            // OpenBao cannot unwrap right now. The options still have to build so discovery and the JWKS keep working (AS-KEY-10); anything that needs to encrypt or decrypt fails with 503 through this key.
            return [new EncryptingCredentials(new UnavailableEncryptionKey(), SecurityAlgorithms.Aes256KW, SecurityAlgorithms.Aes256CbcHmacSha512)];
        }
    }
}
