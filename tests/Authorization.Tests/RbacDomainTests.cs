using Synvro.BuildingBlocks.Domain;
using Synvro.Modules.Authorization.Domain;

namespace Synvro.Modules.Authorization.Tests;

public class RbacDomainTests
{
    private static RoleSet Roles(params (string Id, string? Parent, string[] Perms)[] roles) =>
        new(roles.Select(r => new RoleDefinition(r.Id, r.Parent, r.Perms.ToHashSet(), BuiltIn: false)));

    // AS-AZ-01: R1 inherits R2; a holder of R1 gets permissions of both.
    [Fact]
    [Trait("FR", "FR-AZ-001")]
    [Trait("AS", "AS-AZ-01")]
    public void Effective_permissions_include_those_of_every_ancestor()
    {
        var set = Roles(("r1", "r2", ["a.read"]), ("r2", null, ["b.read"]));

        var effective = set.EffectivePermissions(["r1"]);

        Assert.Equal(["a.read", "b.read"], effective.Order());
    }

    [Fact]
    [Trait("FR", "FR-AZ-001")]
    [Trait("AS", "AS-AZ-01")]
    public void Without_the_assignment_the_permissions_are_gone()
    {
        var set = Roles(("r1", "r2", ["a.read"]), ("r2", null, ["b.read"]));

        Assert.Empty(set.EffectivePermissions([]));
        Assert.Empty(set.EffectivePermissions(["missing"]));
    }

    // AS-AZ-02: cycle or depth > 5 is rejected when saved.
    [Fact]
    [Trait("FR", "FR-AZ-001")]
    [Trait("AS", "AS-AZ-02")]
    public void A_cycle_is_rejected()
    {
        var set = Roles(("a", "b", []), ("b", null, []));

        var result = set.ValidateParent("b", "a");

        Assert.True(result.IsFailure);
        Assert.Equal("role.cycle", result.Error.Code);
    }

    [Fact]
    [Trait("FR", "FR-AZ-001")]
    [Trait("AS", "AS-AZ-02")]
    public void A_role_cannot_be_its_own_parent()
    {
        var set = Roles(("a", null, []));

        Assert.Equal("role.cycle", set.ValidateParent("a", "a").Error.Code);
    }

    [Fact]
    [Trait("FR", "FR-AZ-001")]
    [Trait("AS", "AS-AZ-02")]
    public void Depth_up_to_five_is_accepted_and_six_is_rejected()
    {
        // chain r1 -> r2 -> r3 -> r4 -> r5 (depth 5 counting r1 as level 1)
        var set = Roles(("r1", "r2", []), ("r2", "r3", []), ("r3", "r4", []), ("r4", "r5", []), ("r5", null, []), ("top", null, []));

        Assert.True(set.ValidateParent("r5", null).IsSuccess);
        var tooDeep = set.ValidateParent("r5", "top");   // top above r5 is fine: chain r1..r5,top = 6 levels
        Assert.True(tooDeep.IsFailure);
        Assert.Equal("role.depth_exceeded", tooDeep.Error.Code);
        Assert.True(set.ValidateParent("r4", "r5").IsSuccess);
    }

    [Fact]
    [Trait("FR", "FR-AZ-001")]
    public void An_unknown_parent_is_rejected()
    {
        var set = Roles(("a", null, []));

        Assert.Equal("role.parent_not_found", set.ValidateParent("a", "zzz").Error.Code);
    }

    // AS-AZ-04: grant ceiling.
    [Fact]
    [Trait("FR", "FR-AZ-002")]
    [Trait("AS", "AS-AZ-04")]
    public void Nobody_can_grant_a_permission_they_do_not_hold()
    {
        var held = new HashSet<string> { "user.read", "role.manage" };

        Assert.True(GrantCeiling.Check(held, ["user.read"]).IsSuccess);
        var over = GrantCeiling.Check(held, ["user.read", "user.suspend"]);
        Assert.Equal("authz.grant_ceiling", over.Error.Code);
        Assert.Equal(ErrorKind.Forbidden, over.Error.Kind);
    }

    [Fact]
    [Trait("FR", "FR-AZ-002")]
    [Trait("AS", "AS-AZ-04")]
    public void Custom_roles_may_only_compose_catalogue_permissions()
    {
        Assert.True(CustomRoleRules.ValidatePermissions(["user.read"]).IsSuccess);
        var bad = CustomRoleRules.ValidatePermissions(["user.read", "made.up"]);
        Assert.Equal("role.unknown_permission", bad.Error.Code);
    }

    [Fact]
    [Trait("FR", "FR-AZ-002")]
    [Trait("AS", "AS-AZ-04")]
    public void Built_in_roles_are_immutable()
    {
        var builtIn = new RoleDefinition("auditor", null, new HashSet<string>(), BuiltIn: true);

        Assert.Equal("role.built_in_immutable", builtIn.EnsureEditable().Error.Code);
        Assert.True(new RoleDefinition("x", null, new HashSet<string>(), BuiltIn: false).EnsureEditable().IsSuccess);
    }

