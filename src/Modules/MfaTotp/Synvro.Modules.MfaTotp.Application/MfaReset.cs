using Synvro.BuildingBlocks.Application;
using Synvro.BuildingBlocks.Application.Commands;
using Synvro.BuildingBlocks.Application.Events;
using Synvro.BuildingBlocks.Domain;
using Synvro.BuildingBlocks.Organizations;
using Synvro.Modules.MfaTotp.Contracts;

namespace Synvro.Modules.MfaTotp.Application;

/// <summary>
/// FR-MFA-004 / AS-MFA-05: an administrator resets a user's MFA after verifying their identity (step-up, audited). Removes the authenticator, the recovery codes, open login challenges
/// and with them any active lock, so the user can sign in with the password and enrol again. The user notification (module 003) is built from the <c>mfa.reset</c> event once that module exists.
/// </summary>
public sealed record ResetUserMfaCommand(Guid UserId)
    : ICommand<MfaResetDto>, IOrganizationScopedCommand, IPermissionGuarded, IRequiresStepUp, IAuditedCommand<MfaResetDto>
{
    string IPermissionGuarded.Permission => "user.mfa.reset";

    string IAuditedCommand.AuditAction => "user.mfa.reset";

    AuditDetails IAuditedCommand<MfaResetDto>.Audit(MfaResetDto response, OrganizationId? organization) => AuditDetails.On("user", UserId);

    AuditDetails IAuditedCommand.Attempted(OrganizationId? organization) => AuditDetails.On("user", UserId);
}

public sealed class ResetUserMfaHandler(
    ITotpStore store,
    IOrganizationContextAccessor context,
    IMfaSecurityEvents securityEvents,
    IEventOutbox outbox,
    IClock clock,
    ICurrentActor actor,
    ICorrelationContext correlation) : ICommandHandler<ResetUserMfaCommand, MfaResetDto>
{
    public async Task<Result<MfaResetDto>> HandleAsync(ResetUserMfaCommand command, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(command);
        var organization = (context.Current ?? throw new OrganizationContextMissingException()).OrganizationId.Value;
        if (await store.FindAsync(organization, command.UserId, cancellationToken) is null)
        {
            return Result.Failure<MfaResetDto>(Error.NotFound("mfa.not_enrolled", "This user has no MFA to reset."));
        }

        await store.RemoveFactorAsync(organization, command.UserId, ownRemoval: false, cancellationToken);
        securityEvents.TotpRemoved(organization, command.UserId);
        await outbox.EnqueueAsync(
            EventEnvelope.Create(MfaEventTypes.Reset, new OrganizationId(organization), correlation.Id, actor.Actor, new MfaReset(command.UserId), clock),
            cancellationToken);
        return Result.Success(new MfaResetDto(command.UserId));
    }
}
