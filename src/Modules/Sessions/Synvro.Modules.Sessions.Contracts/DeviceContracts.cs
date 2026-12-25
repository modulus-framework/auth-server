using System.Text.Json.Serialization;
using Synvro.BuildingBlocks.Domain;

namespace Synvro.Modules.Sessions.Contracts;

/// <summary>What a challenge is for. A signature made for one purpose serves no other.</summary>
public enum DeviceProofPurpose
{
    Enroll,
    SignIn,
}

/// <summary>Enrolling a device, consumed by module 009 once a person has fully authenticated (FR-SES-005, FR-SES-009).</summary>
public interface IDeviceEnrollment
{
    Task<DeviceChallenge> ChallengeAsync(Guid organization, Guid user, DeviceProofPurpose purpose, CancellationToken cancellationToken);

    /// <summary>Registers a Pending device and no session. The value is the registration's id.</summary>
    Task<Result<Guid>> RequestAsync(Guid organization, Guid user, string issuer, DeviceEnrollmentRequest request, CancellationToken cancellationToken);
}

/// <summary>A person's own devices (FR-SES-010).</summary>
public interface IAccountDevices
{
    Task<IReadOnlyList<DeviceDto>> ListOwnAsync(Guid organization, Guid user, CancellationToken cancellationToken);

    /// <summary>A pending request is withdrawn, an approved or suspended device revoked. False when there is nothing of theirs to remove.</summary>
    Task<bool> RevokeOwnAsync(Guid organization, Guid user, Guid device, CancellationToken cancellationToken);
}

/// <summary>A device's public key as a JWK: <c>EC</c> on <c>P-256</c>, coordinates base64url.</summary>
public sealed record DevicePublicKey(string Kty, string Crv, string X, string Y);

/// <summary>A single-use server challenge (ADR-019): 60 seconds, for one person and one purpose.</summary>
public sealed record DeviceChallenge(Guid Id, string Nonce, DateTimeOffset ExpiresAt);

/// <summary>A signature by the device's private key over the challenge, the issuer and the person. Base64url, the two halves of the ECDSA signature as WebCrypto gives them.</summary>
public sealed record DeviceProof(Guid ChallengeId, string Nonce, string Signature);

public sealed record DeviceEnrollmentRequest(DevicePublicKey PublicKey, DeviceProof Proof, string Label);

/// <summary><c>Device</c> of the contract. The public key itself is not given out.</summary>
public sealed record DeviceDto(
    Guid Id, string Label, string State, string ProofType, string KeyThumbprint, DateTimeOffset RequestedAt,
    [property: JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] DateTimeOffset? DecidedAt,
    [property: JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] DateTimeOffset? LastProofAt);

/// <summary>Data of the <c>device.*</c> events: ids only.</summary>
public sealed record DeviceChanged(Guid DeviceId, Guid UserId);
