using Synvro.BuildingBlocks.Application;
using Synvro.BuildingBlocks.Application.Commands;
using Synvro.BuildingBlocks.Domain;
using Synvro.Modules.Authorization.Domain;

namespace Synvro.Modules.Authorization.Application.Roles;

/// <summary>
/// <see cref="IRoleGrantGate"/> (FR-ORG-004, AB-14): a role that reaches people through a group needs what a direct assignment needs. <c>organization-owner</c> is never one of them:
/// the rule that keeps an owner who can sign in counts direct holders only.
/// </summary>
public sealed class RoleGrantGate(IPermissionAuthorizer authorizer, IStepUpVerifier stepUp, ActorPermissions actorPermissions, IRoleWriter writer) : IRoleGrantGate
{
    public async Task<Result> CheckAsync(IReadOnlyCollection<string> gained, IReadOnlyCollection<string> lost, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(gained);
        ArgumentNullException.ThrowIfNull(lost);
        if (gained.Count == 0 && lost.Count == 0)
        {
            return Result.Success();
        }

        if (!await authorizer.IsAllowedAsync("role.assign", cancellationToken))
        {
            return Result.Failure(Error.Forbidden("authz.denied", "You are not allowed to perform this action."));
        }

        if (!await stepUp.IsSatisfiedAsync(cancellationToken))
        {
            return Result.Failure(Error.Forbidden("auth.step_up_required", "A recent strong authentication is required for this action."));
        }

        if (gained.Count == 0)
        {
            return Result.Success();
        }

        if (gained.Any(r => r == UnassignRoleHandler.OwnerRole || r == PermissionCatalogue.UnitAdminRole || r.StartsWith("platform-", StringComparison.Ordinal)))
        {
            return Result.Failure(Error.Validation("role.not_assignable", "Ownership, unit administrator and platform roles are given to people directly, not through groups."));
        }

        // Held before the roles are read: a role deleted at the same time is either gone here or finds the link.
        await writer.HoldRolesAsync([.. gained.Select(r => Guid.TryParse(r, out var id) ? id : Guid.Empty).Where(id => id != Guid.Empty)], cancellationToken);
        var (roles, held) = await actorPermissions.ResolveAsync(cancellationToken);
        if (gained.Any(r => !roles.Contains(r)))
        {
            return Result.Failure(Error.NotFound("role.not_found", "No such role."));
        }

        return GrantCeiling.Check(held, roles.EffectivePermissions(gained), roles.Registered);
    }

    public async Task<Result> CheckUnitAdminAsync(Guid unitId, CancellationToken cancellationToken)
    {
        if (!await stepUp.IsSatisfiedAsync(cancellationToken))
        {
            return Result.Failure(Error.Forbidden("auth.step_up_required", "A recent strong authentication is required for this action."));
        }

        // Grant ceiling: nobody makes a unit administrator who could do in the unit what they themselves cannot.
        foreach (var permission in PermissionCatalogue.UnitAdministratorPermissions)
        {
            if (!await authorizer.IsAllowedAsync(permission, ResourceScope.Unit(unitId), cancellationToken))
            {
                return Result.Failure(Error.Forbidden("authz.grant_ceiling", "You cannot make someone a unit administrator: you do not hold everything it gives."));
            }
        }

        return Result.Success();
    }
}
