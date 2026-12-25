using Synvro.BuildingBlocks.Application;
using Synvro.BuildingBlocks.Application.Commands;
using Synvro.BuildingBlocks.Application.Events;
using Synvro.BuildingBlocks.Organizations;
using Synvro.Modules.OrganizationTenancy.Contracts;
using Synvro.Modules.PlatformBootstrap.Contracts;
using Synvro.Modules.Protocol.Contracts;
using Synvro.Modules.Sessions.Application;
using Synvro.Modules.Sessions.Contracts;

namespace Synvro.Modules.Sessions.Tests;

/// <summary>FR-SES-013, AS-SES-27: a platform owner signs out everyone in a tenant. The command pipeline checks the permission and step-up; the handler checks the rest.</summary>
public class SignOutTenantTests
{
    private static readonly Guid PlatformOrg = Guid.CreateVersion7();
    private static readonly Guid Tenant = Guid.CreateVersion7();
    private static readonly Guid Owner = Guid.CreateVersion7();

    private sealed record Context(OrganizationId OrganizationId, string Slug, Uri Issuer) : IOrganizationContext;

    private sealed class World : IPlatformCaller, IPlatformAdminRoleSource, IOrganizationContextAccessor, ICurrentActor, IOrganizationExistence, IOrganizationSessionSignOut, ITenantTokenSignOut, IPlatformTrailAccess
    {
        public bool OnPlatform { get; set; } = true;

        public string? Role { get; set; } = "platform-owner";

        public Guid? CallerId { get; set; } = Owner;

        public bool TenantExists { get; set; } = true;

        public List<Guid> SignedOut { get; } = [];

        public List<Guid> Revoked { get; } = [];

        public IOrganizationContext? Current { get; } = new Context(new OrganizationId(PlatformOrg), "platform", new Uri("https://platform.example/"));

        public EventActor Actor => new("platform_admin", CallerId);

        public Task<bool> IsPlatformCallerAsync(CancellationToken ct) => Task.FromResult(OnPlatform);

        public Task<string?> RoleOfAsync(Guid organizationId, Guid userRef, CancellationToken ct) => Task.FromResult(organizationId == PlatformOrg ? Role : null);

        public Task<bool> ExistsAsync(Guid organizationId, CancellationToken ct) => Task.FromResult(TenantExists && organizationId == Tenant);

        public Task<int> SignOutAllAsync(Guid organizationId, CancellationToken ct)
        {
            SignedOut.Add(organizationId);
            return Task.FromResult(3);
        }

        public Task<int> QueueSignOutAsync(Guid organizationId, CancellationToken ct)
        {
            Revoked.Add(organizationId);
            return Task.FromResult(2);
        }

        public int TrailEntries { get; private set; }

        public Task EnterAsync(CancellationToken ct)
        {
            TrailEntries++;
            return Task.CompletedTask;
        }

        public SignOutTenantHandler Handler() => new(this, this, this, this, this, this, this, this);
    }

    [Fact]
    [Trait("FR", "FR-SES-013")]
    [Trait("AS", "AS-SES-27")]
    public async Task A_platform_owner_signs_out_the_target_organization_and_only_it()
    {
        var world = new World();

        var result = await world.Handler().HandleAsync(new SignOutTenantCommand(Tenant, "incident 42"), default);

        Assert.True(result.IsSuccess);
        Assert.Equal(new OrganizationSignedOut(3, 2), result.Value);
        Assert.Equal([Tenant], world.SignedOut);
        Assert.Equal([Tenant], world.Revoked);
        Assert.Equal(1, world.TrailEntries);
    }

    [Theory]
    [Trait("FR", "FR-SES-013")]
    [Trait("AS", "AS-SES-27")]
    [InlineData(false, "platform-owner", true)] // not acting on the platform
    [InlineData(true, "platform-admin", true)] // an administrator who is not an owner
    [InlineData(true, null, true)] // no longer an active administrator
    [InlineData(true, "platform-owner", false)] // no caller id
    public async Task Anyone_but_a_current_platform_owner_is_refused_and_nobody_is_signed_out(bool onPlatform, string? role, bool hasCaller)
    {
        var world = new World { OnPlatform = onPlatform, Role = role, CallerId = hasCaller ? Owner : null };

        var result = await world.Handler().HandleAsync(new SignOutTenantCommand(Tenant, "incident"), default);

        Assert.Equal("authz.denied", result.Error.Code);
        Assert.Empty(world.SignedOut);
        Assert.Empty(world.Revoked);
        Assert.Equal(0, world.TrailEntries); // a refused caller never gets the platform role
    }

    [Theory]
    [Trait("FR", "FR-SES-013")]
    [Trait("AS", "AS-SES-27")]
    [InlineData(null)]
    [InlineData(" ")]
    [InlineData("501")]
    public async Task Without_a_reason_or_with_too_long_a_one_nobody_is_signed_out(string? reason)
    {
        var world = new World();

        var result = await world.Handler().HandleAsync(new SignOutTenantCommand(Tenant, reason == "501" ? new string('x', 501) : reason), default);

        Assert.Equal("session.reason_required", result.Error.Code);
        Assert.Empty(world.SignedOut);
    }

    [Fact]
    [Trait("FR", "FR-SES-013")]
    [Trait("AS", "AS-SES-27")]
    public async Task An_unknown_organization_is_not_found_and_the_platform_organization_is_left_to_its_own_route()
    {
        var world = new World { TenantExists = false };
        Assert.Equal("organization.not_found", (await world.Handler().HandleAsync(new SignOutTenantCommand(Tenant, "r"), default)).Error.Code);
        Assert.Equal("organization.platform_protected", (await world.Handler().HandleAsync(new SignOutTenantCommand(PlatformOrg, "r"), default)).Error.Code);
        Assert.Empty(world.SignedOut);
    }

    [Theory]
    [Trait("FR", "FR-SES-013")]
    [Trait("AS", "AS-SES-27")]
    [InlineData("platform_admin", true, true)]
    [InlineData("platform_admin", false, false)] // an organization that does not exist
    [InlineData("user", true, false)] // a tenant's own administrator may not write into another trail
    public async Task Only_a_platform_administrator_writes_into_an_existing_organizations_trail(string actorType, bool exists, bool found)
    {
        var world = new World { TenantExists = exists };
        var trail = new SignOutTenantTrail(new Fixed(actorType), world);

        var target = await trail.FindAsync(new SignOutTenantCommand(Tenant, "r"), default);

        Assert.Equal(found ? new OrganizationId(Tenant) : null, target);
    }

    private sealed class Fixed(string type) : ICurrentActor
    {
        public EventActor Actor => new(type, Owner);
    }
}
