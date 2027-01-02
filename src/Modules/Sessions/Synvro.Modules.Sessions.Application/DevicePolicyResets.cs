using Synvro.BuildingBlocks.Application;
using Synvro.BuildingBlocks.Application.Commands;
using Synvro.BuildingBlocks.Application.Events;
using Synvro.BuildingBlocks.Domain;
using Synvro.BuildingBlocks.Organizations;
using Synvro.Modules.OrganizationTenancy.Contracts;
using Synvro.Modules.PlatformBootstrap.Contracts;
using Synvro.Modules.Sessions.Contracts;

namespace Synvro.Modules.Sessions.Application;

/// <summary><c>DevicePolicyReset</c> of the contract. <paramref name="Status"/> is <c>AwaitingApproval</c> or <c>Completed</c>.</summary>
public sealed record DevicePolicyResetDto(
    Guid Id, string Status, int Approvals, Guid RequestedBy, string Reason, string TicketReference, DateTimeOffset RequestedAt, DateTimeOffset ExpiresAt);

/// <summary>A request that was not closed. <c>FirstApproverIsOwner</c> is the role held when approving.</summary>
public sealed record StoredDevicePolicyReset(
    Guid Id, Guid RequestedBy, string Reason, string TicketReference, DateTimeOffset RequestedAt, Guid? FirstApprover, bool FirstApproverIsOwner);

/// <summary>
/// Storage of FR-SES-015. Every method enters the platform scope (the only role that reaches the table, and the only way one organization's command changes another's policy), and
/// names the organization in each statement.
/// </summary>
public interface IDevicePolicyResetStore
{
    Task<string?> ModeAsync(Guid organization, CancellationToken cancellationToken);

    /// <summary>Closes lapsed requests, then stores this one; false when an open one is left.</summary>
    Task<bool> AddAsync(Guid organization, StoredDevicePolicyReset request, DateTimeOffset lapsed, CancellationToken cancellationToken);

    /// <summary>The open request, locked until the transaction ends.</summary>
    Task<StoredDevicePolicyReset?> LockAsync(Guid organization, Guid id, CancellationToken cancellationToken);

    Task<IReadOnlyList<StoredDevicePolicyReset>> OpenAsync(Guid organization, DateTimeOffset lapsed, CancellationToken cancellationToken);

    Task ApproveFirstAsync(Guid organization, Guid id, Guid approver, bool isOwner, CancellationToken cancellationToken);

    /// <summary>Stores the second approval, closes the request and sets the organization's policy to <c>monitor</c>.</summary>
    Task CompleteAsync(Guid organization, Guid id, Guid approver, DateTimeOffset now, CancellationToken cancellationToken);
}

/// <summary>FR-SES-015: a platform administrator asks to return a locked-out organization to <c>monitor</c>. A platform command: the target comes from the route.</summary>
public sealed record RequestDevicePolicyResetCommand(Guid TargetOrganizationId, string? Reason, string? TicketReference)
    : ICommand<DevicePolicyResetDto>, IPermissionGuarded, IRequiresStepUp, IAuditedCommand<DevicePolicyResetDto>, IAuditedInTwoTrails
{
    string IPermissionGuarded.Permission => "device.policy_reset.request";

    string IAuditedCommand.AuditAction => "device.policy_reset.request";

    AuditDetails IAuditedCommand<DevicePolicyResetDto>.Audit(DevicePolicyResetDto response, OrganizationId? organization) => AuditDetails.On("organization", TargetOrganizationId);

    AuditDetails IAuditedCommand.Attempted(OrganizationId? organization) => AuditDetails.On("organization", TargetOrganizationId);
}

/// <summary>AS-SES-33: one of the two approvals.</summary>
public sealed record ApproveDevicePolicyResetCommand(Guid TargetOrganizationId, Guid ResetId)
    : ICommand<DevicePolicyResetDto>, IPermissionGuarded, IRequiresStepUp, IAuditedCommand<DevicePolicyResetDto>, IAuditedInTwoTrails
{
    string IPermissionGuarded.Permission => "device.policy_reset.approve";

    string IAuditedCommand.AuditAction => "device.policy_reset.approve";

    AuditDetails IAuditedCommand<DevicePolicyResetDto>.Audit(DevicePolicyResetDto response, OrganizationId? organization) => AuditDetails.On("organization", TargetOrganizationId);

    AuditDetails IAuditedCommand.Attempted(OrganizationId? organization) => AuditDetails.On("organization", TargetOrganizationId);
}

