using Synvro.BuildingBlocks.Application;
using Synvro.BuildingBlocks.Application.Commands;
using Synvro.BuildingBlocks.Application.Events;
using Synvro.BuildingBlocks.Domain;
using Synvro.Modules.OrganizationTenancy.Application.Resolution;
using Synvro.Modules.OrganizationTenancy.Contracts;
using Synvro.Modules.OrganizationTenancy.Domain;
using Synvro.BuildingBlocks.Organizations;

namespace Synvro.Modules.OrganizationTenancy.Application.Lifecycle;

public enum OrganizationAction
{
    Suspend,
    Activate,
    Archive,
    Delete,
    Restore,
}

/// <summary>Platform defaults for the lifecycle (state-machines.md, confirmed in spec section 8).</summary>
public sealed record OrganizationLifecycleOptions(int GraceDays = 30, int SlugReservationDays = 365);

/// <summary>
/// FR-RLM-003: a lifecycle transition of one organization. This is a platform command: the target id comes from the route and is not an organization context,
/// and the permission is a platform permission, so an organization admin is refused (AS-RLM-06). A reason and step-up are mandatory; the audit record is written in the same transaction.
/// </summary>
public sealed record TransitionOrganizationCommand(Guid TargetOrganizationId, OrganizationAction Action, string? Reason)
    : ICommand<OrganizationDto>, IPermissionGuarded, IAuditedCommand<OrganizationDto>, IRequiresStepUp
{
    string IPermissionGuarded.Permission => PermissionFor(Action);

    string IAuditedCommand.AuditAction => $"organization.{Action.ToString().ToLowerInvariant()}";

    AuditDetails IAuditedCommand<OrganizationDto>.Audit(OrganizationDto response, OrganizationId? organization) => AuditDetails.On("organization", TargetOrganizationId);

    AuditDetails IAuditedCommand.Attempted(OrganizationId? organization) => AuditDetails.On("organization", TargetOrganizationId);

    private static string PermissionFor(OrganizationAction action) => action switch
    {
        OrganizationAction.Suspend => "organization.suspend",
        OrganizationAction.Activate => "organization.suspend", // the catalogue has one permission for suspend and re-activate
        OrganizationAction.Archive => "organization.archive",
        OrganizationAction.Delete => "organization.delete",
        OrganizationAction.Restore => "organization.restore",
        _ => throw new ArgumentOutOfRangeException(nameof(action)),
    };
}

public sealed class TransitionOrganizationHandler(
    IOrganizationRepository repository,
    IEventOutbox outbox,
    IClock clock,
    ICurrentActor actor,
    ICorrelationContext correlation,
    OrganizationLifecycleOptions options,
    OrganizationResolver resolver,
    Ownership.OwnerRecoveryStateChange recoveries,
    Synvro.Modules.Sessions.Contracts.IOrganizationSessionSignOut sessions,
    Synvro.Modules.Protocol.Contracts.ITenantTokenSignOut tokens) : ICommandHandler<TransitionOrganizationCommand, OrganizationDto>
{
    public async Task<Result<OrganizationDto>> HandleAsync(TransitionOrganizationCommand command, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(command);
        // Locked, so that a restore cannot overtake the start of erasure (AS-RLM-35).
        var organization = await repository.LockAsync(new(command.TargetOrganizationId), cancellationToken);
        if (organization is null)
        {
            return Result.Failure<OrganizationDto>(Error.NotFound("organization.not_found", "No such organization."));
        }

        // AS-RLM-17: the Platform Organization is where every administrator signs in. Taking it out of service could not be undone from inside the installation.
        if (organization.Slug.Value == Create.OrganizationCreator.PlatformSlug && command.Action is OrganizationAction.Suspend or OrganizationAction.Archive or OrganizationAction.Delete)
        {
            return Result.Failure<OrganizationDto>(Error.Conflict("organization.platform_protected", "The Platform Organization cannot be suspended, archived or deleted."));
        }

        var from = organization.Status;
        var now = clock.UtcNow;
        var result = command.Action switch
        {
            OrganizationAction.Suspend => organization.Suspend(command.Reason, now),
            OrganizationAction.Activate => organization.Activate(command.Reason, now),
            OrganizationAction.Archive => organization.Archive(command.Reason, now),
            OrganizationAction.Delete => organization.RequestDeletion(command.Reason, now, options.GraceDays),
            OrganizationAction.Restore => organization.Restore(command.Reason, now),
            _ => throw new ArgumentOutOfRangeException(nameof(command)),
        };
        if (result.IsFailure)
        {
            return Result.Failure<OrganizationDto>(result.Error);
        }

        // AS-RLM-50 (owner decision 2026-12-07, option b): suspending signs everyone in the organization out first, so no session or token from before the suspension is valid after
        // re-activation. Done after the transition is known to be valid and before anything is stored: a failure here leaves the organization Active and the request can be repeated.
        // Each part is its own transaction (as in key revocation), which is the same order and the same failure behaviour as FR-SES-013.
        if (command.Action is OrganizationAction.Suspend)
        {
            await sessions.SignOutAllAsync(organization.Id.Value, cancellationToken);
            await tokens.QueueSignOutAsync(organization.Id.Value, cancellationToken);
        }

        await repository.UpdateStatusAsync(organization, cancellationToken);
        await outbox.EnqueueAsync(
            EventEnvelope.Create(
                OrganizationEventTypes.StatusChanged,
                organization.Id,
                correlation.Id,
                actor.Actor,
                new OrganizationStatusChanged(organization.Id.Value, from.ToString(), organization.Status.ToString(), organization.StatusReason),
                clock),
            cancellationToken);

        // FR-RLM-009: only an Active organization's ownership can be recovered.
        if (from == OrganizationStatus.Active && organization.Status != OrganizationStatus.Active)
        {
            await recoveries.EndOpenAsync(organization.Id, cancellationToken);
        }

        // Takes effect for this instance at once; other instances converge within the 5 s cache TTL (AS-RLM-05). Valkey invalidation is added with the host wiring.
        resolver.Invalidate(organization.Id.Value);
        return Result.Success(OrganizationMapper.ToDto(organization));
    }
}
