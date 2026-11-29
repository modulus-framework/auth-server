using Synvro.BuildingBlocks.Application;
using Synvro.BuildingBlocks.Application.Commands;
using Synvro.BuildingBlocks.Application.Events;
using Synvro.BuildingBlocks.Domain;
using Synvro.BuildingBlocks.Organizations;
using Synvro.Modules.Authorization.Contracts;
using Synvro.Modules.OrganizationTenancy.Contracts;
using Synvro.Modules.OrganizationTenancy.Domain;
using Synvro.Modules.PlatformBootstrap.Contracts;

namespace Synvro.Modules.OrganizationTenancy.Application.Ownership;

/// <summary>What the audit trails of a recovery need to know. Both are read on their own connection, so they also work after a refused command was rolled back.</summary>
public interface IOwnerRecoveryParties
{
    Task<Guid?> PlatformOrganizationIdAsync(CancellationToken cancellationToken);

    Task<bool> OrganizationExistsAsync(Guid organizationId, CancellationToken cancellationToken);
}

/// <summary>The id of a recovery a command changed. The command returns no more, so that the idempotency store never holds the address.</summary>
public sealed record OwnerRecoveryRef(Guid Id);

/// <summary>FR-RLM-009: a platform administrator asks to give an organization whose owner lost access a new owner. A platform command: the target comes from the route.</summary>
public sealed record RequestOwnerRecoveryCommand(Guid TargetOrganizationId, string? OwnerEmail, string? Reason, string? TicketReference, string? IdempotencyKey = null)
    : ICommand<OwnerRecoveryRef>, IPermissionGuarded, IRequiresStepUp, IIdempotentCommand, IAuditedCommand<OwnerRecoveryRef>, IAuditedInTwoTrails
{
    string IPermissionGuarded.Permission => "organization.owner_recovery.request";

    string IAuditedCommand.AuditAction => "organization.owner_recovery.request";

    AuditDetails IAuditedCommand<OwnerRecoveryRef>.Audit(OwnerRecoveryRef response, OrganizationId? organization) => AuditDetails.On("organization", TargetOrganizationId);

    AuditDetails IAuditedCommand.Attempted(OrganizationId? organization) => AuditDetails.On("organization", TargetOrganizationId);
}

/// <summary>AS-RLM-19: one of the two approvals. Who may give it is decided by the permission, the platform-caller check and the rules of the recovery itself.</summary>
public sealed record ApproveOwnerRecoveryCommand(Guid TargetOrganizationId, Guid RecoveryId)
    : ICommand<OwnerRecoveryRef>, IPermissionGuarded, IRequiresStepUp, IAuditedCommand<OwnerRecoveryRef>, IAuditedInTwoTrails
{
    string IPermissionGuarded.Permission => "organization.owner_recovery.approve";

    string IAuditedCommand.AuditAction => "organization.owner_recovery.approve";

    AuditDetails IAuditedCommand<OwnerRecoveryRef>.Audit(OwnerRecoveryRef response, OrganizationId? organization) => AuditDetails.On("organization", TargetOrganizationId);

    AuditDetails IAuditedCommand.Attempted(OrganizationId? organization) => AuditDetails.On("organization", TargetOrganizationId);
}

/// <summary>AS-RLM-24: a current owner ends the recovery. The organization is the one of the request.</summary>
public sealed record CancelOwnerRecoveryCommand(Guid RecoveryId)
    : ICommand<OwnerRecoveryNoticeDto>, IOrganizationScopedCommand, IPermissionGuarded, IRequiresStepUp, IAuditedCommand<OwnerRecoveryNoticeDto>, IAuditedInTwoTrails
{
    string IPermissionGuarded.Permission => "organization.owner_recovery.cancel";

    string IAuditedCommand.AuditAction => "organization.owner_recovery.cancel";

    AuditDetails IAuditedCommand<OwnerRecoveryNoticeDto>.Audit(OwnerRecoveryNoticeDto response, OrganizationId? organization) => AuditDetails.OnOrganization(organization);

    AuditDetails IAuditedCommand.Attempted(OrganizationId? organization) => AuditDetails.OnOrganization(organization);
}

