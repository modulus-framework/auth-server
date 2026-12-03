using Synvro.BuildingBlocks.Application;
using Synvro.BuildingBlocks.Application.Commands;
using Synvro.BuildingBlocks.Application.Events;
using Synvro.BuildingBlocks.Domain;
using Synvro.BuildingBlocks.Organizations;
using Synvro.Modules.Applications.Domain;
using Synvro.Modules.PlatformBootstrap.Contracts;

namespace Synvro.Modules.Applications.Application;

/// <summary>What happened to a platform-managed client's secret. The secret itself is only in the vault.</summary>
public sealed record SystemClientSecretRotatedDto(string Client, DateTimeOffset? PreviousExpiresAt);

/// <summary>
/// Replaces the secret in the named organization, in one transaction of that organization: the new credential, its audit record and event, and, before the commit, the vault.
/// </summary>
public interface ISystemClientSecretRotator
{
    Task<Result<SystemClientSecretRotatedDto>> RotateAsync(Guid platformOrganizationId, Guid organizationId, string client, int overlapHours, EventActor actor, string correlationId, CancellationToken cancellationToken);
}

/// <summary>FR-APP-009: a platform owner replaces the secret of an organization's Console or Account Portal client, on schedule or after a leak (gaps G-07, G-21).</summary>
public sealed record RotateSystemClientSecretCommand(Guid TargetOrganizationId, string Client, int OverlapHours = OAuthApplication.MaxSystemOverlapHours)
    : ICommand<SystemClientSecretRotatedDto>, IPermissionGuarded, IRequiresStepUp, IAuditedCommand<SystemClientSecretRotatedDto>
{
    public const string Permission = "platform.client_secret.rotate";

    public const string Console = "console";

    public const string AccountPortal = "account-portal";

    string IPermissionGuarded.Permission => Permission;

    string IAuditedCommand.AuditAction => "platform.client_secret.rotate";

    AuditDetails IAuditedCommand<SystemClientSecretRotatedDto>.Audit(SystemClientSecretRotatedDto response, OrganizationId? organization) => AuditDetails.On("organization", TargetOrganizationId);

    AuditDetails IAuditedCommand.Attempted(OrganizationId? organization) => AuditDetails.On("organization", TargetOrganizationId);
}

public sealed class RotateSystemClientSecretHandler(
    ISystemClientSecretRotator rotator,
    IPlatformCaller platform,
    IPlatformAdminRoleSource platformRoles,
    IOrganizationContextAccessor context,
    ICurrentActor actor,
    ICorrelationContext correlation) : ICommandHandler<RotateSystemClientSecretCommand, SystemClientSecretRotatedDto>
{
    public async Task<Result<SystemClientSecretRotatedDto>> HandleAsync(RotateSystemClientSecretCommand command, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(command);
        // As for a legal hold: the permission alone is not enough. The caller acts on the platform and holds platform-owner now, read from the role and not from the token.
        if (!await platform.IsPlatformCallerAsync(cancellationToken) || actor.Actor.Id is not { } caller || context.Current is not { } current
            || await platformRoles.RoleOfAsync(current.OrganizationId.Value, caller, cancellationToken) != "platform-owner")
        {
            return Result.Failure<SystemClientSecretRotatedDto>(Error.Forbidden("authz.denied", "You are not allowed to perform this action."));
        }

        return await rotator.RotateAsync(current.OrganizationId.Value, command.TargetOrganizationId, command.Client, command.OverlapHours, actor.Actor, correlation.Id, cancellationToken);
    }
}
