using System.Security.Cryptography;
using System.Text;
using Synvro.BuildingBlocks.Application;
using Synvro.BuildingBlocks.Application.Commands;
using Synvro.BuildingBlocks.Application.Events;
using Synvro.BuildingBlocks.Domain;
using Synvro.BuildingBlocks.Organizations;
using Synvro.Modules.Protocol.Contracts;
using Synvro.Modules.Sessions.Contracts;
using Synvro.Modules.UsersCredentials.Contracts;

namespace Synvro.Modules.Sessions.Application;

/// <summary>State names of <c>docs/architecture/state-machines.md</c>.</summary>
public static class DeviceStates
{
    public const string Pending = "Pending";
    public const string Approved = "Approved";
    public const string Suspended = "Suspended";
    public const string Revoked = "Revoked";
    public const string Rejected = "Rejected";
    public const string Expired = "Expired";
}

public static class DeviceProofs
{
    /// <summary>What the device signs: the purpose, the organization's issuer, the person, the challenge and its nonce, one per line (ADR-019).</summary>
    public static string Message(DeviceProofPurpose purpose, string issuer, Guid userId, Guid challengeId, string nonce) =>
        $"synvro-device-proof-v1\n{(purpose == DeviceProofPurpose.Enroll ? "enroll" : "sign-in")}\n{issuer}\n{userId}\n{challengeId}\n{nonce}";

    /// <summary>False for anything that is not a point on P-256 and a signature of the message by its private key.</summary>
    public static bool Verify(DevicePublicKey key, string message, string signature)
    {
        if (key is not { Kty: "EC", Crv: "P-256" } || Decode(key.X) is not { Length: 32 } x || Decode(key.Y) is not { Length: 32 } y || Decode(signature) is not { Length: 64 } signed)
        {
            return false;
        }

        try
        {
            using var ecdsa = ECDsa.Create(new ECParameters { Curve = ECCurve.NamedCurves.nistP256, Q = new ECPoint { X = x, Y = y } });
            return ecdsa.VerifyData(Encoding.UTF8.GetBytes(message), signed, HashAlgorithmName.SHA256);
        }
        catch (Exception exception) when (exception is CryptographicException or PlatformNotSupportedException)
        {
            // A point that is not on the curve: Linux says CryptographicException, Windows PlatformNotSupportedException. Either is a refusal, not a server error.
            return false;
        }
    }

    /// <summary>The JWK thumbprint of RFC 7638.</summary>
    public static string Thumbprint(DevicePublicKey key)
    {
        ArgumentNullException.ThrowIfNull(key);
        return Encode(SHA256.HashData(Encoding.UTF8.GetBytes($$"""{"crv":"{{key.Crv}}","kty":"{{key.Kty}}","x":"{{key.X}}","y":"{{key.Y}}"}""")));
    }

    /// <summary>What the approving device signs: the purpose, the issuer, the person, the challenge and its nonce, and the device being approved (ADR-019).</summary>
    public static string ApprovalMessage(string issuer, Guid userId, Guid challengeId, string nonce, Guid targetDeviceId) =>
        $"synvro-device-proof-v1\napprove\n{issuer}\n{userId}\n{challengeId}\n{nonce}\n{targetDeviceId}";

    public static string Encode(byte[] value) => Convert.ToBase64String(value).TrimEnd('=').Replace('+', '-').Replace('/', '_');

    private static byte[]? Decode(string? value)
    {
        if (value is null || value.Length > 100 || value.Any(c => !(char.IsAsciiLetterOrDigit(c) || c is '-' or '_')))
        {
            return null;
        }

        var text = value.Replace('-', '+').Replace('_', '/');
        var bytes = new byte[100];
        return Convert.TryFromBase64String(text.PadRight((text.Length + 3) / 4 * 4, '='), bytes, out var written) ? bytes[..written] : null;
    }
}

