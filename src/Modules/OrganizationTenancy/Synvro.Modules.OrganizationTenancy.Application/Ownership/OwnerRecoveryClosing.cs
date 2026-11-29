using Synvro.Modules.OrganizationTenancy.Contracts;
using Synvro.BuildingBlocks.Application.Events;
using Synvro.BuildingBlocks.Application;
using Synvro.BuildingBlocks.Application.Commands;
using Synvro.BuildingBlocks.Domain;
using Synvro.BuildingBlocks.Organizations;
using Synvro.Modules.OrganizationTenancy.Domain;

namespace Synvro.Modules.OrganizationTenancy.Application.Ownership;

/// <summary>FR-RLM-009, AS-RLM-25: the system ends a recovery whose time has run out. It runs in the organization's context, issued by the Worker's job only.</summary>
public sealed record ExpireOwnerRecoveryCommand(Guid TargetOrganizationId, Guid RecoveryId)
    : ICommand<OwnerRecoveryRef>, ISystemCommand, IOrganizationScopedCommand, IAuditedCommand<OwnerRecoveryRef>, IAuditedInTwoTrails
{
    string IAuditedCommand.AuditAction => "organization.owner_recovery.expire";

    AuditDetails IAuditedCommand<OwnerRecoveryRef>.Audit(OwnerRecoveryRef response, OrganizationId? organization) => AuditDetails.On("organization", TargetOrganizationId);

    AuditDetails IAuditedCommand.Attempted(OrganizationId? organization) => AuditDetails.On("organization", TargetOrganizationId);
}

/// <summary>
/// The system ends a recovery still open on an organization that has left <c>Active</c>. The transition itself does this; the command is for a request that was being made at the
/// same moment.
/// </summary>
public sealed record CloseInactiveOwnerRecoveryCommand(Guid TargetOrganizationId, Guid RecoveryId)
    : ICommand<OwnerRecoveryRef>, ISystemCommand, IOrganizationScopedCommand, IAuditedCommand<OwnerRecoveryRef>, IAuditedInTwoTrails
{
    string IAuditedCommand.AuditAction => "organization.owner_recovery.cancel";

    AuditDetails IAuditedCommand<OwnerRecoveryRef>.Audit(OwnerRecoveryRef response, OrganizationId? organization) => AuditDetails.On("organization", TargetOrganizationId);

    AuditDetails IAuditedCommand.Attempted(OrganizationId? organization) => AuditDetails.On("organization", TargetOrganizationId);
}

/// <summary>
/// AS-RLM-23: the waiting period has passed, so the one invitation is due. It runs in the organization's context, issued by the Worker's job only. The mail is module 004's, which
/// reacts to the event.
/// </summary>
public sealed record SendOwnerRecoveryInvitationCommand(Guid TargetOrganizationId, Guid RecoveryId)
    : ICommand<OwnerRecoveryRef>, ISystemCommand, IOrganizationScopedCommand, IAuditedCommand<OwnerRecoveryRef>, IAuditedInTwoTrails
{
    string IAuditedCommand.AuditAction => "organization.owner_recovery.invite";

    AuditDetails IAuditedCommand<OwnerRecoveryRef>.Audit(OwnerRecoveryRef response, OrganizationId? organization) => AuditDetails.On("organization", TargetOrganizationId);

    AuditDetails IAuditedCommand.Attempted(OrganizationId? organization) => AuditDetails.On("organization", TargetOrganizationId);
}

