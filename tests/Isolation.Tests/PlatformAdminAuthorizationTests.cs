using Microsoft.Extensions.DependencyInjection;
using Npgsql;
using Synvro.BuildingBlocks.Application;
using Synvro.BuildingBlocks.Application.Commands;
using Synvro.BuildingBlocks.Application.Events;
using Synvro.BuildingBlocks.Domain;
using Synvro.BuildingBlocks.Infrastructure.Persistence;
using Synvro.BuildingBlocks.Organizations;
using Synvro.Modules.Authorization.Infrastructure;
using Synvro.Modules.OrganizationTenancy.Application.Queries;
using Synvro.Modules.OrganizationTenancy.Application.ReservedSlugs;
using Synvro.Modules.OrganizationTenancy.Infrastructure;
using Synvro.Modules.PlatformBootstrap.Application.Admins;
using Synvro.Modules.PlatformBootstrap.Application.Setup;
using Synvro.Modules.PlatformBootstrap.Contracts;
using Synvro.Modules.PlatformBootstrap.Infrastructure;
using Synvro.Modules.UsersCredentials.Infrastructure;

namespace Synvro.Isolation.Tests;

/// <summary>Platform administrators through the real authorizer, platform-caller check and identity port: the bridge from module 002 roles to RBAC (FR-AZ-002, FR-PLT-003, BR-019).</summary>
[Collection("postgres")]
public class PlatformAdminAuthorizationTests(PostgresFixture pg)
{
    private sealed class StepUpOk : IStepUpVerifier
    {
        public Task<bool> IsSatisfiedAsync(CancellationToken ct) => Task.FromResult(true);
    }

    private sealed class FixedActor(EventActor actor) : ICurrentActor
    {
        public EventActor Actor { get; } = actor;
    }

    private sealed class Correlation : ICorrelationContext
    {
        public string Id => "it-bridge";
    }

    private sealed class UtcClock : IClock
    {
        public DateTimeOffset UtcNow => DateTimeOffset.UtcNow;
    }

    private sealed record Ctx(OrganizationId OrganizationId, string Slug, Uri Issuer) : IOrganizationContext;

    private ServiceProvider Services(EventActor actor)
    {
        var s = new ServiceCollection();
        s.AddLogging();
        s.AddSynvroCommands();
        s.AddSynvroPersistence(pg.AppConnectionString);
        s.AddOrganizationTenancy();
        s.AddPlatformBootstrap(new PlatformOptions("platform.auth.localhost"));
        s.AddSingleton<Microsoft.Extensions.Configuration.IConfiguration>(new Microsoft.Extensions.Configuration.ConfigurationBuilder().Build()); // the host always has one
        s.AddUsersModule(new Synvro.Modules.UsersCredentials.Infrastructure.BreachedPasswordOptions(null));
        s.AddAuthorizationModule();
        s.AddSingleton<IStepUpVerifier, StepUpOk>();
        s.AddSingleton<ICurrentActor>(new FixedActor(actor));
        s.AddSingleton<ICorrelationContext, Correlation>();
        s.AddSingleton<IClock, UtcClock>();
        s.AddSingleton<IIdempotencyStore, InMemoryIdempotencyStore>();
        return s.BuildServiceProvider();
    }

    private async Task ExecAsync(string sql, params (string, object)[] ps)
    {
        await using var c = await pg.Migrator.OpenConnectionAsync();
        await using var cmd = new NpgsqlCommand(sql, c);
        foreach (var (n, v) in ps)
        {
            cmd.Parameters.AddWithValue(n, v);
        }

        await cmd.ExecuteNonQueryAsync();
    }

    private async Task<(Guid Platform, Guid Owner)> SeedPlatformAsync(string role = "platform-owner", string status = "Active")
    {
        Guid platform = Guid.CreateVersion7(), user = Guid.CreateVersion7();
        await ExecAsync("DELETE FROM platform.platform_admins");
        await ExecAsync("UPDATE platform.setup_state SET setup_completed_at = now(), token_hash = NULL, token_expires_at = NULL, platform_organization_id = @p", ("p", platform));
        await ExecAsync("INSERT INTO platform.platform_admins (id, user_ref, role, status) VALUES (@id, @u, @r, @s)", ("id", Guid.CreateVersion7()), ("u", user), ("r", role), ("s", status));
        return (platform, user);
    }

    private static async Task<T> InAsync<T>(ServiceProvider sp, Guid org, Func<IServiceProvider, Task<T>> action)
    {
        await using var scope = sp.CreateAsyncScope();
        scope.ServiceProvider.GetRequiredService<IOrganizationContextSetter>().Set(new Ctx(new OrganizationId(org), "platform", new Uri("https://platform.auth.localhost/")));
        return await action(scope.ServiceProvider);
    }

    private static Task<bool> AllowedAsync(ServiceProvider sp, Guid org, string permission) =>
        InAsync(sp, org, p => p.GetRequiredService<IPermissionAuthorizer>().IsAllowedAsync(permission, default));

    [Fact]
    [Trait("FR", "FR-AZ-002")]
    [Trait("FR", "FR-PLT-003")]
    public async Task A_platform_owner_may_manage_administrators_and_an_auditor_may_only_read()
    {
        var (platform, owner) = await SeedPlatformAsync("platform-owner");
        await using (var sp = Services(new EventActor("platform_admin", owner)))
        {
            Assert.True(await AllowedAsync(sp, platform, "platform.admin.manage"));
        }

        (platform, var auditor) = await SeedPlatformAsync("platform-auditor");
        await using var sp2 = Services(new EventActor("platform_admin", auditor));
        Assert.True(await AllowedAsync(sp2, platform, "platform.admin.read"));
        Assert.False(await AllowedAsync(sp2, platform, "platform.admin.manage"));
    }