/// <summary>A registration as stored. <see cref="StateAt"/> is what it counts as: a request past its time is Expired whether or not anything has written that.</summary>
public sealed record DeviceRecord(
    Guid Id, Guid UserId, string State, string ProofType, DevicePublicKey PublicKey, string Thumbprint, string Label,
    DateTimeOffset RequestedAt, DateTimeOffset? ExpiresAt, DateTimeOffset? DecidedAt, DateTimeOffset? LastProofAt)
{
    public string StateAt(DateTimeOffset now) => State == DeviceStates.Pending && now >= ExpiresAt ? DeviceStates.Expired : State;

    public DeviceDto ToDto(DateTimeOffset now) => new(Id, Label, StateAt(now), ProofType, Thumbprint, RequestedAt, DecidedAt, LastProofAt);
}

/// <summary>The device registry of an organization, inside the current unit of work.</summary>
public interface IDeviceStore
{
    /// <summary>Stores a challenge for approval by <paramref name="approver"/> of <paramref name="target"/>, with its nonce, which the signature covers.</summary>
    Task AddApprovalChallengeAsync(Guid organization, Guid id, Guid user, Guid approver, Guid target, string nonce, DateTimeOffset now, DateTimeOffset expiresAt, CancellationToken cancellationToken);

    /// <summary>Removes the approval challenge when it names this person, approver and target and is in time, and returns its nonce. At most one caller gets it.</summary>
    Task<string?> TakeApprovalChallengeAsync(Guid organization, Guid user, Guid id, Guid approver, Guid target, DateTimeOffset now, CancellationToken cancellationToken);

    Task AddChallengeAsync(Guid organization, Guid user, DeviceProofPurpose purpose, Guid id, byte[] nonceHash, DateTimeOffset now, DateTimeOffset expiresAt, CancellationToken cancellationToken);

    /// <summary>Removes the challenge and answers whether it was this person's, for this purpose, with this nonce and in time. At most one caller gets true.</summary>
    Task<bool> TakeChallengeAsync(Guid organization, Guid user, DeviceProofPurpose purpose, Guid id, byte[] nonceHash, DateTimeOffset now, CancellationToken cancellationToken);

    /// <summary>Holds the person's registrations until the transaction ends, so that the limit cannot be passed by two requests at once.</summary>
    Task LockPersonAsync(Guid organization, Guid user, CancellationToken cancellationToken);

    /// <summary>Those still in use or waiting first, then the history, newest first; at most 100.</summary>
    Task<IReadOnlyList<DeviceRecord>> ListAsync(Guid organization, Guid user, CancellationToken cancellationToken);

    /// <summary>The people with an Approved device, and those with a request still waiting.</summary>
    Task<(IReadOnlySet<Guid> Approved, IReadOnlySet<Guid> Pending)> HoldersAsync(Guid organization, DateTimeOffset now, CancellationToken cancellationToken);

    /// <summary>False when the key is already registered in the organization.</summary>
    Task<bool> AddAsync(Guid organization, DeviceRecord device, CancellationToken cancellationToken);

    Task SetStateAsync(Guid organization, Guid device, string state, Guid by, DateTimeOffset now, CancellationToken cancellationToken);

    Task MarkProvenAsync(Guid organization, Guid device, DateTimeOffset now, CancellationToken cancellationToken);

    /// <summary>Stores the hash of a code for a person, expiring. Codes of the person that expired unused are removed.</summary>
    Task AddEnrollmentCodeAsync(Guid organization, Guid id, Guid user, byte[] codeHash, Guid issuedBy, DateTimeOffset now, DateTimeOffset expiresAt, CancellationToken cancellationToken);

    /// <summary>Uses up the person's code with this hash, for this device. Only a code that is unused and not expired counts; at most one caller gets true.</summary>
    Task<bool> TakeEnrollmentCodeAsync(Guid organization, Guid user, byte[] codeHash, Guid device, DateTimeOffset now, CancellationToken cancellationToken);

    /// <summary>Ends the open sessions created on the device and returns them.</summary>
    Task<IReadOnlyList<Guid>> EndSessionsAsync(Guid organization, Guid device, DateTimeOffset now, CancellationToken cancellationToken);

