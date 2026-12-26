using System.Security.Cryptography;
using System.Text;
using Synvro.BuildingBlocks.Application;
using Synvro.BuildingBlocks.Application.Commands;
using Synvro.BuildingBlocks.Application.Events;
using Synvro.BuildingBlocks.Domain;
using Synvro.BuildingBlocks.Organizations;
using Synvro.Modules.Sessions.Contracts;

namespace Synvro.Modules.Sessions.Application;

/// <summary>
/// FR-SES-007 and FR-SES-011: between a completed authentication and a session. Under <c>enforce</c> only a signature by an Approved device of that person lets a session be made; under
/// <c>monitor</c> the person is let in and what would have been refused is recorded. Anything that cannot be determined throws, so no session is made.
/// </summary>
public sealed class DeviceGate(IDeviceStore store, IDeviceEnrollment enrollment, IUnitOfWork unitOfWork, IAuditWriter audit, IEventOutbox outbox, ICorrelationContext correlation, IClock clock) : IDeviceGate
{
    /// <summary>How long a completed authentication waits for its device. A signature is accepted for <see cref="DeviceEnrollment.ChallengeLifetime"/> only.</summary>
    public static readonly TimeSpan SignInLifetime = TimeSpan.FromMinutes(5);

    public async Task<string?> BeginAsync(Guid organization, Guid user, IReadOnlyList<string> amr, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(amr);
        var now = clock.UtcNow;
        var secret = DeviceProofs.Encode(RandomNumberGenerator.GetBytes(32));
        var signIn = new PendingSignIn(Guid.CreateVersion7(), user, Hash(secret), [.. amr], now + SignInLifetime);
        await unitOfWork.BeginAsync(cancellationToken);
        if ((await store.GetPolicyAsync(organization, cancellationToken)).Mode == DeviceModes.Off)
        {
            await unitOfWork.RollbackAsync(cancellationToken);
            return null;
        }

        await store.AddSignInAsync(organization, signIn, now, cancellationToken);
        await unitOfWork.CommitAsync(cancellationToken);
        return $"{signIn.Id:N}.{secret}";
    }

    public async Task<DeviceStepPage?> PageAsync(Guid organization, string? token, string issuer, CancellationToken cancellationToken)
    {
        await unitOfWork.BeginAsync(cancellationToken);
        if (await FindAsync(organization, token, cancellationToken) is not { } signIn)
        {
            await unitOfWork.RollbackAsync(cancellationToken);
            return null;
        }

        var policy = await store.GetPolicyAsync(organization, cancellationToken);
        var nonce = DeviceProofs.Encode(RandomNumberGenerator.GetBytes(32));
        await store.SetNonceAsync(organization, signIn.Id, Hash(nonce), clock.UtcNow, cancellationToken);
        await unitOfWork.CommitAsync(cancellationToken);
        var enroll = await enrollment.ChallengeAsync(organization, signIn.UserId, DeviceProofPurpose.Enroll, cancellationToken);
        return new DeviceStepPage(
            signIn.UserId, policy.Mode == DeviceModes.Enforce, nonce,
            DeviceProofs.Message(DeviceProofPurpose.SignIn, issuer, signIn.UserId, signIn.Id, nonce),
            enroll, DeviceProofs.Message(DeviceProofPurpose.Enroll, issuer, signIn.UserId, enroll.Id, enroll.Nonce), policy.ApprovalMode);
    }

    public async Task<DeviceVerdict> AnswerAsync(Guid organization, string? token, string issuer, DeviceAnswer answer, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(answer);
        await unitOfWork.BeginAsync(cancellationToken);
        var signIn = await FindAsync(organization, token, cancellationToken);
        var mode = signIn is null ? DeviceModes.Off : (await store.GetPolicyAsync(organization, cancellationToken)).Mode;
        await unitOfWork.RollbackAsync(cancellationToken);
        if (signIn is null)
        {
            return new(DeviceOutcome.Expired);
        }

        // Switched off while the person was on the page.
        if (mode == DeviceModes.Off)
        {
            return await AllowAsync(organization, signIn, null, null, cancellationToken);
        }

        var enforced = mode == DeviceModes.Enforce;
        switch (answer.Step)
        {
            case "prove":
                return await ProveAsync(organization, signIn, issuer, enforced, answer, cancellationToken);
            case "enroll" when answer is { PublicKey: { } key, Signature: { } signature, EnrollmentNonce: { } nonce }:
                var registered = await enrollment.RequestAsync(
                    organization, signIn.UserId, issuer, new DeviceEnrollmentRequest(key, new DeviceProof(answer.EnrollmentChallengeId, nonce, signature), answer.Label!, answer.Code), cancellationToken);
                if (registered.IsFailure)
                {
                    return new(DeviceOutcome.Retry, Error: registered.Error.Message);
                }

                // An administrator's code approved the device when it was registered (FR-SES-009): the sign-in goes on, in either mode.
                if (answer.Code is not null)
                {
                    return await AllowAsync(organization, signIn, registered.Value, null, cancellationToken);
                }

                return enforced ? new(DeviceOutcome.Waiting) : await AllowAsync(organization, signIn, null, enforced, cancellationToken);
            case "continue" when !enforced:
                return await AllowAsync(organization, signIn, null, enforced, cancellationToken);
            default:
                return new(DeviceOutcome.Retry);
        }
    }