public sealed class SendOwnerRecoveryInvitationHandler(
    IOrganizationRepository organizations, IOwnerRecoveryRepository recoveries, IOrganizationContextAccessor context, IOrganizationInvitationPolicy invitations,
    IEventOutbox outbox, ICurrentActor actor, ICorrelationContext correlation, IClock clock)
    : ICommandHandler<SendOwnerRecoveryInvitationCommand, OwnerRecoveryRef>
{
    public async Task<Result<OwnerRecoveryRef>> HandleAsync(SendOwnerRecoveryInvitationCommand command, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(command);
        var organization = context.Current?.OrganizationId ?? throw new OrganizationContextMissingException();
        var found = organization.Value == command.TargetOrganizationId ? await organizations.FindAsync(organization, cancellationToken) : null;
        if (found is null)
        {
            return Result.Failure<OwnerRecoveryRef>(OwnerRecoveryRules.NoOrganization());
        }

        var stored = await recoveries.LockAsync(organization, command.RecoveryId, cancellationToken);
        if (stored is null)
        {
            return Result.Failure<OwnerRecoveryRef>(OwnerRecoveryRules.NoRecovery());
        }

        if (found.Status != OrganizationStatus.Active)
        {
            return Result.Failure<OwnerRecoveryRef>(Error.Conflict("organization.invalid_state", $"Ownership cannot be recovered while the organization is {found.Status}."));
        }

        // The invitation keeps the organization's invitation lifetime, fixed when it is sent.
        var lifetime = await invitations.LifetimeAsync(organization.Value, cancellationToken);
        var now = clock.UtcNow;
        var invited = stored.Recovery.MarkInvited(now, now + lifetime);
        if (invited.IsFailure)
        {
            return Result.Failure<OwnerRecoveryRef>(invited.Error);
        }

        if (!await recoveries.UpdateAsync(stored, now, cancellationToken))
        {
            return Result.Failure<OwnerRecoveryRef>(OwnerRecoveryRules.Changed());
        }

        await outbox.EnqueueAsync(
            EventEnvelope.Create(
                OrganizationEventTypes.OwnerRecoveryInvited, organization, correlation.Id, actor.Actor,
                new OrganizationOwnerRecoveryInvited(organization.Value, stored.Id, stored.RequestedOwners), clock),
            cancellationToken);
        return Result.Success(new OwnerRecoveryRef(stored.Id));
    }
}

/// <summary>The platform's trail of what the system does to a recovery.</summary>
public sealed class SystemRecoveryTrail(ICurrentActor actor, IOwnerRecoveryParties parties)
    : ISecondAuditTrail<ExpireOwnerRecoveryCommand>, ISecondAuditTrail<CloseInactiveOwnerRecoveryCommand>, ISecondAuditTrail<SendOwnerRecoveryInvitationCommand>
{
    public Task<OrganizationId?> FindAsync(SendOwnerRecoveryInvitationCommand command, CancellationToken cancellationToken) => FindAsync(cancellationToken);

    public Task<OrganizationId?> FindAsync(ExpireOwnerRecoveryCommand command, CancellationToken cancellationToken) => FindAsync(cancellationToken);

    public Task<OrganizationId?> FindAsync(CloseInactiveOwnerRecoveryCommand command, CancellationToken cancellationToken) => FindAsync(cancellationToken);

    private async Task<OrganizationId?> FindAsync(CancellationToken cancellationToken) =>
        actor.Actor.Type == ISystemCommand.SystemActorType && await parties.PlatformOrganizationIdAsync(cancellationToken) is { } platform ? new OrganizationId(platform) : null;
}

public sealed class ExpireOwnerRecoveryHandler(IOwnerRecoveryRepository recoveries, IOrganizationContextAccessor context, IClock clock)
    : ICommandHandler<ExpireOwnerRecoveryCommand, OwnerRecoveryRef>
{
    public async Task<Result<OwnerRecoveryRef>> HandleAsync(ExpireOwnerRecoveryCommand command, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(command);
        var organization = context.Current?.OrganizationId ?? throw new OrganizationContextMissingException();
        var stored = organization.Value == command.TargetOrganizationId ? await recoveries.LockAsync(organization, command.RecoveryId, cancellationToken) : null;
        if (stored is null)
        {
            return Result.Failure<OwnerRecoveryRef>(OwnerRecoveryRules.NoRecovery());
        }

        var now = clock.UtcNow;
        if (!stored.Recovery.ExpireIfDue(now))
        {
            return Result.Failure<OwnerRecoveryRef>(OwnerRecoveryRules.NotDue());
        }

        return await recoveries.UpdateAsync(stored, now, cancellationToken)
            ? Result.Success(new OwnerRecoveryRef(stored.Id))
            : Result.Failure<OwnerRecoveryRef>(OwnerRecoveryRules.Changed());
    }
}