    [Fact]
    [Trait("FR", "FR-AZ-002")]
    public void Built_in_roles_resolve_from_the_catalogue()
    {
        var set = RoleSet.WithBuiltIns([]);

        Assert.Contains("user.suspend", set.EffectivePermissions(["organization-admin"]));
        Assert.DoesNotContain("user.suspend", set.EffectivePermissions(["auditor"]));
        Assert.Contains("organization.create", set.EffectivePermissions(["platform-owner"]));
        Assert.DoesNotContain("organization.create", set.EffectivePermissions(["organization-owner"]));
    }

    [Fact]
    [Trait("FR", "FR-AZ-002")]
    [Trait("FR", "FR-USR-003")]
    [Trait("AS", "AS-USR-41")]
    public void Requiring_a_password_change_is_its_own_permission_held_by_three_built_in_roles_only()
    {
        var set = RoleSet.WithBuiltIns([]);

        foreach (var role in new[] { "organization-owner", "organization-admin", "security-admin" })
        {
            Assert.Contains("user.require_password_change", set.EffectivePermissions([role]));
        }

        foreach (var role in new[] { "auditor", "unit-admin", "app-admin", "platform-owner" })
        {
            Assert.DoesNotContain("user.require_password_change", set.EffectivePermissions([role]));
        }

        var custom = RoleSet.WithBuiltIns([new RoleDefinition("editor", "auditor", new HashSet<string> { "user.update" }, false)]);
        Assert.DoesNotContain("user.require_password_change", custom.EffectivePermissions(["editor"]));
    }

    [Fact]
    [Trait("FR", "FR-AZ-002")]
    [Trait("FR", "FR-USR-002")]
    public void Inviting_a_user_is_its_own_permission_held_by_three_built_in_roles_only()
    {
        var set = RoleSet.WithBuiltIns([]);

        foreach (var role in new[] { "organization-owner", "organization-admin", "security-admin" })
        {
            Assert.Contains("user.invite", set.EffectivePermissions([role]));
        }

        foreach (var role in new[] { "auditor", "unit-admin", "platform-owner" })
        {
            Assert.DoesNotContain("user.invite", set.EffectivePermissions([role]));
        }

        // A role with user.create but not user.invite cannot invite: nothing implies it.
        var custom = RoleSet.WithBuiltIns([new RoleDefinition("creator", "auditor", new HashSet<string> { "user.create" }, false)]);
        Assert.DoesNotContain("user.invite", custom.EffectivePermissions(["creator"]));
    }

    [Theory]
    [Trait("FR", "FR-RLM-009")]
    [InlineData("organization.owner_recovery.request")]
    [InlineData("organization.owner_recovery.approve")]
    public void Owner_recovery_is_requested_and_approved_by_platform_roles_only(string permission)
    {
        var holders = PermissionCatalogue.BuiltInRolePermissions.Where(r => r.Value.Contains(permission)).Select(r => r.Key);
        Assert.Equal(["platform-admin", "platform-owner"], holders.Order(StringComparer.Ordinal));
        Assert.False(GrantCeiling.IsOrganizationGrantable(permission));
        Assert.True(CustomRoleRules.ValidatePermissions([permission]).IsFailure);
    }

    [Fact]
    [Trait("FR", "FR-RLM-011")]
    [Trait("AS", "AS-RLM-41")]
    public void Among_built_in_roles_only_the_platform_owner_manages_legal_holds_and_no_tenant_can_grant_it()
    {
        const string Permission = "organization.legal_hold.manage";
        var holders = PermissionCatalogue.BuiltInRolePermissions.Where(r => r.Value.Contains(Permission)).Select(r => r.Key);
        Assert.Equal(["platform-owner"], holders);
        Assert.False(GrantCeiling.IsOrganizationGrantable(Permission));
        Assert.True(CustomRoleRules.ValidatePermissions([Permission]).IsFailure);
    }

    [Fact]
    [Trait("FR", "FR-RLM-009")]
    public void Among_built_in_roles_only_the_organization_owner_may_cancel_an_owner_recovery()
    {
        var holders = PermissionCatalogue.BuiltInRolePermissions.Where(r => r.Value.Contains("organization.owner_recovery.cancel")).Select(r => r.Key);
        Assert.Equal(["organization-owner"], holders);
    }

    // Whoever may ask for a report may also fetch it.
    [Fact]
    [Trait("FR", "FR-API-007")]
    [Trait("AS", "AS-API-09")]
    public void Every_built_in_role_that_may_request_a_report_may_read_it()
    {
        Assert.All(PermissionCatalogue.BuiltInRolePermissions.Where(r => r.Value.Contains("report.request")), r => Assert.Contains("report.read", r.Value));
    }

    [Fact]
    [Trait("FR", "FR-AZ-002")]
    public void The_catalogue_matches_the_spec_table()
    {
        var spec = File.ReadAllLines(FindSpec()).Where(l => l.StartsWith("| `", StringComparison.Ordinal))
            .Select(l => l.Split('|')[1].Trim().Trim('`')).ToHashSet();

        Assert.True(spec.SetEquals(PermissionCatalogue.All));
    }

    private static string FindSpec()
    {
        var dir = AppContext.BaseDirectory;
        while (dir is not null && !File.Exists(Path.Combine(dir, "Synvro.slnx")))
        {
            dir = Path.GetDirectoryName(dir);
        }

        return Path.Combine(dir!, "specs", "013-authorization", "contracts", "permission-catalogue.md");
    }
}