/// <summary>The organization's trail of what platform administrators do. Only an administrator acting on the platform may write into it, and only when it exists.</summary>
public sealed class PlatformRecoveryTrail(ICurrentActor actor, IOwnerRecoveryParties parties)
    : ISecondAuditTrail<RequestOwnerRecoveryCommand>, ISecondAuditTrail<ApproveOwnerRecoveryCommand>
{
    public Task<OrganizationId?> FindAsync(RequestOwnerRecoveryCommand command, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(command);
        return FindAsync(command.TargetOrganizationId, cancellationToken);
    }

    public Task<OrganizationId?> FindAsync(ApproveOwnerRecoveryCommand command, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(command);
        return FindAsync(command.TargetOrganizationId, cancellationToken);
    }

    private async Task<OrganizationId?> FindAsync(Guid target, CancellationToken cancellationToken) =>
        actor.Actor.Type == "platform_admin" && await parties.OrganizationExistsAsync(target, cancellationToken) ? new OrganizationId(target) : null;
}

/// <summary>The platform's trail of an owner's cancellation. Only a holder of the owner role may write into it.</summary>
public sealed class OwnerCancellationTrail(ICurrentActor actor, IOrganizationContextAccessor context, IOrganizationOwnerDirectory owners, IOwnerRecoveryParties parties)
    : ISecondAuditTrail<CancelOwnerRecoveryCommand>
{
    public async Task<OrganizationId?> FindAsync(CancelOwnerRecoveryCommand command, CancellationToken cancellationToken) =>
        context.Current is { } current && await OwnerRecoveryRules.IsOwnerAsync(owners, current.OrganizationId, actor, cancellationToken)
            && await parties.PlatformOrganizationIdAsync(cancellationToken) is { } platform
            ? new OrganizationId(platform)
            : null;
}

internal static class OwnerRecoveryRules
{
    /// <summary>A signed-in person who holds <c>organization-owner</c>. The cancel permission is not enough: a tenant can put it in a custom role.</summary>
    public static async Task<bool> IsOwnerAsync(IOrganizationOwnerDirectory owners, OrganizationId organization, ICurrentActor actor, CancellationToken cancellationToken) =>
        actor.Actor is { Type: "user", Id: { } id } && (await owners.UserOwnersAsync(organization.Value, cancellationToken)).Contains(id);

    public static Error NotPlatform() => Error.Forbidden("authz.denied", "You are not allowed to perform this action.");

    public static Error NotOwner() => Error.Forbidden("organization.owner_recovery_not_owner", "Only an owner of the organization may do this.");

    public static Error NoOrganization() => Error.NotFound("organization.not_found", "No such organization.");

    public static Error NoRecovery() => Error.NotFound("organization.owner_recovery_not_found", "No such owner recovery.");

    public static Error NotDue() => Error.Conflict("organization.owner_recovery_not_due", "There is nothing to end yet.");

    public static Error Changed() => Error.Conflict("organization.owner_recovery_changed", "The recovery was changed at the same time. Read it again.");

    public static OwnerRecoveryEligibility Eligibility(Organization organization, bool hasAcceptedOwner) =>
        new(organization.Status, organization.Slug.Value == Create.OrganizationCreator.PlatformSlug, hasAcceptedOwner);

    public static OwnerRecoveryDto ToDto(StoredOwnerRecovery stored)
    {
        var r = stored.Recovery;
        return new OwnerRecoveryDto(
            stored.Id, stored.Organization.Value, r.Status.ToString(), r.Email, r.Reason, r.TicketReference, r.RequestedBy,
            [.. new[] { r.FirstApprover, r.SecondApprover }.OfType<Guid>()], r.RequestedAt, r.RequestedAt + OwnerRecovery.ApprovalWindow, r.ApprovedAt + OwnerRecovery.WaitingPeriod);
    }

    public static OwnerRecoveryNoticeDto ToNotice(StoredOwnerRecovery stored)
    {
        var r = stored.Recovery;
        return new OwnerRecoveryNoticeDto(stored.Id, r.Status.ToString(), r.Email, r.RequestedAt, r.ApprovedAt + OwnerRecovery.WaitingPeriod);
    }
}

/// <summary>The lengths of the contract. The other rules of a request belong to the recovery itself.</summary>
public sealed class RequestOwnerRecoveryValidator : IValidator<RequestOwnerRecoveryCommand>
{
    public IEnumerable<ErrorDetail> Validate(RequestOwnerRecoveryCommand command)
    {
        ArgumentNullException.ThrowIfNull(command);
        if (command.Reason?.Trim().Length > 500)
        {
            yield return new ErrorDetail("reason", "validation.too_long", "At most 500 characters.");
        }

        if (command.TicketReference?.Trim().Length > 100)
        {
            yield return new ErrorDetail("ticketReference", "validation.too_long", "At most 100 characters.");
        }
    }
}