    /// <summary>The organization's policy; off, admin approval and three devices when it was never set.</summary>
    Task<DevicePolicyDto> GetPolicyAsync(Guid organization, CancellationToken cancellationToken);

    /// <returns>False when <paramref name="version"/> is no longer the stored one.</returns>
    Task<bool> SavePolicyAsync(Guid organization, DevicePolicyDto policy, int version, DateTimeOffset now, CancellationToken cancellationToken);

    Task AddSignInAsync(Guid organization, PendingSignIn signIn, DateTimeOffset now, CancellationToken cancellationToken);

    Task<PendingSignIn?> FindSignInAsync(Guid organization, Guid id, byte[] secretHash, DateTimeOffset now, CancellationToken cancellationToken);

    Task SetNonceAsync(Guid organization, Guid id, byte[] nonceHash, DateTimeOffset now, CancellationToken cancellationToken);

    /// <summary>Uses up the nonce. Null when it is not the pending one; otherwise when it was handed out. At most one caller gets it.</summary>
    Task<DateTimeOffset?> TakeNonceAsync(Guid organization, Guid id, byte[] nonceHash, CancellationToken cancellationToken);

    /// <summary>Ends the pending sign-in. At most one caller gets true.</summary>
    Task<bool> RemoveSignInAsync(Guid organization, Guid id, CancellationToken cancellationToken);
}

/// <summary>A completed authentication waiting for its device (FR-SES-007).</summary>
public sealed record PendingSignIn(Guid Id, Guid UserId, byte[] SecretHash, IReadOnlyList<string> Amr, DateTimeOffset ExpiresAt);

public static class DeviceModes
{
    public const string Off = "off";
    public const string Monitor = "monitor";
    public const string Enforce = "enforce";
}

/// <summary><c>approval_mode</c> of FR-SES-006. An administrator and an enrollment code approve in every mode; another device of the person only in <see cref="ExistingDevice"/>.</summary>
public static class DeviceApprovalModes
{
    public const string Admin = "admin";
    public const string ExistingDevice = "existing-device";
    public const string EnrollmentCode = "enrollment-code";
}

internal static class DeviceErrors
{
    public static Error NoSuchDevice => Error.NotFound("device.not_found", "No such device.");

    public static Error Proof => Error.Validation("device.proof_invalid", "The device did not prove possession of its key.");

    /// <summary>An administrator may not approve a device of their own: another administrator must (decided 2026-12-26).</summary>
    public static Error SelfApproval => Error.Forbidden("device.self_approval", "An administrator cannot approve their own device. Another administrator must approve it.");

    public static Error ApproverInvalid => Error.Forbidden("device.approver_invalid", "Only an approved device of the same person, other than the one being approved, can approve it.");

    public static Error ApprovalModeForbidden => Error.Forbidden("device.approval_mode_forbidden", "This organization does not let one device approve another. Ask your administrator.");

    public static Error EnrollmentCode => Error.Validation("device.enrollment_code_invalid", "The enrollment code is wrong, already used or expired. Ask your administrator for a new one.");

    public static Error EnrollmentCodeRequired => Error.Validation("device.enrollment_code_required", "This organization approves devices with an enrollment code. Ask your administrator for one.");
}

