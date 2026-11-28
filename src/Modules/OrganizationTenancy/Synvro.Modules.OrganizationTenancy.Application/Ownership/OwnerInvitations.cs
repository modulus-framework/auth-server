using Synvro.BuildingBlocks.Application;
using Synvro.BuildingBlocks.Application.Commands;
using Synvro.BuildingBlocks.Application.Events;
using Synvro.BuildingBlocks.Domain;
using Synvro.BuildingBlocks.Organizations;
using Synvro.Modules.OrganizationTenancy.Contracts;
using Synvro.Modules.OrganizationTenancy.Domain;

namespace Synvro.Modules.OrganizationTenancy.Application.Ownership;

/// <summary>The stored owner invitation. <c>Email</c> is null once an owner has accepted.</summary>
public sealed record OwnerInvitationState(Guid RequestId, string? Email, bool Accepted);

/// <summary>
/// FR-RLM-001, AS-RLM-16: while nobody has accepted, send the owner invitation again. A platform command: it needs the permission to create organizations and gives no access to the
/// organization's users, roles or data.
/// </summary>
public sealed record ResendOwnerInvitationCommand(Guid TargetOrganizationId) : ICommand<OwnerInvitationDto>, IPermissionGuarded, IAuditedCommand<OwnerInvitationDto>
{
    string IPermissionGuarded.Permission => Create.CreateOrganizationCommand.RequiredPermission;

    string IAuditedCommand.AuditAction => "organization.owner_invitation.resend";

    AuditDetails IAuditedCommand<OwnerInvitationDto>.Audit(OwnerInvitationDto response, OrganizationId? organization) => AuditDetails.On("organization", TargetOrganizationId);

    AuditDetails IAuditedCommand.Attempted(OrganizationId? organization) => AuditDetails.On("organization", TargetOrganizationId);
}

/// <summary>FR-RLM-001, AS-RLM-16: while nobody has accepted, invite a different address instead. It decides who will own the organization, so it needs a step-up; resending does not.</summary>
public sealed record ReplaceOwnerInvitationCommand(Guid TargetOrganizationId, string? OwnerEmail) : ICommand<OwnerInvitationDto>, IPermissionGuarded, IAuditedCommand<OwnerInvitationDto>, IRequiresStepUp
{
    string IPermissionGuarded.Permission => Create.CreateOrganizationCommand.RequiredPermission;

    string IAuditedCommand.AuditAction => "organization.owner_invitation.replace";

    AuditDetails IAuditedCommand<OwnerInvitationDto>.Audit(OwnerInvitationDto response, OrganizationId? organization) => AuditDetails.On("organization", TargetOrganizationId);

    AuditDetails IAuditedCommand.Attempted(OrganizationId? organization) => AuditDetails.On("organization", TargetOrganizationId);
}

/// <summary>The rules shared by resend and replace. The mail itself is sent by module 004, which reacts to the event; the earlier link is already dead when the command commits.</summary>
internal static class OwnerInvitationRenewal
{
    public static async Task<Result<OwnerInvitationDto>> RenewAsync(
        Guid organizationId, string? newEmail, IOrganizationRepository repository, IEventOutbox outbox, IClock clock, ICurrentActor actor, ICorrelationContext correlation, CancellationToken cancellationToken)
    {
        var organization = await repository.FindAsync(new OrganizationId(organizationId), cancellationToken);
        if (organization is null)
        {
            return Result.Failure<OwnerInvitationDto>(Error.NotFound("organization.not_found", "No such organization."));
        }

        var invitation = await repository.LockOwnerInvitationAsync(organization.Id, cancellationToken);
        if (invitation is null)
        {
            return Result.Failure<OwnerInvitationDto>(Error.NotFound("organization.owner_invitation_not_found", "This organization has no owner invitation."));
        }

        if (invitation.Accepted)
        {
            return Result.Failure<OwnerInvitationDto>(Error.Conflict("organization.owner_already_accepted", "An owner has already accepted the invitation."));
        }

        if (organization.Status is not (OrganizationStatus.Provisioning or OrganizationStatus.Active))
        {
            return Result.Failure<OwnerInvitationDto>(Error.Conflict("organization.invalid_state", $"An owner cannot be invited while the organization is {organization.Status}."));
        }

        var now = clock.UtcNow;
        await repository.RenewOwnerInvitationAsync(organization.Id, newEmail, Guid.CreateVersion7(), now, cancellationToken);
        await outbox.EnqueueAsync(
            EventEnvelope.Create(OrganizationEventTypes.OwnerInvitationRequested, organization.Id, correlation.Id, actor.Actor, new OrganizationOwnerInvitationRequested(organization.Id.Value), clock),
            cancellationToken);
        return Result.Success(new OwnerInvitationDto(organization.Id.Value, "pending", now));
    }
}

public sealed class ResendOwnerInvitationHandler(IOrganizationRepository repository, IEventOutbox outbox, IClock clock, ICurrentActor actor, ICorrelationContext correlation)
    : ICommandHandler<ResendOwnerInvitationCommand, OwnerInvitationDto>
{
    public Task<Result<OwnerInvitationDto>> HandleAsync(ResendOwnerInvitationCommand command, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(command);
        return OwnerInvitationRenewal.RenewAsync(command.TargetOrganizationId, null, repository, outbox, clock, actor, correlation, cancellationToken);
    }
}

public sealed class ReplaceOwnerInvitationHandler(IOrganizationRepository repository, IEventOutbox outbox, IClock clock, ICurrentActor actor, ICorrelationContext correlation)
    : ICommandHandler<ReplaceOwnerInvitationCommand, OwnerInvitationDto>
{
    public async Task<Result<OwnerInvitationDto>> HandleAsync(ReplaceOwnerInvitationCommand command, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(command);
        var email = Domain.OwnerEmail.Parse(command.OwnerEmail);
        return email.IsFailure
            ? Result.Failure<OwnerInvitationDto>(email.Error)
            : await OwnerInvitationRenewal.RenewAsync(command.TargetOrganizationId, email.Value, repository, outbox, clock, actor, correlation, cancellationToken);
    }
}
