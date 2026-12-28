using Synvro.BuildingBlocks.Domain;

namespace Synvro.Modules.Authorization.Domain;

/// <summary>A role. Built-in roles come from the code catalogue and are immutable; custom roles are rows of the organization.</summary>
public sealed record RoleDefinition(string Id, string? ParentId, IReadOnlySet<string> Permissions, bool BuiltIn)
{
    public Result EnsureEditable() =>
        BuiltIn ? Result.Failure(Error.Conflict("role.built_in_immutable", "Built-in roles cannot be edited.")) : Result.Success();
}

/// <summary>The roles of one organization (built-in plus custom) and the rules over them: hierarchy (acyclic, depth at most 5) and effective permissions (FR-AZ-001).</summary>
public sealed class RoleSet
{
    public const int MaxDepth = 5;

    private readonly Dictionary<string, RoleDefinition> _roles;

    public RoleSet(IEnumerable<RoleDefinition> roles, IReadOnlySet<string>? registered = null)
    {
        _roles = roles.ToDictionary(r => r.Id, StringComparer.Ordinal);
        Registered = registered ?? new HashSet<string>(StringComparer.Ordinal);
    }

    /// <summary>The application permissions the organization has registered (FR-AZ-006). A role may hold them; a name held but not registered grants nothing.</summary>
    public IReadOnlySet<string> Registered { get; }

    /// <summary>Built-in roles (from the catalogue) plus the given custom roles. A custom role cannot shadow a built-in id.</summary>
    public static RoleSet WithBuiltIns(IEnumerable<RoleDefinition> custom, IReadOnlySet<string>? registered = null)
    {
        // The owner holds every registered application permission too (FR-AZ-006), as it holds every catalogue permission it can grant; otherwise no one could give one out.
        var all = PermissionCatalogue.BuiltInRolePermissions
            .Select(kv => new RoleDefinition(kv.Key, null, kv.Key == "organization-owner" && registered is not null
                ? kv.Value.Concat(registered).ToHashSet(StringComparer.Ordinal)
                : kv.Value.ToHashSet(StringComparer.Ordinal), BuiltIn: true))
            .Concat(custom.Where(c => !PermissionCatalogue.BuiltInRolePermissions.ContainsKey(c.Id)));
        return new RoleSet(all, registered);
    }

    public bool Contains(string roleId) => _roles.ContainsKey(roleId);

    /// <summary>Permissions of the given roles and of all their ancestors. Unknown roles contribute nothing (fail closed).</summary>
    public IReadOnlySet<string> EffectivePermissions(IEnumerable<string> roleIds)
    {
        var result = new HashSet<string>(StringComparer.Ordinal);
        foreach (var id in roleIds)
        {
            var seen = new HashSet<string>(StringComparer.Ordinal);
            var current = id;
            while (current is not null && _roles.TryGetValue(current, out var role) && seen.Add(current))
            {
                result.UnionWith(role.Permissions);
                current = role.ParentId;
            }
        }

        return result;
    }

    /// <summary>The given roles and all their ancestors. Unknown roles are left out.</summary>
    public IReadOnlySet<string> WithAncestors(IEnumerable<string> roleIds)
    {
        var result = new HashSet<string>(StringComparer.Ordinal);
        foreach (var id in roleIds)
        {
            // Adding stops the walk at a role already seen, so a cycle cannot loop.
            for (var current = id; current is not null && _roles.TryGetValue(current, out var role) && result.Add(current); current = role.ParentId)
            {
            }
        }

        return result;
    }

    /// <summary>Would <paramref name="parentId"/> be an acceptable parent of <paramref name="roleId"/> (null = no parent)? Rejects unknown parents, cycles and a hierarchy deeper than 5.</summary>
    public Result ValidateParent(string roleId, string? parentId)
    {
        if (parentId is null)
        {
            return Result.Success();
        }

        if (!_roles.ContainsKey(parentId))
        {
            return Result.Failure(Error.Validation("role.parent_not_found", "The parent role does not exist."));
        }

        var ancestors = 0;
        var seen = new HashSet<string>(StringComparer.Ordinal);
        for (var current = parentId; current is not null; current = _roles.TryGetValue(current, out var r) ? r.ParentId : null)
        {
            if (current == roleId || !seen.Add(current))
            {
                return Result.Failure(Error.Validation("role.cycle", "The role hierarchy must not contain a cycle."));
            }

            ancestors++;
        }

        var depth = ancestors + 1 + HeightBelow(roleId, 0);
        return depth > MaxDepth
            ? Result.Failure(Error.Validation("role.depth_exceeded", $"The role hierarchy may be at most {MaxDepth} levels deep."))
            : Result.Success();
    }

    private int HeightBelow(string roleId, int guard)
    {
        if (guard > 64)
        {
            return 0;
        }

        var best = 0;
        foreach (var child in _roles.Values.Where(r => r.ParentId == roleId))
        {
            best = Math.Max(best, 1 + HeightBelow(child.Id, guard + 1));
        }

        return best;
    }
}

/// <summary>Grant-ceiling rule (AB-14, BR-019): nobody can grant a permission they do not hold themselves.</summary>
public static class GrantCeiling
{
    private static readonly HashSet<string> OrganizationGrantable =
        PermissionCatalogue.BuiltInRolePermissions["organization-owner"].ToHashSet(StringComparer.Ordinal);

    /// <summary>
    /// Only permissions the <c>organization-owner</c> holds can be granted inside an organization. The rest (<c>platform.*</c>, signing keys) are platform-managed: reached through
    /// platform administrators, never through organization role assignments (ADR-002).
    /// </summary>
    public static bool IsOrganizationGrantable(string permission) => OrganizationGrantable.Contains(permission);

    /// <summary>The grant ceiling over the permissions a role or assignment would give. Registered application permissions (FR-AZ-006) are grantable too.</summary>
    public static Result Check(IReadOnlySet<string> held, IEnumerable<string> requested, IReadOnlySet<string>? registered = null) =>
        requested.Where(p => IsOrganizationGrantable(p) || (registered?.Contains(p) ?? false)).All(held.Contains)
            ? Result.Success()
            : Result.Failure(Error.Forbidden("authz.grant_ceiling", "You cannot grant a permission you do not hold."));
}

public static class CustomRoleRules
{
    /// <summary>A custom role holds organization-grantable catalogue permissions and the application permissions registered in the organization (FR-AZ-006).</summary>
    public static Result ValidatePermissions(IEnumerable<string> permissions, IReadOnlySet<string>? registered = null) =>
        permissions.All(p => (PermissionCatalogue.Exists(p) && GrantCeiling.IsOrganizationGrantable(p)) || (registered?.Contains(p) ?? false))
            ? Result.Success()
            : Result.Failure(Error.Validation("role.unknown_permission", "A custom role may only contain organization permissions from the catalogue or registered application permissions."));
}

/// <summary>Maps the platform roles of module 002 to built-in RBAC roles of the catalogue.</summary>
public static class PlatformRoleMapping
{
    public static bool TryMap(string? platformRole, out string rbacRole)
    {
        rbacRole = platformRole switch
        {
            "platform-owner" => "platform-owner",
            "platform-admin" => "platform-admin",
            "platform-security" => "security-admin",
            "platform-auditor" => "auditor",
            _ => string.Empty,
        };
        return rbacRole.Length > 0;
    }
}
