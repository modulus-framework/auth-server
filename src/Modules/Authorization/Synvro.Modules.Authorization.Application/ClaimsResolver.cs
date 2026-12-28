using Synvro.BuildingBlocks.Application.Events;
using Synvro.Modules.Authorization.Application.ApplicationPermissions;
using Synvro.Modules.Authorization.Contracts;
using Synvro.Modules.Authorization.Domain;
using Synvro.Modules.UnitsGroups.Contracts;

namespace Synvro.Modules.Authorization.Application;

/// <summary>Names of the organization's custom roles, by role id.</summary>
public interface IRoleNameReader
{
    Task<IReadOnlyDictionary<string, string>> NamesAsync(Guid organizationId, CancellationToken cancellationToken);
}

/// <summary>
/// The <c>roles</c>, <c>permissions</c> and <c>groups</c> claims (FR-AZ-001, spec 013 section 9): application data only. Built-in role names and catalogue permissions are never
/// named; a claim of more than <see cref="MaxValues"/> values is left out whole, never cut.
/// </summary>
public sealed class ClaimsResolver(
    ISubjectRoleDirectory directory,
    ICustomRoleStore customRoles,
    IRoleNameReader names,
    IRegisteredPermissionReader registry,
    IGroupDirectory? groups = null) : IClaimsResolver
{
    public const int MaxValues = 100;

    public async Task<TokenClaims> ResolveAsync(Guid organizationId, Guid userId, IReadOnlyCollection<string> scopes, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(scopes);
        var wantRoles = scopes.Contains(ClaimScopes.Roles);
        var wantPermissions = scopes.Contains(ClaimScopes.Permissions);
        IReadOnlyList<string>? roleValues = null, permissionValues = null, groupValues = null;

        if (wantRoles || wantPermissions)
        {
            var held = await directory.RoleIdsAsync(organizationId, new EventActor("user", userId), cancellationToken);
            var custom = await customRoles.ListAsync(organizationId, cancellationToken);
            var registered = await registry.KeysAsync(organizationId, cancellationToken);
            var roles = RoleSet.WithBuiltIns(custom, registered);
            if (wantRoles)
            {
                var named = await names.NamesAsync(organizationId, cancellationToken);
                roleValues = [.. roles.WithAncestors(held).Where(named.ContainsKey).Select(id => named[id])];
            }

            if (wantPermissions)
            {
                permissionValues = [.. roles.EffectivePermissions(held).Where(registered.Contains)];
            }
        }

        if (scopes.Contains(ClaimScopes.Groups))
        {
            groupValues = groups is null ? [] : await groups.GroupNamesOfMemberAsync(organizationId, userId, cancellationToken);
        }

        var omitted = new List<string>();
        return new TokenClaims(Guard(ClaimScopes.Roles, roleValues), Guard(ClaimScopes.Permissions, permissionValues), Guard(ClaimScopes.Groups, groupValues), omitted);

        IReadOnlyList<string>? Guard(string claim, IReadOnlyList<string>? values)
        {
            if (values is null)
            {
                return null;
            }

            var distinct = values.Distinct(StringComparer.Ordinal).Order(StringComparer.Ordinal).ToList();
            if (distinct.Count <= MaxValues)
            {
                return distinct;
            }

            omitted.Add(claim);
            return null;
        }
    }
}
