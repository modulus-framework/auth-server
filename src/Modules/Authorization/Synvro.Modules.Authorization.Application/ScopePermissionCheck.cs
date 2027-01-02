using Synvro.BuildingBlocks.Application.Events;
using Synvro.Modules.Authorization.Application.ApplicationPermissions;
using Synvro.Modules.Authorization.Contracts;
using Synvro.Modules.Authorization.Domain;

namespace Synvro.Modules.Authorization.Application;

/// <summary>Registered permissions for restricted scopes (FR-APP-005). What a person holds is worked out as for the <c>permissions</c> claim, but whole: a long list is not left out.</summary>
public sealed class ScopePermissionCheck(ISubjectRoleDirectory directory, ICustomRoleStore customRoles, IRegisteredPermissionReader registry) : IScopePermissionCheck
{
    public async Task<IReadOnlyList<string>> UnregisteredAsync(Guid organizationId, IReadOnlyCollection<string> keys, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(keys);
        var registered = await registry.KeysAsync(organizationId, cancellationToken);
        return [.. keys.Where(k => !registered.Contains(k))];
    }

    public async Task<IReadOnlySet<string>> HeldAsync(Guid organizationId, Guid userId, CancellationToken cancellationToken)
    {
        var held = await directory.RoleIdsAsync(organizationId, new EventActor("user", userId), cancellationToken);
        var registered = await registry.KeysAsync(organizationId, cancellationToken);
        var roles = RoleSet.WithBuiltIns(await customRoles.ListAsync(organizationId, cancellationToken), registered);
        return roles.EffectivePermissions(held).Where(registered.Contains).ToHashSet(StringComparer.Ordinal);
    }
}