    // BR-019: the same administrator has nothing in a customer organization.
    [Fact]
    [Trait("FR", "FR-AZ-002")]
    public async Task Platform_power_does_not_reach_another_organization()
    {
        var (_, owner) = await SeedPlatformAsync("platform-owner");
        await using var sp = Services(new EventActor("platform_admin", owner));

        Assert.False(await AllowedAsync(sp, Guid.CreateVersion7(), "platform.admin.manage"));
    }

    [Fact]
    [Trait("FR", "FR-AZ-002")]
    public async Task A_disabled_administrator_has_no_permissions()
    {
        var (platform, owner) = await SeedPlatformAsync("platform-owner", "Disabled");
        await using var sp = Services(new EventActor("platform_admin", owner));

        Assert.False(await AllowedAsync(sp, platform, "platform.admin.manage"));
    }

    // The whole chain: real authorizer, platform-caller check, identity port, platform scope, audit and event.
    [Fact]
    [Trait("FR", "FR-PLT-003")]
    [Trait("FR", "FR-AZ-002")]
    public async Task A_platform_owner_invites_an_administrator_end_to_end()
    {
        var (platform, owner) = await SeedPlatformAsync("platform-owner");
        await using var sp = Services(new EventActor("platform_admin", owner));

        var invited = await InAsync(sp, platform, p => p.GetRequiredService<ICommandBus>().SendAsync(new InvitePlatformAdminCommand("new.admin@example.com", "platform-admin", null)));

        Assert.True(invited.IsSuccess, invited.IsFailure ? invited.Error.Code : null);
        await using var c = await pg.Migrator.OpenConnectionAsync();
        await using var cmd = new NpgsqlCommand("SELECT status FROM users.users WHERE organization_id = @o AND username = 'new.admin@example.com'", c);
        cmd.Parameters.AddWithValue("o", platform);
        Assert.Equal("Pending", (string)(await cmd.ExecuteScalarAsync())!);
    }

    // AS-PLT-07: a tenant owner may assign any organization role to anyone in the tenant, also built-in ones that carry platform permissions (auditor). Holding the permission is not
    // enough for what belongs to the whole installation: the caller must be a platform caller.
    [Fact]
    [Trait("FR", "FR-PLT-004")]
    [Trait("FR", "FR-AZ-002")]
    [Trait("AS", "AS-PLT-07")]
    public async Task No_organization_role_lets_a_tenant_read_what_belongs_to_the_platform()
    {
        await SeedPlatformAsync();
        Guid tenant = Guid.CreateVersion7(), user = Guid.CreateVersion7();
        foreach (var role in new[] { "organization-owner", "security-admin", "auditor", "app-admin" })
        {
            await ExecAsync("INSERT INTO authz.role_assignments (id, organization_id, subject_type, subject_id, role_ref, assigned_by) VALUES (@id, @o, 'user', @u, @r, @u)", ("id", Guid.CreateVersion7()), ("o", tenant), ("u", user), ("r", role));
        }

        await using var sp = Services(new EventActor("user", user));
        Assert.True(await AllowedAsync(sp, tenant, "platform.admin.read")); // the permission alone is held: the refusals below must not rest on it

        var admins = await InAsync(sp, tenant, p => p.GetRequiredService<PlatformAdminQueries>().ListAsync(null, default));
        var reserved = await InAsync(sp, tenant, p => p.GetRequiredService<ReservedSlugReader>().ListAsync(default));
        var organizations = await InAsync(sp, tenant, p => p.GetRequiredService<OrganizationQueries>().ListAsync(null, null, default));

        Assert.Equal("authz.denied", admins.IsFailure ? admins.Error.Code : "platform administrators were listed");
        Assert.Equal("authz.denied", reserved.IsFailure ? reserved.Error.Code : "reserved names were listed");
        Assert.Equal("authz.denied", organizations.IsFailure ? organizations.Error.Code : "organizations were listed");
    }

    [Fact]
    [Trait("FR", "FR-PLT-004")]
    [Trait("AS", "AS-PLT-07")]
    public async Task A_platform_auditor_reads_administrators_and_reserved_names_in_the_platform_organization()
    {
        var (platform, auditor) = await SeedPlatformAsync("platform-auditor");
        await using var sp = Services(new EventActor("platform_admin", auditor));

        Assert.True((await InAsync(sp, platform, p => p.GetRequiredService<PlatformAdminQueries>().ListAsync(null, default))).IsSuccess);
        Assert.True((await InAsync(sp, platform, p => p.GetRequiredService<ReservedSlugReader>().ListAsync(default))).IsSuccess);
    }

    [Fact]
    [Trait("FR", "FR-PLT-003")]
    [Trait("FR", "FR-AZ-002")]
    public async Task A_platform_auditor_cannot_invite_administrators()
    {
        var (platform, auditor) = await SeedPlatformAsync("platform-auditor");
        await using var sp = Services(new EventActor("platform_admin", auditor));

        var result = await InAsync(sp, platform, p => p.GetRequiredService<ICommandBus>().SendAsync(new InvitePlatformAdminCommand("x@example.com", "platform-admin", null)));

        Assert.Equal(ErrorKind.Forbidden, result.Error.Kind);
    }
}
