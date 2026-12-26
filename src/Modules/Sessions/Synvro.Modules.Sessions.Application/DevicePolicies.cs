using Synvro.BuildingBlocks.Application;
using Synvro.BuildingBlocks.Application.Commands;
using Synvro.BuildingBlocks.Application.Events;
using Synvro.BuildingBlocks.Domain;
using Synvro.BuildingBlocks.Organizations;
using Synvro.Modules.Sessions.Contracts;

namespace Synvro.Modules.Sessions.Application;

/// <summary>Data of <c>device.policy_changed</c>.</summary>
public sealed record DevicePolicyChanged(string Mode);

/// <summary>Read the organization's device-lock policy (permission <c>device.read</c>).</summary>
public sealed class DevicePolicyQueries(IDeviceStore store, IPermissionAuthorizer authorizer, IUnitOfWork unitOfWork, IOrganizationContextAccessor context)
{
    public async Task<Result<DevicePolicyDto>> GetAsync(CancellationToken cancellationToken)
    {
        var organization = (context.Current ?? throw new OrganizationContextMissingException()).OrganizationId.Value;
        if (!await authorizer.IsAllowedAsync("device.read", cancellationToken))
        {
            return Result.Failure<DevicePolicyDto>(Error.Forbidden("authz.denied", "You are not allowed to perform this action."));
        }

        await unitOfWork.BeginAsync(cancellationToken);
        var policy = await store.GetPolicyAsync(organization, cancellationToken);
        await unitOfWork.RollbackAsync(cancellationToken);
        return Result.Success(policy);
    }
}

/// <summary>FR-SES-006: set the organization's device lock. Step-up; <c>enforce</c> also needs a reason and an Approved device of the person asking (the self-lockout guard).</summary>
public sealed record ReplaceDevicePolicyCommand(string? Mode, string? ApprovalMode, int? MaxDevicesPerUser, string? Reason, int? Version)
    : ICommand<DevicePolicyDto>, IOrganizationScopedCommand, IPermissionGuarded, IRequiresStepUp, IAuditedCommand<DevicePolicyDto>
{
    string IPermissionGuarded.Permission => "device.policy.manage";

    string IAuditedCommand.AuditAction => "device.policy_update";

    AuditDetails IAuditedCommand<DevicePolicyDto>.Audit(DevicePolicyDto response, OrganizationId? organization) => AuditDetails.OnOrganization(organization);

    AuditDetails IAuditedCommand.Attempted(OrganizationId? organization) => AuditDetails.OnOrganization(organization);
}

public sealed class ReplaceDevicePolicyHandler(
    IDeviceStore store, IOrganizationContextAccessor context, ICurrentActor actor, IEventOutbox outbox, ICorrelationContext correlation, IClock clock)
    : ICommandHandler<ReplaceDevicePolicyCommand, DevicePolicyDto>
{
    public async Task<Result<DevicePolicyDto>> HandleAsync(ReplaceDevicePolicyCommand command, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(command);
        var organization = (context.Current ?? throw new OrganizationContextMissingException()).OrganizationId.Value;
        var reason = command.Reason?.Trim() is { Length: > 0 } text ? text : null;
        if (command.Mode is not (DeviceModes.Off or DeviceModes.Monitor or DeviceModes.Enforce) || command.MaxDevicesPerUser is not (>= 1 and <= 10)
            || reason is { Length: > 500 } || (reason?.Any(char.IsControl) ?? false))
        {
            return Invalid("device.policy_invalid", "'mode' is off, monitor or enforce; 'maxDevicesPerUser' is 1 to 10; 'reason' is at most 500 characters.");
        }

        // Approval by an existing device of the person is not built: saying so is better than accepting a setting that does nothing.
        if (command.ApprovalMode is not ("admin" or "enrollment-code"))
        {
            return Invalid("device.approval_mode_unavailable", "'approvalMode' is admin or enrollment-code for now.");
        }

        if (command.Mode == DeviceModes.Enforce)
        {
            if (reason is null)
            {
                return Invalid("device.reason_required", "Enforcing device lock needs a reason.");
            }

            var now = clock.UtcNow;
            // A platform administrator is a person too; a machine client has no device and could shut everybody out.
            if (actor.Actor is not { Type: "user" or "platform_admin", Id: { } user } || !(await store.ListAsync(organization, user, cancellationToken)).Any(d => d.StateAt(now) == DeviceStates.Approved))
            {
                return Invalid("device.self_lockout", "You need an approved device of your own before device lock can be enforced, or it would shut you out.");
            }
        }

        var policy = new DevicePolicyDto(command.Mode, command.ApprovalMode, command.MaxDevicesPerUser.Value, reason, (command.Version ?? -1) + 1);
        if (command.Version is not { } version || !await store.SavePolicyAsync(organization, policy, version, clock.UtcNow, cancellationToken))
        {
            return Result.Failure<DevicePolicyDto>(Error.PreconditionFailed("concurrency.stale", "The policy changed since it was read. Read it again and send its ETag as If-Match."));
        }

        await outbox.EnqueueAsync(
            EventEnvelope.Create("device.policy_changed", new OrganizationId(organization), correlation.Id, actor.Actor, new DevicePolicyChanged(policy.Mode), clock), cancellationToken);
        return Result.Success(policy);
    }

    private static Result<DevicePolicyDto> Invalid(string code, string message) => Result.Failure<DevicePolicyDto>(Error.Validation(code, message));
}