/// <summary>Enrolling a device and a person's own devices (FR-SES-005, FR-SES-010). Each call is its own unit of work.</summary>
public sealed class DeviceEnrollment(IDeviceStore store, IUnitOfWork unitOfWork, IAuditWriter audit, IEventOutbox outbox, ICorrelationContext correlation, IClock clock)
    : IDeviceEnrollment, IAccountDevices, IDeviceApprovals
{
    public static readonly TimeSpan PendingLifetime = TimeSpan.FromHours(72);

    public static readonly TimeSpan ChallengeLifetime = TimeSpan.FromSeconds(60);

    public async Task<DeviceChallenge> ChallengeAsync(Guid organization, Guid user, DeviceProofPurpose purpose, CancellationToken cancellationToken)
    {
        var now = clock.UtcNow;
        var challenge = new DeviceChallenge(Guid.CreateVersion7(), DeviceProofs.Encode(RandomNumberGenerator.GetBytes(32)), now + ChallengeLifetime);
        await unitOfWork.BeginAsync(cancellationToken);
        await store.AddChallengeAsync(organization, user, purpose, challenge.Id, Hash(challenge.Nonce), now, challenge.ExpiresAt, cancellationToken);
        await unitOfWork.CommitAsync(cancellationToken);
        return challenge;
    }

    /// <summary>The caller has fully authenticated <paramref name="user"/>.</summary>
    public async Task<Result<Guid>> RequestAsync(Guid organization, Guid user, string issuer, DeviceEnrollmentRequest request, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(request);
        var now = clock.UtcNow;
        var label = request.Label?.Trim();
        if (string.IsNullOrEmpty(label) || label.Length > 100 || label.Any(char.IsControl))
        {
            return Result.Failure<Guid>(Error.Validation("device.label_invalid", "A name of at most 100 characters is needed for the device."));
        }

        // The challenge is spent whatever comes of the rest.
        await unitOfWork.BeginAsync(cancellationToken);
        var taken = await store.TakeChallengeAsync(organization, user, DeviceProofPurpose.Enroll, request.Proof.ChallengeId, Hash(request.Proof.Nonce ?? string.Empty), now, cancellationToken);
        await unitOfWork.CommitAsync(cancellationToken);
        if (!taken || !DeviceProofs.Verify(request.PublicKey, DeviceProofs.Message(DeviceProofPurpose.Enroll, issuer, user, request.Proof.ChallengeId, request.Proof.Nonce!), request.Proof.Signature))
        {
            return Result.Failure<Guid>(DeviceErrors.Proof);
        }

        // A code is what a typed value is compared as; one that matches nothing is refused below, with the rest.
        var code = request.Code is null ? null : EnrollmentCodes.Normalize(request.Code);
        await unitOfWork.BeginAsync(cancellationToken);
        await store.LockPersonAsync(organization, user, cancellationToken);
        var policy = await store.GetPolicyAsync(organization, cancellationToken);
        var held = (await store.ListAsync(organization, user, cancellationToken))
            .Count(d => d.StateAt(now) is DeviceStates.Pending or DeviceStates.Approved or DeviceStates.Suspended);
        var device = new DeviceRecord(
            Guid.CreateVersion7(), user, DeviceStates.Pending, "webcrypto-p256", request.PublicKey, DeviceProofs.Thumbprint(request.PublicKey), label, now, now + PendingLifetime, null, null);
        var refused = code is null && policy.ApprovalMode == DeviceApprovalModes.EnrollmentCode
            ? DeviceErrors.EnrollmentCodeRequired
            : held >= policy.MaxDevicesPerUser
                ? Error.Conflict("device.limit_reached", $"A person has at most {policy.MaxDevicesPerUser} devices. Remove one first.")
                : await store.AddAsync(organization, device, cancellationToken) ? null : Error.Conflict("device.key_registered", "This device's key is already registered.");
        if (refused is null && code is not null && !await store.TakeEnrollmentCodeAsync(organization, user, EnrollmentCodes.Hash(code), device.Id, now, cancellationToken))
        {
            refused = DeviceErrors.EnrollmentCode;
        }

        if (refused is not null)
        {
            await unitOfWork.RollbackAsync(cancellationToken);
            return Result.Failure<Guid>(refused);
        }

        if (code is not null)
        {
            // The administrator's code is the approval (FR-SES-009): the device is Approved, at once.
            await store.SetStateAsync(organization, device.Id, DeviceStates.Approved, user, now, cancellationToken);
            await RecordAsync(organization, user, "device.enrollment_code_use", "device.approved", device.Id, now, cancellationToken);
        }

        await RecordAsync(organization, user, "device.enrollment_request", "device.enrollment_requested", device.Id, now, cancellationToken, waiting: code is null);
        await unitOfWork.CommitAsync(cancellationToken);
        return Result.Success(device.Id);
    }

    public async Task<Result<DeviceChallenge>> ApprovalChallengeAsync(Guid organization, Guid user, Guid approver, Guid target, CancellationToken cancellationToken)
    {
        var now = clock.UtcNow;
        await unitOfWork.BeginAsync(cancellationToken);
        await store.LockPersonAsync(organization, user, cancellationToken);
        if ((await store.GetPolicyAsync(organization, cancellationToken)).ApprovalMode != DeviceApprovalModes.ExistingDevice)
        {
            await unitOfWork.RollbackAsync(cancellationToken);
            return Result.Failure<DeviceChallenge>(DeviceErrors.ApprovalModeForbidden);
        }

        var devices = await store.ListAsync(organization, user, cancellationToken);
        if (devices.FirstOrDefault(d => d.Id == target) is not { } targetDevice)
        {
            await unitOfWork.RollbackAsync(cancellationToken);
            return Result.Failure<DeviceChallenge>(DeviceErrors.NoSuchDevice);
        }

        // Only an Approved device of this person, and never the target itself, may ask for or give an approval.
        if (approver == target || devices.FirstOrDefault(d => d.Id == approver) is not { } approverDevice || approverDevice.StateAt(now) != DeviceStates.Approved)
        {
            await unitOfWork.RollbackAsync(cancellationToken);
            return Result.Failure<DeviceChallenge>(DeviceErrors.ApproverInvalid);
        }

        if (targetDevice.StateAt(now) != DeviceStates.Pending)
        {
            await unitOfWork.RollbackAsync(cancellationToken);
            return Result.Failure<DeviceChallenge>(Error.Conflict("device.state_invalid", $"The device is {targetDevice.StateAt(now)}."));
        }

        var challenge = new DeviceChallenge(Guid.CreateVersion7(), DeviceProofs.Encode(RandomNumberGenerator.GetBytes(32)), now + ChallengeLifetime);
        await store.AddApprovalChallengeAsync(organization, challenge.Id, user, approver, target, challenge.Nonce, now, challenge.ExpiresAt, cancellationToken);
        await unitOfWork.CommitAsync(cancellationToken);
        return Result.Success(challenge);
    }

    public async Task<Result<DeviceDto>> ApproveAsync(Guid organization, Guid user, string issuer, Guid target, DeviceApproval approval, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(approval);
        var now = clock.UtcNow;

        // The challenge is spent whatever comes of the rest, so that it cannot be tried twice.
        await unitOfWork.BeginAsync(cancellationToken);
        // Read again here: the policy may have changed since the challenge was handed out.
        if ((await store.GetPolicyAsync(organization, cancellationToken)).ApprovalMode != DeviceApprovalModes.ExistingDevice)
        {
            await unitOfWork.RollbackAsync(cancellationToken);
            return Result.Failure<DeviceDto>(DeviceErrors.ApprovalModeForbidden);
        }

        var nonce = await store.TakeApprovalChallengeAsync(organization, user, approval.ChallengeId, approval.ApproverDeviceId, target, now, cancellationToken);
        await unitOfWork.CommitAsync(cancellationToken);
        if (nonce is null)
        {
            return Result.Failure<DeviceDto>(DeviceErrors.Proof);
        }

        await unitOfWork.BeginAsync(cancellationToken);
        await store.LockPersonAsync(organization, user, cancellationToken);
        var devices = await store.ListAsync(organization, user, cancellationToken);
        var targetDevice = devices.FirstOrDefault(d => d.Id == target);
        var approverDevice = devices.FirstOrDefault(d => d.Id == approval.ApproverDeviceId);
        if (targetDevice is null || approverDevice is null || approverDevice.StateAt(now) != DeviceStates.Approved || approval.ApproverDeviceId == target)
        {
            await unitOfWork.RollbackAsync(cancellationToken);
            return Result.Failure<DeviceDto>(DeviceErrors.ApproverInvalid);
        }

        if (!DeviceProofs.Verify(approverDevice.PublicKey, DeviceProofs.ApprovalMessage(issuer, user, approval.ChallengeId, nonce, target), approval.Signature))
        {
            await unitOfWork.RollbackAsync(cancellationToken);
            return Result.Failure<DeviceDto>(DeviceErrors.Proof);
        }

        if (targetDevice.StateAt(now) != DeviceStates.Pending)
        {
            await unitOfWork.RollbackAsync(cancellationToken);
            return Result.Failure<DeviceDto>(Error.Conflict("device.state_invalid", $"The device is {targetDevice.StateAt(now)}."));
        }

        await store.SetStateAsync(organization, target, DeviceStates.Approved, user, now, cancellationToken);
        await RecordAsync(organization, user, "device.approve_by_device", "device.approved", target, now, cancellationToken);
        await unitOfWork.CommitAsync(cancellationToken);
        return Result.Success(targetDevice.ToDto(now) with { State = DeviceStates.Approved, DecidedAt = now });
    }

    public async Task<IReadOnlyList<DeviceDto>> ListOwnAsync(Guid organization, Guid user, CancellationToken cancellationToken)
    {
        await unitOfWork.BeginAsync(cancellationToken);
        var devices = await store.ListAsync(organization, user, cancellationToken);
        await unitOfWork.RollbackAsync(cancellationToken);
        var now = clock.UtcNow;
        return [.. devices.Select(d => d.ToDto(now))];
    }

    public async Task<IReadOnlyList<Guid>?> RevokeOwnAsync(Guid organization, Guid user, Guid device, CancellationToken cancellationToken)
    {
        var now = clock.UtcNow;
        await unitOfWork.BeginAsync(cancellationToken);
        await store.LockPersonAsync(organization, user, cancellationToken);
        var state = (await store.ListAsync(organization, user, cancellationToken)).FirstOrDefault(d => d.Id == device)?.StateAt(now);
        if (state is not (DeviceStates.Pending or DeviceStates.Approved or DeviceStates.Suspended))
        {
            await unitOfWork.RollbackAsync(cancellationToken);
            return null;
        }

        var (next, action, type) = state == DeviceStates.Pending
            ? (DeviceStates.Rejected, "device.reject", "device.rejected")
            : (DeviceStates.Revoked, "device.revoke", "device.revoked");
        await store.SetStateAsync(organization, device, next, user, now, cancellationToken);
        var ended = await store.EndSessionsAsync(organization, device, now, cancellationToken);
        await RecordAsync(organization, user, action, type, device, now, cancellationToken);
        await unitOfWork.CommitAsync(cancellationToken);
        return ended;
    }

    // As the person: these calls run outside the command bus, which would otherwise write the record.
    private async Task RecordAsync(Guid organization, Guid user, string action, string type, Guid device, DateTimeOffset now, CancellationToken cancellationToken, bool waiting = false)
    {
        var actor = new EventActor("user", user);
        await audit.WriteAsync(new AuditRecord(action, new OrganizationId(organization), actor, correlation.Id, now, new AuditTarget("device", device.ToString())), cancellationToken);
        await outbox.EnqueueAsync(EventEnvelope.Create(type, new OrganizationId(organization), correlation.Id, actor, new DeviceChanged(device, user, waiting), clock), cancellationToken);
    }

    private static byte[] Hash(string value) => SHA256.HashData(Encoding.UTF8.GetBytes(value));
}

