using Synvro.BuildingBlocks.Application.Events;
using Synvro.Modules.Authorization.Application;
using Synvro.Modules.Authorization.Domain;
using Synvro.Modules.PlatformBootstrap.Contracts;

namespace Synvro.Modules.Authorization.Tests;

/// <summary>FR-AZ-002 / FR-PLT-003: platform administrators get their RBAC role from module 002's administrator list, only in the Platform Organization.</summary>
public class PlatformRoleBridgeTests
{
    private static readonly Guid Platform = Guid.CreateVersion7();
    private static readonly Guid Other = Guid.CreateVersion7();
    private static readonly Guid User = Guid.CreateVersion7();

    private sealed class Inner(params string[] roles) : ISubjectRoleDirectory
    {
        public Task<IReadOnlyList<string>> RoleIdsAsync(Guid organizationId, EventActor actor, CancellationToken ct) => Task.FromResult<IReadOnlyList<string>>(roles);
    }

    private sealed class Source(string? role) : IPlatformAdminRoleSource
    {
        public Task<string?> RoleOfAsync(Guid organizationId, Guid userRef, CancellationToken ct) => Task.FromResult(organizationId == Platform ? role : null);
    }

    private static PlatformAwareRoleDirectory Make(string? platformRole, params string[] assigned) => new(new Inner(assigned), new Source(platformRole));

    [Theory]
    [Trait("FR", "FR-AZ-002")]
    [InlineData("platform-owner", "platform-owner")]
    [InlineData("platform-admin", "platform-admin")]
    [InlineData("platform-security", "security-admin")]
    [InlineData("platform-auditor", "auditor")]
    public async Task A_platform_administrator_holds_the_mapped_role_in_the_platform_organization(string wire, string expected)
    {
        var roles = await Make(wire).RoleIdsAsync(Platform, new EventActor("platform_admin", User), default);
        Assert.Equal([expected], roles);
    }

    [Fact]
    [Trait("FR", "FR-AZ-002")]
    public async Task The_platform_role_is_added_to_assigned_roles()
    {
        var roles = await Make("platform-owner", "auditor").RoleIdsAsync(Platform, new EventActor("platform_admin", User), default);
        Assert.Equal(["auditor", "platform-owner"], roles.Order());
    }

    // BR-019: an administrator never carries platform power into a customer organization.
    [Fact]
    [Trait("FR", "FR-AZ-002")]
    public async Task No_platform_role_outside_the_platform_organization()
    {
        Assert.Empty(await Make("platform-owner").RoleIdsAsync(Other, new EventActor("platform_admin", User), default));
    }

    [Theory]
    [Trait("FR", "FR-AZ-002")]
    [InlineData("user")]
    [InlineData("service")]
    public async Task Only_platform_admin_actors_get_the_platform_role(string actorType)
    {
        Assert.Empty(await Make("platform-owner").RoleIdsAsync(Platform, new EventActor(actorType, User), default));
    }

    [Fact]
    [Trait("FR", "FR-AZ-002")]
    public async Task A_disabled_or_unknown_administrator_gets_nothing()
    {
        Assert.Empty(await Make(null).RoleIdsAsync(Platform, new EventActor("platform_admin", User), default));
    }

    [Fact]
    [Trait("FR", "FR-AZ-002")]
    public async Task An_unrecognised_platform_role_maps_to_nothing()
    {
        Assert.Empty(await Make("platform-wizard").RoleIdsAsync(Platform, new EventActor("platform_admin", User), default));
    }

    [Fact]
    [Trait("FR", "FR-AZ-002")]
    public void Every_mapped_role_exists_in_the_catalogue()
    {
        foreach (var wire in new[] { "platform-owner", "platform-admin", "platform-security", "platform-auditor" })
        {
            Assert.True(PlatformRoleMapping.TryMap(wire, out var role));
            Assert.True(PermissionCatalogue.BuiltInRolePermissions.ContainsKey(role));
        }
    }
}