/// <summary>The organization's trail of it: only an administrator acting on the platform may write into it, and only when the organization exists.</summary>
public sealed class DevicePolicyResetTrail(ICurrentActor actor, IOrganizationExistence organizations)
    : ISecondAuditTrail<RequestDevicePolicyResetCommand>, ISecondAuditTrail<ApproveDevicePolicyResetCommand>
{
    public Task<OrganizationId?> FindAsync(RequestDevicePolicyResetCommand command, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(command);
        return FindAsync(command.TargetOrganizationId, cancellationToken);
    }

    public Task<OrganizationId?> FindAsync(ApproveDevicePolicyResetCommand command, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(command);
        return FindAsync(command.TargetOrganizationId, cancellationToken);
    }

    private async Task<OrganizationId?> FindAsync(Guid target, CancellationToken cancellationToken) =>
        actor.Actor.Type == "platform_admin" && await organizations.ExistsAsync(target, cancellationToken) ? new OrganizationId(target) : null;
}

public static class DevicePolicyResetRules
{
    public static readonly TimeSpan ApprovalWindow = TimeSpan.FromHours(24);

    internal static DevicePolicyResetDto ToDto(StoredDevicePolicyReset r, string status, int approvals) =>
        new(r.Id, status, approvals, r.RequestedBy, r.Reason, r.TicketReference, r.RequestedAt, r.RequestedAt + ApprovalWindow);

    internal static Result<DevicePolicyResetDto> Denied() => Result.Failure<DevicePolicyResetDto>(Error.Forbidden("authz.denied", "You are not allowed to perform this action."));
}

public sealed class RequestDevicePolicyResetHandler(
    IPlatformCaller platform, IOrganizationContextAccessor context, ICurrentActor actor, IOrganizationExistence organizations, IDevicePolicyResetStore resets,
    IEventOutbox outbox, ICorrelationContext correlation, IClock clock)
    : ICommandHandler<RequestDevicePolicyResetCommand, DevicePolicyResetDto>
{
    public async Task<Result<DevicePolicyResetDto>> HandleAsync(RequestDevicePolicyResetCommand command, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(command);
        if (!await platform.IsPlatformCallerAsync(cancellationToken) || actor.Actor.Id is not { } requester || context.Current is not { } current)
        {
            return DevicePolicyResetRules.Denied();
        }

        var reason = command.Reason?.Trim();
        var ticket = command.TicketReference?.Trim();
        if (reason is not { Length: > 0 and <= 500 } || ticket is not { Length: > 0 and <= 100 } || reason.Any(char.IsControl) || ticket.Any(char.IsControl))
        {
            return Result.Failure<DevicePolicyResetDto>(Error.Validation("device.reset_invalid", "'reason' is 1 to 500 characters and 'ticketReference' 1 to 100."));
        }

        var organization = command.TargetOrganizationId;
        if (organization == current.OrganizationId.Value)
        {
            return Result.Failure<DevicePolicyResetDto>(Error.Conflict("organization.platform_protected", "The Platform Organization cannot be reset this way."));
        }

        if (!await organizations.ExistsAsync(organization, cancellationToken))
        {
            return Result.Failure<DevicePolicyResetDto>(Error.NotFound("organization.not_found", "No such organization."));
        }

        if (await resets.ModeAsync(organization, cancellationToken) != DeviceModes.Enforce)
        {
            return Result.Failure<DevicePolicyResetDto>(Error.Conflict("device.reset_not_needed", "Device lock is not enforced in this organization."));
        }

        var now = clock.UtcNow;
        var request = new StoredDevicePolicyReset(Guid.CreateVersion7(), requester, reason, ticket, now, null, false);
        if (!await resets.AddAsync(organization, request, now - DevicePolicyResetRules.ApprovalWindow, cancellationToken))
        {
            return Result.Failure<DevicePolicyResetDto>(Error.Conflict("device.reset_open", "A reset of this organization is already waiting for approval."));
        }

        await outbox.EnqueueAsync(
            EventEnvelope.Create("device.policy_reset", new OrganizationId(organization), correlation.Id, actor.Actor, new DevicePolicyResetChanged(request.Id, false), clock), cancellationToken);
        return Result.Success(DevicePolicyResetRules.ToDto(request, "AwaitingApproval", 0));
    }
}