/// <summary>A user's devices for an administrator (permission <c>device.read</c>).</summary>
public sealed class DeviceQueries(IDeviceStore store, IPermissionAuthorizer authorizer, IUnitOfWork unitOfWork, IOrganizationContextAccessor context, IUserDirectory users, IClock clock)
{
    public async Task<Result<IReadOnlyList<DeviceDto>>> ListAsync(Guid user, CancellationToken cancellationToken)
    {
        var organization = (context.Current ?? throw new OrganizationContextMissingException()).OrganizationId.Value;
        if (!await authorizer.IsAllowedAsync("device.read", cancellationToken))
        {
            return Result.Failure<IReadOnlyList<DeviceDto>>(Error.Forbidden("authz.denied", "You are not allowed to perform this action."));
        }

        if (!await users.ExistsAsync(organization, user, cancellationToken))
        {
            return Result.Failure<IReadOnlyList<DeviceDto>>(SessionErrors.NoSuchUser);
        }

        await unitOfWork.BeginAsync(cancellationToken);
        var devices = await store.ListAsync(organization, user, cancellationToken);
        await unitOfWork.RollbackAsync(cancellationToken);
        var now = clock.UtcNow;
        return Result.Success<IReadOnlyList<DeviceDto>>([.. devices.Select(d => d.ToDto(now))]);
    }
}