public sealed class CloseInactiveOwnerRecoveryHandler(IOrganizationRepository organizations, IOwnerRecoveryRepository recoveries, IOrganizationContextAccessor context, IClock clock)
    : ICommandHandler<CloseInactiveOwnerRecoveryCommand, OwnerRecoveryRef>
{
    public async Task<Result<OwnerRecoveryRef>> HandleAsync(CloseInactiveOwnerRecoveryCommand command, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(command);
        var organization = context.Current?.OrganizationId ?? throw new OrganizationContextMissingException();
        var found = organization.Value == command.TargetOrganizationId ? await organizations.FindAsync(organization, cancellationToken) : null;
        if (found is null)
        {
            return Result.Failure<OwnerRecoveryRef>(OwnerRecoveryRules.NoOrganization());
        }

        var stored = await recoveries.LockAsync(organization, command.RecoveryId, cancellationToken);
        if (stored is null)
        {
            return Result.Failure<OwnerRecoveryRef>(OwnerRecoveryRules.NoRecovery());
        }

        if (found.Status == OrganizationStatus.Active)
        {
            return Result.Failure<OwnerRecoveryRef>(OwnerRecoveryRules.NotDue());
        }

        var cancelled = stored.Recovery.Cancel();
        if (cancelled.IsFailure)
        {
            return Result.Failure<OwnerRecoveryRef>(cancelled.Error);
        }

        return await recoveries.UpdateAsync(stored, clock.UtcNow, cancellationToken)
            ? Result.Success(new OwnerRecoveryRef(stored.Id))
            : Result.Failure<OwnerRecoveryRef>(OwnerRecoveryRules.Changed());
    }
}

/// <summary>
/// A state change ends an open recovery (FR-RLM-009), in the transaction of the transition. The transition's own record does not say so, so the end is recorded here, in both
/// trails. Writing into the organization's trail needs the platform role, which reading the recovery has entered for this transaction.
/// </summary>
public sealed class OwnerRecoveryStateChange(
    IOwnerRecoveryRepository recoveries, IOwnerRecoveryParties parties, IAuditWriter audit, ICurrentActor actor, ICorrelationContext correlation, IClock clock)
{
    public async Task EndOpenAsync(OrganizationId organization, CancellationToken cancellationToken)
    {
        var open = (await recoveries.ListAsync(organization, cancellationToken)).FirstOrDefault(s => s.Recovery.IsOpen);
        var stored = open is null ? null : await recoveries.LockAsync(organization, open.Id, cancellationToken);
        // Read again under the lock: an owner may have cancelled it meanwhile.
        if (stored is null || stored.Recovery.Cancel().IsFailure)
        {
            return;
        }

        var now = clock.UtcNow;
        if (!await recoveries.UpdateAsync(stored, now, cancellationToken))
        {
            throw new InvalidOperationException("A locked owner recovery was changed by someone else.");
        }

        var platform = await parties.PlatformOrganizationIdAsync(cancellationToken)
            ?? throw new InvalidOperationException("No Platform Organization to record the end of an owner recovery in.");
        var record = new AuditRecord(
            "organization.owner_recovery.cancel", new OrganizationId(platform), actor.Actor, correlation.Id, now, new AuditTarget("organization", organization.Value.ToString()));
        await audit.WriteAsync(record, cancellationToken);
        await audit.WriteAsync(record with { OrganizationId = organization, SecondTrail = true }, cancellationToken);
    }
}
