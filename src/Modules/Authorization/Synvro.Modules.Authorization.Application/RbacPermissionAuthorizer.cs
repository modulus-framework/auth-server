using Synvro.BuildingBlocks.Application.Commands;
using Synvro.BuildingBlocks.Application.Events;
using Synvro.Modules.Authorization.Application.ApplicationPermissions;
using Synvro.Modules.Authorization.Domain;
using Synvro.Modules.PlatformBootstrap.Contracts;
using Synvro.Modules.UnitsGroups.Contracts;

namespace Synvro.Modules.Authorization.Application;

/// <summary>Role ids held by an actor in an organization: direct assignments plus those inherited through group membership (module 005). Implemented by infrastructure.</summary>
public interface ISubjectRoleDirectory
{
    Task<IReadOnlyList<string>> RoleIdsAsync(Guid organizationId, EventActor actor, CancellationToken cancellationToken);
}

/// <summary>Custom roles of an organization (built-in roles are code-defined).</summary>
public interface ICustomRoleStore
{
    Task<IReadOnlyList<RoleDefinition>> ListAsync(Guid organizationId, CancellationToken cancellationToken);
}

/// <summary>Decision log: every denial is recorded (allows are sampled elsewhere). Never receives tokens or request bodies.</summary>
public interface IDecisionLog
{
    Task RecordDenyAsync(string permission, Guid organizationId, EventActor actor, CancellationToken cancellationToken);
}

/// <summary>
/// The real <see cref="IPermissionAuthorizer"/> (FR-AZ-002): deny by default; no organization, no identified actor or a permission outside the catalogue is denied without any lookup.
/// Roles are only asked for the current organization.
/// </summary>
public sealed class RbacPermissionAuthorizer(
    ICurrentActor actor,
    IOrganizationContextAccessor context,
    ISubjectRoleDirectory directory,
    ICustomRoleStore customRoles,
    IDecisionLog decisions,
    IUnitAdminDirectory? unitAdmins = null,
    IRegisteredPermissionReader? registry = null) : IPermissionAuthorizer
{
    public async Task<bool> IsAllowedAsync(string permission, CancellationToken cancellationToken) =>
        await KnownAsync(permission, cancellationToken) && (await HoldsAsync(permission, cancellationToken) || await DenyAsync(permission, cancellationToken));

    public async Task<bool> IsAllowedAsync(string permission, ResourceScope scope, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(scope);
        if (!await KnownAsync(permission, cancellationToken))
        {
            return false;
        }

        if (await HoldsAsync(permission, cancellationToken))
        {
            return true;
        }

        var units = await UnitsWhereAllowedAsync(permission, cancellationToken);
        if (units.Count > 0)
        {
            var target = scope.Kind == ResourceScope.GroupKind
                ? await unitAdmins!.UnitOfGroupAsync(context.Current!.OrganizationId.Value, scope.Id, cancellationToken)
                : scope.Id;
            if (target is { } unit && units.Contains(unit))
            {
                return true;
            }
        }

        return await DenyAsync(permission, cancellationToken);
    }

    public async Task<bool> HoldsAsync(string permission, CancellationToken cancellationToken)
    {
        if (!await KnownAsync(permission, cancellationToken))
        {
            return false;
        }

        var organizationId = context.Current!.OrganizationId.Value;
        var roleIds = await directory.RoleIdsAsync(organizationId, actor.Actor, cancellationToken);
        var roles = RoleSet.WithBuiltIns(await customRoles.ListAsync(organizationId, cancellationToken), registry is null ? null : await registry.KeysAsync(organizationId, cancellationToken));
        return roles.EffectivePermissions(roleIds).Contains(permission);
    }

    public async Task<IReadOnlyList<Guid>> UnitsWhereAllowedAsync(string permission, CancellationToken cancellationToken) =>
        unitAdmins is not null && Known(permission) && actor.Actor.Type != "client" && PermissionCatalogue.HeldByUnitAdministrators(permission)
            ? await unitAdmins.AdministeredUnitsAsync(context.Current!.OrganizationId.Value, actor.Actor.Id!.Value, cancellationToken)
            : [];

    private bool Known(string permission) => context.Current is not null && actor.Actor.Id is not null && PermissionCatalogue.Exists(permission);

    /// <summary>A catalogue permission, or one the organization registered (FR-AZ-006). An unknown name is denied without a lookup of its roles.</summary>
    private async Task<bool> KnownAsync(string permission, CancellationToken cancellationToken)
    {
        if (context.Current is null || actor.Actor.Id is null)
        {
            return false;
        }

        if (PermissionCatalogue.Exists(permission))
        {
            return true;
        }

        return registry is not null && (await registry.KeysAsync(context.Current.OrganizationId.Value, cancellationToken)).Contains(permission);
    }

    private async Task<bool> DenyAsync(string permission, CancellationToken cancellationToken)
    {
        await decisions.RecordDenyAsync(permission, context.Current!.OrganizationId.Value, actor.Actor, cancellationToken);
        return false;
    }
}

/// <summary>
/// <c>unit-admin</c> is held in a unit (module 005), never for the whole organization: an organization-wide assignment of it grants nothing (permission catalogue: "only to members of
/// the administrator's own unit").
/// </summary>
public sealed class UnitScopedRoleDirectory(ISubjectRoleDirectory inner) : ISubjectRoleDirectory
{
    public async Task<IReadOnlyList<string>> RoleIdsAsync(Guid organizationId, EventActor actor, CancellationToken cancellationToken) =>
        [.. (await inner.RoleIdsAsync(organizationId, actor, cancellationToken)).Where(r => r != PermissionCatalogue.UnitAdminRole)];
}

/// <summary>Adds the roles a person holds through groups (module 005, FR-ORG-004) to the assigned ones. A service client is in no group.</summary>
public sealed class GroupAwareRoleDirectory(ISubjectRoleDirectory inner, IGroupDirectory groups) : ISubjectRoleDirectory
{
    public async Task<IReadOnlyList<string>> RoleIdsAsync(Guid organizationId, EventActor actor, CancellationToken cancellationToken)
    {
        var assigned = await inner.RoleIdsAsync(organizationId, actor, cancellationToken);
        if (actor.Type == "client" || actor.Id is not { } userId)
        {
            return assigned;
        }

        var inherited = await groups.RoleRefsOfMemberAsync(organizationId, userId, cancellationToken);
        return inherited.Count == 0 ? assigned : [.. assigned.Union(inherited, StringComparer.Ordinal)];
    }
}

/// <summary>
/// Adds the role of a platform administrator (module 002) to the assigned roles. Only for actors of type <c>platform_admin</c>, and the source itself answers only for the
/// Platform Organization, so platform power never reaches a customer organization (BR-019).
/// </summary>
public sealed class PlatformAwareRoleDirectory(ISubjectRoleDirectory inner, IPlatformAdminRoleSource source) : ISubjectRoleDirectory
{
    public async Task<IReadOnlyList<string>> RoleIdsAsync(Guid organizationId, EventActor actor, CancellationToken cancellationToken)
    {
        var assigned = await inner.RoleIdsAsync(organizationId, actor, cancellationToken);
        if (actor.Type != "platform_admin" || actor.Id is not { } userRef
            || await source.RoleOfAsync(organizationId, userRef, cancellationToken) is not { } platformRole
            || !PlatformRoleMapping.TryMap(platformRole, out var role))
        {
            return assigned;
        }

        return assigned.Contains(role) ? assigned : [.. assigned, role];
    }
}