public enum DeviceDecision
{
    Approve,
    Reject,
    Suspend,
    Reinstate,
    Revoke,
}

public sealed record DeviceDecided(DeviceDto Device);

/// <summary>An administrator's decision on a user's device (FR-SES-010).</summary>
public interface IDeviceDecisionCommand : ICommand<DeviceDecided>, IOrganizationScopedCommand, IPermissionGuarded, IAuditedCommand<DeviceDecided>
{
    Guid UserId { get; }

    Guid DeviceId { get; }

    DeviceDecision Decision { get; }

    string IPermissionGuarded.Permission => Decision is DeviceDecision.Suspend or DeviceDecision.Revoke ? "device.revoke" : "device.approve";

    string IAuditedCommand.AuditAction => Decision switch
    {
        DeviceDecision.Approve => "device.approve",
        DeviceDecision.Reject => "device.reject",
        DeviceDecision.Suspend => "device.suspend",
        DeviceDecision.Reinstate => "device.reinstate",
        _ => "device.revoke",
    };

    AuditDetails IAuditedCommand<DeviceDecided>.Audit(DeviceDecided response, OrganizationId? organization) => AuditDetails.On("device", DeviceId);

    AuditDetails IAuditedCommand.Attempted(OrganizationId? organization) => AuditDetails.On("device", DeviceId);
}

