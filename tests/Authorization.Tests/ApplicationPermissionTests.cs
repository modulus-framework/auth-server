using Synvro.BuildingBlocks.Domain;
using Synvro.Modules.Authorization.Domain;

namespace Synvro.Authorization.Tests;

/// <summary>FR-AZ-006: application permissions (<c>&lt;resource&gt;.&lt;action&gt;</c>), their names, and the grant ceiling and roles that use them.</summary>
[Trait("FR", "FR-AZ-006")]
public class ApplicationPermissionTests
{
    [Theory]
    [InlineData("orders.read")]
    [InlineData("order-items.write_all")]
    [InlineData("a1.b2")]
    [Trait("AS", "AS-AZ-15")]
    public void A_well_formed_key_is_accepted(string key)
    {
        var created = PermissionRegistration.Create(key, "a description", null);

        Assert.True(created.IsSuccess, created.IsFailure ? created.Error.Message : null);
        Assert.Equal(key, created.Value.Key);
    }

    [Theory]
    [InlineData("orders")]
    [InlineData("orders.read.extra")]
    [InlineData("Orders.read")]
    [InlineData("1orders.read")]
    [InlineData("orders.")]
    [InlineData(".read")]
    [InlineData("orders read")]
    [InlineData("orders.*")]
    [InlineData("orders.read ")]
    [InlineData("authz.evaluate")]
    [InlineData("role.read")]
    [InlineData("")]
    [Trait("AS", "AS-AZ-15")]
    public void A_key_outside_the_form_or_reserved_is_refused(string key)
    {
        var created = PermissionRegistration.Create(key, null, null);

        Assert.True(created.IsFailure);
        Assert.Equal("permission.key_invalid", created.Error.Code);
    }

    [Fact]
    [Trait("AS", "AS-AZ-15")]
    public void A_key_longer_than_its_parts_allow_is_refused()
    {
        var part = new string('a', 49);

        Assert.True(PermissionRegistration.Create($"{part}.read", null, null).IsFailure);
        Assert.True(PermissionRegistration.Create($"orders.{part}", null, null).IsFailure);
    }

    [Fact]
    [Trait("AS", "AS-AZ-15")]
    public void A_description_over_200_characters_is_refused()
    {
        var created = PermissionRegistration.Create("orders.read", new string('x', 201), null);

        Assert.True(created.IsFailure);
        Assert.Equal("permission.description_invalid", created.Error.Code);
    }

    [Fact]
    [Trait("AS", "AS-AZ-14")]
    public void A_registered_key_can_be_given_by_someone_who_holds_it()
    {
        var registered = new HashSet<string>(StringComparer.Ordinal) { "orders.read" };

        var ceiling = GrantCeiling.Check(new HashSet<string>(StringComparer.Ordinal) { "orders.read" }, ["orders.read"], registered);

        Assert.True(ceiling.IsSuccess);
    }

    [Fact]
    [Trait("AS", "AS-AZ-15")]
    public void A_registered_key_cannot_be_given_by_someone_who_does_not_hold_it()
    {
        var registered = new HashSet<string>(StringComparer.Ordinal) { "orders.read" };

        var ceiling = GrantCeiling.Check(new HashSet<string>(StringComparer.Ordinal), ["orders.read"], registered);

        Assert.True(ceiling.IsFailure);
        Assert.Equal("authz.grant_ceiling", ceiling.Error.Code);
    }

    [Fact]
    [Trait("AS", "AS-AZ-15")]
    public void A_role_may_hold_a_registered_key_only_when_it_is_registered()
    {
        var registered = new HashSet<string>(StringComparer.Ordinal) { "orders.read" };

        Assert.True(CustomRoleRules.ValidatePermissions(["orders.read"], registered).IsSuccess);
        Assert.True(CustomRoleRules.ValidatePermissions(["orders.read"], new HashSet<string>(StringComparer.Ordinal)).IsFailure);
        Assert.True(CustomRoleRules.ValidatePermissions(["ghost.read"], registered).IsFailure);
    }

    [Fact]
    [Trait("AS", "AS-AZ-15")]
    public void A_role_may_still_hold_catalogue_permissions_without_any_registration()
    {
        Assert.True(CustomRoleRules.ValidatePermissions(["group.read"], new HashSet<string>(StringComparer.Ordinal)).IsSuccess);
    }

    [Fact]
    [Trait("AS", "AS-AZ-14")]
    public void The_organization_owner_holds_every_registered_permission_as_it_holds_the_catalogue()
    {
        var roles = RoleSet.WithBuiltIns([], new HashSet<string>(StringComparer.Ordinal) { "orders.read" });

        Assert.Contains("orders.read", roles.EffectivePermissions(["organization-owner"]));
        Assert.DoesNotContain("orders.read", roles.EffectivePermissions(["auditor"]));
    }

    [Fact]
    [Trait("AS", "AS-AZ-15")]
    public void A_registered_key_inherited_through_a_role_is_in_the_effective_set_of_its_child()
    {
        var parent = new RoleDefinition("parent", null, new HashSet<string>(StringComparer.Ordinal) { "orders.read" }, BuiltIn: false);
        var child = new RoleDefinition("child", "parent", new HashSet<string>(StringComparer.Ordinal), BuiltIn: false);

        var roles = RoleSet.WithBuiltIns([parent, child], new HashSet<string>(StringComparer.Ordinal) { "orders.read" });

        Assert.Contains("orders.read", roles.EffectivePermissions(["child"]));
        Assert.Contains("orders.read", roles.Registered);
    }
}
