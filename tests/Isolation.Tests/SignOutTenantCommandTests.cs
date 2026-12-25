using Microsoft.Extensions.DependencyInjection;
using Npgsql;
using Synvro.BuildingBlocks.Application;
using Synvro.BuildingBlocks.Application.Commands;
using Synvro.BuildingBlocks.Application.Events;
using Synvro.BuildingBlocks.Domain;
using Synvro.BuildingBlocks.Infrastructure.Persistence;
using Synvro.BuildingBlocks.Organizations;
using Synvro.Modules.OrganizationTenancy.Contracts;
using Synvro.Modules.PlatformBootstrap.Contracts;
using Synvro.Modules.Protocol.Contracts;
using Synvro.Modules.Sessions.Application;
using Synvro.Modules.Sessions.Contracts;
using Synvro.Modules.Sessions.Infrastructure;

namespace Synvro.Isolation.Tests;

/// <summary>
/// AS-SES-27 through the real command pipeline on a real database, where row-level security decides who may write into which organization. Faked: who the caller is, what modules 002
/// and 013 answer, and the token sweep of module 007.
/// </summary>
[Collection("postgres")]
[Trait("FR", "FR-SES-013")]
[Trait("AS", "AS-SES-27")]
public class SignOutTenantCommandTests(PostgresFixture pg)
{
    private sealed record Context(OrganizationId OrganizationId, string Slug, Uri Issuer) : IOrganizationContext;

    private sealed class World : ICurrentActor, IPermissionAuthorizer, IStepUpVerifier, IPlatformCaller, IPlatformAdminRoleSource, IOrganizationExistence, ITenantTokenSignOut,
        IOrganizationSessionPolicy, ICorrelationContext, IClock
    {
        public Guid Platform { get; } = Guid.CreateVersion7();

        public Guid Tenant { get; } = Guid.CreateVersion7();

        public EventActor Actor { get; } = new("platform_admin", Guid.CreateVersion7());

        public string Id => "it-sign-out";

        public DateTimeOffset UtcNow => DateTimeOffset.UtcNow;

        public Task<bool> IsAllowedAsync(string permission, CancellationToken cancellationToken) => Task.FromResult(true);

        public Task<bool> IsSatisfiedAsync(CancellationToken cancellationToken) => Task.FromResult(true);

        public Task<bool> IsPlatformCallerAsync(CancellationToken cancellationToken) => Task.FromResult(true);

        public Task<string?> RoleOfAsync(Guid organizationId, Guid userRef, CancellationToken cancellationToken) => Task.FromResult<string?>(organizationId == Platform ? "platform-owner" : null);

        public Task<bool> ExistsAsync(Guid organizationId, CancellationToken cancellationToken) => Task.FromResult(organizationId == Tenant);

        public Task<int> QueueSignOutAsync(Guid organizationId, CancellationToken cancellationToken) => Task.FromResult(0);

        public Task<TimeSpan> AbsoluteLifetimeAsync(Guid organizationId, CancellationToken cancellationToken) => Task.FromResult(TimeSpan.FromHours(12));
    }

    private ServiceProvider Services(World world)
    {
        var s = new ServiceCollection();
        s.AddLogging();
        s.AddSynvroCommands();
        s.AddSynvroPersistence(pg.AppConnectionString);
        s.AddSingleton(TimeProvider.System);
        s.AddSessionsModule();
        s.AddSingleton<ICurrentActor>(world);
        s.AddSingleton<IPermissionAuthorizer>(world);
        s.AddSingleton<IStepUpVerifier>(world);
        s.AddSingleton<IPlatformCaller>(world);
        s.AddSingleton<IPlatformAdminRoleSource>(world);
        s.AddSingleton<IOrganizationExistence>(world);
        s.AddSingleton<ITenantTokenSignOut>(world);
        s.AddSingleton<IOrganizationSessionPolicy>(world);
        s.AddSingleton<ICorrelationContext>(world);
        s.AddSingleton<IClock>(world);
        return s.BuildServiceProvider();
    }

    private async Task<string> ScalarAsync(string sql, Guid organization)
    {
        await using var c = await pg.Migrator.OpenConnectionAsync();
        await using var cmd = new NpgsqlCommand(sql, c);
        cmd.Parameters.AddWithValue("o", organization);
        return Convert.ToString(await cmd.ExecuteScalarAsync(), System.Globalization.CultureInfo.InvariantCulture) ?? string.Empty;
    }

    [Fact]
    public async Task A_platform_owner_signs_out_a_tenant_and_both_trails_record_it()
    {
        var world = new World();
        await using var services = Services(world);
        await using (var other = services.CreateAsyncScope())
        {
            await other.ServiceProvider.GetRequiredService<ISessionService>().CreateAsync(world.Tenant, Guid.CreateVersion7(), ["pwd"], default);
        }

        await using var scope = services.CreateAsyncScope();
        scope.ServiceProvider.GetRequiredService<IOrganizationContextSetter>().Set(new Context(new OrganizationId(world.Platform), "platform", new Uri("https://platform.auth.localhost/")));

        var result = await scope.ServiceProvider.GetRequiredService<ICommandBus>().SendAsync(new SignOutTenantCommand(world.Tenant, "incident 42"));

        Assert.True(result.IsSuccess, result.IsSuccess ? string.Empty : result.Error.Code);
        Assert.Equal(1, result.Value.Sessions);
        Assert.Equal("0", await ScalarAsync("SELECT count(*) FROM sessions.sessions WHERE organization_id = @o AND revoked_at IS NULL", world.Tenant));
        const string Records = "SELECT count(*) FROM audit.audit_events WHERE scope_key = @o::text AND action = 'session.revoke_organization' AND outcome = 'success'";
        Assert.Equal("1", await ScalarAsync(Records, world.Platform));
        Assert.Equal("1", await ScalarAsync(Records, world.Tenant));
    }
}