/// <summary>A decision that lets a device in or shuts one out needs step-up.</summary>
public sealed record DecideDeviceCommand(Guid UserId, Guid DeviceId, DeviceDecision Decision) : IDeviceDecisionCommand, IRequiresStepUp;

/// <summary>Turning a request down takes nothing away, so it needs no step-up.</summary>
public sealed record RejectDeviceCommand(Guid UserId, Guid DeviceId) : IDeviceDecisionCommand
{
    public DeviceDecision Decision => DeviceDecision.Reject;
}

public sealed class DecideDeviceHandler(
    IDeviceStore store, IOrganizationContextAccessor context, ICurrentActor actor, IEventOutbox outbox, ICorrelationContext correlation, IClock clock, ISessionTokenRevoker tokens)
    : ICommandHandler<DecideDeviceCommand, DeviceDecided>, ICommandHandler<RejectDeviceCommand, DeviceDecided>
{
    public Task<Result<DeviceDecided>> HandleAsync(DecideDeviceCommand command, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(command);
        return DecideAsync(command.UserId, command.DeviceId, command.Decision, cancellationToken);
    }

    public Task<Result<DeviceDecided>> HandleAsync(RejectDeviceCommand command, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(command);
        return DecideAsync(command.UserId, command.DeviceId, DeviceDecision.Reject, cancellationToken);
    }

    public async Task<Result<DeviceDecided>> DecideAsync(Guid user, Guid device, DeviceDecision decision, CancellationToken cancellationToken)
    {
        var organization = (context.Current ?? throw new OrganizationContextMissingException()).OrganizationId.Value;
        var now = clock.UtcNow;
        await store.LockPersonAsync(organization, user, cancellationToken);
        if ((await store.ListAsync(organization, user, cancellationToken)).FirstOrDefault(d => d.Id == device) is not { } found)
        {
            return Result.Failure<DeviceDecided>(DeviceErrors.NoSuchDevice);
        }

        var (from, to, type) = decision switch
        {
            DeviceDecision.Approve => (new[] { DeviceStates.Pending }, DeviceStates.Approved, "device.approved"),
            DeviceDecision.Reject => ([DeviceStates.Pending], DeviceStates.Rejected, "device.rejected"),
            DeviceDecision.Suspend => ([DeviceStates.Approved], DeviceStates.Suspended, "device.suspended"),
            DeviceDecision.Reinstate => ([DeviceStates.Suspended], DeviceStates.Approved, "device.reinstated"),
            _ => ([DeviceStates.Approved, DeviceStates.Suspended], DeviceStates.Revoked, "device.revoked"),
        };
        if (decision == DeviceDecision.Approve && actor.Actor.Id == user)
        {
            return Result.Failure<DeviceDecided>(DeviceErrors.SelfApproval);
        }

        var state = found.StateAt(now);
        if (state != to)
        {
            // Approve and reinstate both end in Approved; each still starts from its own state only.
            if (!from.Contains(state))
            {
                return Result.Failure<DeviceDecided>(Error.Conflict("device.state_invalid", $"The device is {state}."));
            }

            await store.SetStateAsync(organization, device, to, actor.Actor.Id ?? Guid.Empty, now, cancellationToken);
            if (to is DeviceStates.Suspended or DeviceStates.Revoked)
            {
                // FR-SES-008: its sessions and their token families end now; the logouts are queued by the revoker.
                foreach (var session in await store.EndSessionsAsync(organization, device, now, cancellationToken))
                {
                    await tokens.RevokeForSessionAsync(organization, session, cancellationToken);
                }
            }

            await outbox.EnqueueAsync(
                EventEnvelope.Create(type, new OrganizationId(organization), correlation.Id, actor.Actor, new DeviceChanged(device, user), clock), cancellationToken);
        }

        return Result.Success(new DeviceDecided(found.ToDto(now) with { State = to, DecidedAt = state == to ? found.DecidedAt : now }));
    }
}