    private async Task<DeviceVerdict> ProveAsync(Guid organization, PendingSignIn signIn, string issuer, bool enforced, DeviceAnswer answer, CancellationToken cancellationToken)
    {
        if (answer is not { PublicKey: { } key, Signature: { } signature, SignInNonce: { } nonce })
        {
            return new(DeviceOutcome.Retry);
        }

        var now = clock.UtcNow;
        await unitOfWork.BeginAsync(cancellationToken);
        var handedOut = await store.TakeNonceAsync(organization, signIn.Id, Hash(nonce), cancellationToken);
        var thumbprint = DeviceProofs.Thumbprint(key);
        var device = (await store.ListAsync(organization, signIn.UserId, cancellationToken)).FirstOrDefault(d => d.Thumbprint == thumbprint);
        await unitOfWork.CommitAsync(cancellationToken);
        if (handedOut is not { } at || now - at > DeviceEnrollment.ChallengeLifetime
            || !DeviceProofs.Verify(device?.PublicKey ?? key, DeviceProofs.Message(DeviceProofPurpose.SignIn, issuer, signIn.UserId, signIn.Id, nonce), signature))
        {
            return new(DeviceOutcome.Retry);
        }

        switch (device?.StateAt(now))
        {
            case DeviceStates.Approved:
                return await AllowAsync(organization, signIn, device.Id, null, cancellationToken);
            case DeviceStates.Pending:
                return enforced ? await RefuseAsync(organization, signIn, DeviceOutcome.Waiting, cancellationToken) : await AllowAsync(organization, signIn, null, enforced, cancellationToken);
            case DeviceStates.Suspended:
                return enforced ? await RefuseAsync(organization, signIn, DeviceOutcome.Denied, cancellationToken) : await AllowAsync(organization, signIn, null, enforced, cancellationToken);
            default:
                // Unknown, rejected, expired or revoked: in either mode the person is offered a registration (monitor lets them go on without one).
                return enforced ? await RefuseAsync(organization, signIn, DeviceOutcome.EnrollmentRequired, cancellationToken) : new(DeviceOutcome.EnrollmentRequired);
        }
    }

    private async Task<DeviceVerdict> RefuseAsync(Guid organization, PendingSignIn signIn, DeviceOutcome outcome, CancellationToken cancellationToken)
    {
        await unitOfWork.BeginAsync(cancellationToken);
        await RecordDeniedAsync(organization, signIn.UserId, enforced: true, cancellationToken);
        await unitOfWork.CommitAsync(cancellationToken);
        return new(outcome);
    }

    /// <param name="enforced">Set when monitor mode lets in what <c>enforce</c> would have refused.</param>
    private async Task<DeviceVerdict> AllowAsync(Guid organization, PendingSignIn signIn, Guid? device, bool? enforced, CancellationToken cancellationToken)
    {
        await unitOfWork.BeginAsync(cancellationToken);
        if (!await store.RemoveSignInAsync(organization, signIn.Id, cancellationToken))
        {
            await unitOfWork.RollbackAsync(cancellationToken);
            return new(DeviceOutcome.Expired);
        }

        if (device is { } proven)
        {
            await store.MarkProvenAsync(organization, proven, clock.UtcNow, cancellationToken);
        }
        else if (enforced is false)
        {
            await RecordDeniedAsync(organization, signIn.UserId, enforced: false, cancellationToken);
        }

        await unitOfWork.CommitAsync(cancellationToken);
        return new(DeviceOutcome.Allowed, signIn.UserId, signIn.Amr, device);
    }

    private async Task RecordDeniedAsync(Guid organization, Guid user, bool enforced, CancellationToken cancellationToken)
    {
        var actor = new EventActor("user", user);
        var id = new OrganizationId(organization);
        await audit.WriteAsync(
            new AuditRecord("device.access_denied", id, actor, correlation.Id, clock.UtcNow, new AuditTarget("user", user.ToString()), Refusal: enforced ? "device_not_authorized" : null), cancellationToken);
        await outbox.EnqueueAsync(EventEnvelope.Create("device.access_denied", id, correlation.Id, actor, new DeviceAccessDenied(user, enforced), clock), cancellationToken);
    }

    private async Task<PendingSignIn?> FindAsync(Guid organization, string? token, CancellationToken cancellationToken) =>
        token?.Split('.') is [var id, var secret] && secret.Length <= 100 && Guid.TryParseExact(id, "N", out var parsed)
            ? await store.FindSignInAsync(organization, parsed, Hash(secret), clock.UtcNow, cancellationToken)
            : null;

    private static byte[] Hash(string value) => SHA256.HashData(Encoding.UTF8.GetBytes(value));
}
