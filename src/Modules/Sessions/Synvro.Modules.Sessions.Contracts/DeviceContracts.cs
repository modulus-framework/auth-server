using System.Text.Json.Serialization;
using Synvro.BuildingBlocks.Domain;

namespace Synvro.Modules.Sessions.Contracts;

/// <summary>What a challenge is for. A signature made for one purpose serves no other.</summary>
public enum DeviceProofPurpose
{
    Enroll,
    SignIn,
    Approve,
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

    /// <summary>A pending request is withdrawn, an approved or suspended device revoked. The value is the sessions that ended with it; null when there is nothing of theirs to remove.</summary>
    Task<IReadOnlyList<Guid>?> RevokeOwnAsync(Guid organization, Guid user, Guid device, CancellationToken cancellationToken);
}

/// <summary>Approving a Pending device from an Approved device of the same person (FR-SES-009): the approver's id, the challenge and the signature by the approver's key.</summary>
public sealed record DeviceApproval(Guid ApproverDeviceId, Guid ChallengeId, string Signature);

/// <summary>Approval from an existing device. The person's approved device signs; the target must be Pending and never the approver.</summary>
public interface IDeviceApprovals
{
    /// <summary>A challenge for the approving device to sign, bound to this person, the approver and the target. 60 seconds, single use.</summary>
    Task<Result<DeviceChallenge>> ApprovalChallengeAsync(Guid organization, Guid user, Guid approver, Guid target, CancellationToken cancellationToken);

    Task<Result<DeviceDto>> ApproveAsync(Guid organization, Guid user, string issuer, Guid target, DeviceApproval approval, CancellationToken cancellationToken);
}

/// <summary>A device's public key as a JWK: <c>EC</c> on <c>P-256</c>, coordinates base64url.</summary>
public sealed record DevicePublicKey(string Kty, string Crv, string X, string Y);

/// <summary>A single-use server challenge (ADR-019): 60 seconds, for one person and one purpose.</summary>
public sealed record DeviceChallenge(Guid Id, string Nonce, DateTimeOffset ExpiresAt);

/// <summary>A signature by the device's private key over the challenge, the issuer and the person. Base64url, the two halves of the ECDSA signature as WebCrypto gives them.</summary>
public sealed record DeviceProof(Guid ChallengeId, string Nonce, string Signature);

/// <summary>Enrolls a device. A <paramref name="Code"/> from an administrator (FR-SES-009) approves it at once; without one the request waits for approval, or is refused where the organization approves by code.</summary>
public sealed record DeviceEnrollmentRequest(DevicePublicKey PublicKey, DeviceProof Proof, string Label, string? Code = null);

/// <summary>An enrollment code as issued: shown once. Its hash is all that is stored.</summary>
public sealed record EnrollmentCodeDto(string Code, DateTimeOffset ExpiresAt);

/// <summary><c>Device</c> of the contract. The public key itself is not given out.</summary>
public sealed record DeviceDto(
    Guid Id, string Label, string State, string ProofType, string KeyThumbprint, DateTimeOffset RequestedAt,
    [property: JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] DateTimeOffset? DecidedAt,
    [property: JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] DateTimeOffset? LastProofAt);

/// <summary>Data of the <c>device.*</c> events: ids only, and on <c>device.enrollment_requested</c> whether the registration was left <paramref name="Waiting"/> for approval.</summary>
public sealed record DeviceChanged(Guid DeviceId, Guid UserId, bool Waiting = false);

/// <summary><c>DevicePolicy</c> of the contract. <c>mode</c> is <c>off</c>, <c>monitor</c> or <c>enforce</c>.</summary>
public sealed record DevicePolicyDto(
    string Mode, string ApprovalMode, int MaxDevicesPerUser, [property: JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] string? Reason, [property: JsonIgnore] int Version);

/// <summary>Data of <c>device.access_denied</c>: <c>enforced</c> is false in monitor mode, where the person was let in (FR-SES-011).</summary>
public sealed record DeviceAccessDenied(Guid UserId, bool Enforced);

/// <summary>What the device page needs: the messages a key is asked to sign. <c>Token</c> names the pending sign-in and belongs in a cookie, not in the page.</summary>
public sealed record DeviceStepPage(Guid UserId, bool Enforced, string SignInNonce, string SignInMessage, DeviceChallenge Enrollment, string EnrollmentMessage, string ApprovalMode);

/// <summary>What the page sent back. <c>Step</c> is <c>prove</c>, <c>enroll</c> or <c>continue</c>.</summary>
public sealed record DeviceAnswer(
    string Step, DevicePublicKey? PublicKey, string? SignInNonce, Guid EnrollmentChallengeId, string? EnrollmentNonce, string? Signature, string? Label, string? Code = null);

public enum DeviceOutcome
{
    /// <summary>A session may be created, bound to <c>DeviceId</c> when there is one. The pending sign-in is used up.</summary>
    Allowed,

    /// <summary>This browser has no registration that could be approved: offer one. No session.</summary>
    EnrollmentRequired,

    /// <summary>Registered and not yet decided. No session.</summary>
    Waiting,

    /// <summary>The generic <c>device_not_authorized</c>. No session.</summary>
    Denied,

    /// <summary>The proof was wrong or late; the page may be shown again with a new challenge.</summary>
    Retry,

    /// <summary>There is no pending sign-in: start again with the password.</summary>
    Expired,
}

public sealed record DeviceVerdict(DeviceOutcome Outcome, Guid UserId = default, IReadOnlyList<string>? Amr = null, Guid? DeviceId = null, string? Error = null);

/// <summary>
/// FR-SES-007 (FR-AUT-009): the step between a completed authentication and a session. Consumed by module 009; every use of a session is checked against the policy again by module 011.
/// </summary>
public interface IDeviceGate
{
    /// <summary>A token for the pending sign-in when the organization's policy asks for this step; null when device lock is off.</summary>
    Task<string?> BeginAsync(Guid organization, Guid user, IReadOnlyList<string> amr, CancellationToken cancellationToken);

    /// <summary>Fresh challenges for the pending sign-in; null when there is none.</summary>
    Task<DeviceStepPage?> PageAsync(Guid organization, string? token, string issuer, CancellationToken cancellationToken);

    Task<DeviceVerdict> AnswerAsync(Guid organization, string? token, string issuer, DeviceAnswer answer, CancellationToken cancellationToken);
}

/// <summary>Payload of <c>device.policy_reset</c> (FR-SES-015): asked for, or done. Ids only.</summary>
public sealed record DevicePolicyResetChanged(Guid RequestId, bool Completed);
