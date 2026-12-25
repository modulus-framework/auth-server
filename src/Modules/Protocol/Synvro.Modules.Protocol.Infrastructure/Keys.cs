using System.Collections.Concurrent;
using System.Security.Cryptography;
using Microsoft.IdentityModel.Tokens;

namespace Synvro.Modules.Protocol.Infrastructure;

/// <summary>
/// Signing and encryption credentials of an organization. Module 006 (key lifecycle, backed by OpenBao) replaces the interim implementation; the list order decides the signing key
/// (first signs) and every listed key is published in the JWKS, which is how rotation works (spike S1, E4).
/// </summary>
public interface IOrganizationKeyProvider
{
    IReadOnlyList<SigningCredentials> SigningCredentials(Guid organizationId);

    IReadOnlyList<EncryptingCredentials> EncryptionCredentials(Guid organizationId);
}

/// <summary>
/// <b>Interim, development only:</b> keys are generated in memory per organization and lost on restart. With more than one instance each would publish different keys, so a real
/// deployment must wait for module 006. ES256 for signing (ADR-003), RSA for the encryption of codes and refresh tokens.
/// </summary>
public sealed class InMemoryOrganizationKeyProvider : IOrganizationKeyProvider
{
    private sealed record Keys(IReadOnlyList<SigningCredentials> Signing, EncryptingCredentials Encryption);

    private readonly ConcurrentDictionary<Guid, Lazy<Keys>> _keys = new();

    public IReadOnlyList<SigningCredentials> SigningCredentials(Guid organizationId) => For(organizationId).Signing;

    public IReadOnlyList<EncryptingCredentials> EncryptionCredentials(Guid organizationId) => [For(organizationId).Encryption];

    private Keys For(Guid organizationId) => _keys.GetOrAdd(organizationId, id => new Lazy<Keys>(() => Create(id), LazyThreadSafetyMode.ExecutionAndPublication)).Value;

    private static Keys Create(Guid organizationId)
    {
        var signing = new ECDsaSecurityKey(ECDsa.Create(ECCurve.NamedCurves.nistP256)) { KeyId = $"{organizationId:N}"[..8] + "-" + Convert.ToHexString(RandomNumberGenerator.GetBytes(8)).ToLowerInvariant() };
        var rsa = new RsaSecurityKey(RSA.Create(2048)) { KeyId = $"{organizationId:N}"[..8] + "-" + Convert.ToHexString(RandomNumberGenerator.GetBytes(8)).ToLowerInvariant() };
        return new Keys(
            [new SigningCredentials(signing, SecurityAlgorithms.EcdsaSha256), new SigningCredentials(rsa, SecurityAlgorithms.RsaSha256)],
            new EncryptingCredentials(new RsaSecurityKey(RSA.Create(2048)), SecurityAlgorithms.RsaOAEP, SecurityAlgorithms.Aes256CbcHmacSha512));
    }
}