public sealed class RequestOwnerRecoveryHandler(
    IOrganizationRepository organizations,
    IOwnerRecoveryRepository recoveries,
    IOrganizationOwnerDirectory owners,
    IPlatformCaller platform,
    ICurrentActor actor,
    IEventOutbox outbox,
    ICorrelationContext correlation,
    IClock clock) : ICommandHandler<RequestOwnerRecoveryCommand, OwnerRecoveryRef>
{
    public async Task<Result<OwnerRecoveryRef>> HandleAsync(RequestOwnerRecoveryCommand command, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(command);
        if (!await platform.IsPlatformCallerAsync(cancellationToken) || actor.Actor.Id is not { } requester)
        {
            return Result.Failure<OwnerRecoveryRef>(OwnerRecoveryRules.NotPlatform());
        }

        var organization = await organizations.FindAsync(new OrganizationId(command.TargetOrganizationId), cancellationToken);
        if (organization is null)
        {
            return Result.Failure<OwnerRecoveryRef>(OwnerRecoveryRules.NoOrganization());
        }

        var invitation = await organizations.LockOwnerInvitationAsync(organization.Id, cancellationToken);
        var current = await owners.UserOwnersAsync(organization.Id.Value, cancellationToken);
        var accepted = invitation is { Accepted: true } || current.Count > 0;
        var requested = OwnerRecovery.Request(
            OwnerRecoveryRules.Eligibility(organization, accepted), requester, command.OwnerEmail, command.Reason, command.TicketReference, clock.UtcNow);
        if (requested.IsFailure)
        {
            return Result.Failure<OwnerRecoveryRef>(requested.Error);
        }

        var id = Guid.CreateVersion7();
        if (!await recoveries.AddAsync(id, organization.Id, requested.Value, current, cancellationToken))
        {
            return Result.Failure<OwnerRecoveryRef>(Error.Conflict("organization.owner_recovery_open", "This organization already has an open owner recovery."));
        }

        // AS-RLM-23: the owners at this moment are told. Module 004 finds their addresses and sends the mail.
        await outbox.EnqueueAsync(
            EventEnvelope.Create(
                OrganizationEventTypes.OwnerRecoveryRequested, organization.Id, correlation.Id, actor.Actor,
                new OrganizationOwnerRecoveryRequested(organization.Id.Value, id, current), clock),
            cancellationToken);
        return Result.Success(new OwnerRecoveryRef(id));
    }
}

public sealed class ApproveOwnerRecoveryHandler(
    IOrganizationRepository organizations,
    IOwnerRecoveryRepository recoveries,
    IPlatformCaller platform,
    IPlatformAdminRoleSource platformRoles,
    IOrganizationContextAccessor context,
    ICurrentActor actor,
    IClock clock) : ICommandHandler<ApproveOwnerRecoveryCommand, OwnerRecoveryRef>
{
    public async Task<Result<OwnerRecoveryRef>> HandleAsync(ApproveOwnerRecoveryCommand command, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(command);
        if (!await platform.IsPlatformCallerAsync(cancellationToken) || actor.Actor.Id is not { } approver || context.Current is not { } current)
        {
            return Result.Failure<OwnerRecoveryRef>(OwnerRecoveryRules.NotPlatform());
        }

        // The role is read now, not taken from the token: it is the one the approver holds when approving.
        var isOwner = await platformRoles.RoleOfAsync(current.OrganizationId.Value, approver, cancellationToken) == "platform-owner";
        var organization = await organizations.FindAsync(new OrganizationId(command.TargetOrganizationId), cancellationToken);
        if (organization is null)
        {
            return Result.Failure<OwnerRecoveryRef>(OwnerRecoveryRules.NoOrganization());
        }

        var stored = await recoveries.LockAsync(organization.Id, command.RecoveryId, cancellationToken);
        if (stored is null)
        {
            return Result.Failure<OwnerRecoveryRef>(OwnerRecoveryRules.NoRecovery());
        }

        if (organization.Status != OrganizationStatus.Active)
        {
            return Result.Failure<OwnerRecoveryRef>(Error.Conflict("organization.invalid_state", $"Ownership cannot be recovered while the organization is {organization.Status}."));
        }

        var now = clock.UtcNow;
        var approved = stored.Recovery.Approve(approver, isOwner, now);
        if (approved.IsFailure)
        {
            return Result.Failure<OwnerRecoveryRef>(approved.Error);
        }

        return await recoveries.UpdateAsync(stored, now, cancellationToken)
            ? Result.Success(new OwnerRecoveryRef(stored.Id))
            : Result.Failure<OwnerRecoveryRef>(OwnerRecoveryRules.Changed());
    }
}