/// <summary>A person with no Approved device; <paramref name="PendingRequest"/> when theirs is waiting for a decision.</summary>
public sealed record UnreadyUser(Guid UserId, string Username, bool PendingRequest);

/// <summary><c>DeviceReadiness</c> of the contract: <paramref name="Total"/> counts everyone with no Approved device, <paramref name="Users"/> names at most <see cref="DeviceReadinessQuery.Limit"/>.</summary>
public sealed record DeviceReadinessReport(IReadOnlyList<UnreadyUser> Users, int Total, DateTimeOffset GeneratedAt);

/// <summary>FR-SES-011: who would be shut out by <c>enforce</c> today (permission <c>device.read</c>).</summary>
public sealed class DeviceReadinessQuery(IDeviceStore store, IPermissionAuthorizer authorizer, IUnitOfWork unitOfWork, IOrganizationContextAccessor context, IUserRoster roster, IClock clock)
{
    public const int Limit = 1000;

    public async Task<Result<DeviceReadinessReport>> RunAsync(CancellationToken cancellationToken)
    {
        var organization = (context.Current ?? throw new OrganizationContextMissingException()).OrganizationId.Value;
        if (!await authorizer.IsAllowedAsync("device.read", cancellationToken))
        {
            return Result.Failure<DeviceReadinessReport>(Error.Forbidden("authz.denied", "You are not allowed to perform this action."));
        }

        var now = clock.UtcNow;
        await unitOfWork.BeginAsync(cancellationToken);
        var (approved, pending) = await store.HoldersAsync(organization, now, cancellationToken);
        await unitOfWork.RollbackAsync(cancellationToken);
        var page = await roster.ActiveExceptAsync(organization, [.. approved], Limit, cancellationToken);
        return Result.Success(new DeviceReadinessReport([.. page.Users.Select(u => new UnreadyUser(u.UserId, u.Username, pending.Contains(u.UserId)))], page.Total, now));
    }
}