public sealed class ApproveDevicePolicyResetHandler(
    IPlatformCaller platform, IPlatformAdminRoleSource platformRoles, IOrganizationContextAccessor context, ICurrentActor actor, IDevicePolicyResetStore resets,
    IEventOutbox outbox, ICorrelationContext correlation, IClock clock)
    : ICommandHandler<ApproveDevicePolicyResetCommand, DevicePolicyResetDto>
{
    public async Task<Result<DevicePolicyResetDto>> HandleAsync(ApproveDevicePolicyResetCommand command, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(command);
        if (!await platform.IsPlatformCallerAsync(cancellationToken) || actor.Actor.Id is not { } approver || context.Current is not { } current)
        {
            return DevicePolicyResetRules.Denied();
        }

        // The role is read now, not taken from the token, and before the platform scope is entered.
        var isOwner = await platformRoles.RoleOfAsync(current.OrganizationId.Value, approver, cancellationToken) == "platform-owner";
        var organization = command.TargetOrganizationId;
        if (await resets.LockAsync(organization, command.ResetId, cancellationToken) is not { } request)
        {
            return Result.Failure<DevicePolicyResetDto>(Error.NotFound("approval.not_found", "No such request is waiting for approval."));
        }

        var now = clock.UtcNow;
        if (now >= request.RequestedAt + DevicePolicyResetRules.ApprovalWindow)
        {
            return Result.Failure<DevicePolicyResetDto>(Error.Conflict("approval.expired", "The request was not approved in time. Ask again."));
        }

        if (approver == request.RequestedBy || approver == request.FirstApprover)
        {
            return Result.Failure<DevicePolicyResetDto>(Error.Forbidden("approval.same_person", "Two people other than the requester approve."));
        }

        if (request.FirstApprover is null)
        {
            await resets.ApproveFirstAsync(organization, request.Id, approver, isOwner, cancellationToken);
            return Result.Success(DevicePolicyResetRules.ToDto(request, "AwaitingApproval", 1));
        }

        if (!isOwner && !request.FirstApproverIsOwner)
        {
            return Result.Failure<DevicePolicyResetDto>(Error.Forbidden("approval.owner_required", "One of the two approvers must be a platform owner."));
        }

        await resets.CompleteAsync(organization, request.Id, approver, now, cancellationToken);
        var tenant = new OrganizationId(organization);
        await outbox.EnqueueAsync(EventEnvelope.Create("device.policy_changed", tenant, correlation.Id, actor.Actor, new DevicePolicyChanged(DeviceModes.Monitor), clock), cancellationToken);
        await outbox.EnqueueAsync(EventEnvelope.Create("device.policy_reset", tenant, correlation.Id, actor.Actor, new DevicePolicyResetChanged(request.Id, true), clock), cancellationToken);
        return Result.Success(DevicePolicyResetRules.ToDto(request, "Completed", 2));
    }
}

/// <summary>The open request of an organization, so that an approver need not be given its id by hand.</summary>
public sealed class DevicePolicyResetQueries(IPermissionAuthorizer authorizer, IPlatformCaller platform, IDevicePolicyResetStore resets, IUnitOfWork unitOfWork, IClock clock)
{
    public async Task<Result<IReadOnlyList<DevicePolicyResetDto>>> ListAsync(Guid organization, CancellationToken cancellationToken)
    {
        if (!await authorizer.IsAllowedAsync("device.policy_reset.approve", cancellationToken) || !await platform.IsPlatformCallerAsync(cancellationToken))
        {
            return Result.Failure<IReadOnlyList<DevicePolicyResetDto>>(Error.Forbidden("authz.denied", "You are not allowed to perform this action."));
        }

        await unitOfWork.BeginAsync(cancellationToken);
        try
        {
            var open = await resets.OpenAsync(organization, clock.UtcNow - DevicePolicyResetRules.ApprovalWindow, cancellationToken);
            return Result.Success<IReadOnlyList<DevicePolicyResetDto>>(
                [.. open.Select(r => DevicePolicyResetRules.ToDto(r, "AwaitingApproval", r.FirstApprover is null ? 0 : 1))]);
        }
        finally
        {
            await unitOfWork.RollbackAsync(cancellationToken);
        }
    }
}