public sealed class CancelOwnerRecoveryHandler(
    IOwnerRecoveryRepository recoveries,
    IOrganizationOwnerDirectory owners,
    IOrganizationContextAccessor context,
    ICurrentActor actor,
    IClock clock) : ICommandHandler<CancelOwnerRecoveryCommand, OwnerRecoveryNoticeDto>
{
    public async Task<Result<OwnerRecoveryNoticeDto>> HandleAsync(CancelOwnerRecoveryCommand command, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(command);
        var organization = context.Current?.OrganizationId ?? throw new OrganizationContextMissingException();
        if (!await OwnerRecoveryRules.IsOwnerAsync(owners, organization, actor, cancellationToken))
        {
            return Result.Failure<OwnerRecoveryNoticeDto>(OwnerRecoveryRules.NotOwner());
        }

        var stored = await recoveries.LockAsync(organization, command.RecoveryId, cancellationToken);
        if (stored is null)
        {
            return Result.Failure<OwnerRecoveryNoticeDto>(OwnerRecoveryRules.NoRecovery());
        }

        var cancelled = stored.Recovery.Cancel();
        if (cancelled.IsFailure)
        {
            return Result.Failure<OwnerRecoveryNoticeDto>(cancelled.Error);
        }

        return await recoveries.UpdateAsync(stored, clock.UtcNow, cancellationToken)
            ? Result.Success(OwnerRecoveryRules.ToNotice(stored))
            : Result.Failure<OwnerRecoveryNoticeDto>(OwnerRecoveryRules.Changed());
    }
}

/// <summary>The read side: the list for platform administrators and the open recovery for the organization's owners. Neither says anything about the organization's users.</summary>
public sealed class OwnerRecoveryQueries(
    IOrganizationRepository organizations,
    IOwnerRecoveryRepository recoveries,
    IOrganizationOwnerDirectory owners,
    IOrganizationContextAccessor context,
    ICurrentActor actor,
    IPermissionAuthorizer authorizer,
    IPlatformCaller platform,
    IUnitOfWork unitOfWork)
{
    public async Task<Result<OwnerRecoveryListDto>> ListAsync(Guid organizationId, CancellationToken cancellationToken)
    {
        if (!await authorizer.IsAllowedAsync("organization.owner_recovery.approve", cancellationToken) || !await platform.IsPlatformCallerAsync(cancellationToken))
        {
            return Result.Failure<OwnerRecoveryListDto>(OwnerRecoveryRules.NotPlatform());
        }

        return await ReadAsync(async () =>
        {
            var organization = await organizations.FindAsync(new OrganizationId(organizationId), cancellationToken);
            if (organization is null)
            {
                return Result.Failure<OwnerRecoveryListDto>(OwnerRecoveryRules.NoOrganization());
            }

            var stored = await recoveries.ListAsync(organization.Id, cancellationToken);
            return Result.Success(new OwnerRecoveryListDto([.. stored.Select(OwnerRecoveryRules.ToDto)]));
        }, cancellationToken);
    }

    /// <summary>The open recovery of the organization of the request.</summary>
    public async Task<Result<OwnerRecoveryNoticeDto>> GetOpenAsync(CancellationToken cancellationToken)
    {
        if (context.Current is not { } current || !await authorizer.IsAllowedAsync("organization.owner_recovery.cancel", cancellationToken))
        {
            return Result.Failure<OwnerRecoveryNoticeDto>(OwnerRecoveryRules.NotPlatform());
        }

        if (!await OwnerRecoveryRules.IsOwnerAsync(owners, current.OrganizationId, actor, cancellationToken))
        {
            return Result.Failure<OwnerRecoveryNoticeDto>(OwnerRecoveryRules.NotOwner());
        }

        return await ReadAsync(async () =>
        {
            var open = (await recoveries.ListAsync(current.OrganizationId, cancellationToken)).FirstOrDefault(s => s.Recovery.IsOpen);
            return open is null ? Result.Failure<OwnerRecoveryNoticeDto>(OwnerRecoveryRules.NoRecovery()) : Result.Success(OwnerRecoveryRules.ToNotice(open));
        }, cancellationToken);
    }

    private async Task<T> ReadAsync<T>(Func<Task<T>> read, CancellationToken cancellationToken)
    {
        await unitOfWork.BeginAsync(cancellationToken);
        try
        {
            return await read();
        }
        finally
        {
            await unitOfWork.RollbackAsync(cancellationToken);
        }
    }
}
