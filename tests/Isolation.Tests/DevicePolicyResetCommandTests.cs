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
using Synvro.Modules.Sessions.Application;
using Synvro.Modules.Sessions.Infrastructure;

namespace Synvro.Isolation.Tests;

/// <summary>
/// AS-SES-33 to AS-SES-35 through the real command pipeline on a real database, where row-level security decides who may change what. Faked: who the caller is and what modules 002
/// and 013 answer.
/// </summary>
[Collection("postgres")]
[Trait("FR", "FR-SES-015")]
public class DevicePolicyResetCommandTests(PostgresFixture pg)
{
    private sealed record Context(OrganizationId OrganizationId, string Slug, Uri Issuer) : IOrganizationContext;

    private sealed class World : ICurrentActor, IPermissionAuthorizer, IStepUpVerifier, IPlatformCaller, IPlatformAdminRoleSource, IOrganizationExistence, ICorrelationContext, IClock
    {
        public Guid Platform { get; } = Guid.CreateVersion7();

        public Guid Tenant { get; } = Guid.CreateVersion7();

        public Guid Requester { get; } = Guid.CreateVersion7();

        public Guid Owner { get; } = Guid.CreateVersion7();

        public Guid Admin { get; } = Guid.CreateVersion7();

        public Guid SecondAdmin { get; } = Guid.CreateVersion7();

        public Guid Caller { get; set; }

        public bool SteppedUp { get; set; } = true;

        public DateTimeOffset UtcNow { get; set; } = DateTimeOffset.UtcNow;

        public EventActor Actor => new("platform_admin", Caller);

        public string Id => "it-policy-reset";

        public Task<bool> IsAllowedAsync(string permission, CancellationToken cancellationToken) => Task.FromResult(true);

        public Task<bool> IsSatisfiedAsync(CancellationToken cancellationToken) => Task.FromResult(SteppedUp);

        public Task<bool> IsPlatformCallerAsync(CancellationToken cancellationToken) => Task.FromResult(true);

        public Task<string?> RoleOfAsync(Guid organizationId, Guid userRef, CancellationToken cancellationToken) =>
            Task.FromResult<string?>(organizationId != Platform ? null : userRef == Owner ? "platform-owner" : "platform-admin");

        public Task<bool> ExistsAsync(Guid organizationId, CancellationToken cancellationToken) => Task.FromResult(organizationId == Tenant || organizationId == Platform);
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
        s.AddSingleton<ICorrelationContext>(world);
        s.AddSingleton<IClock>(world);
        return s.BuildServiceProvider();
    }

    private static async Task<T> SendAsync<T>(ServiceProvider services, World world, Guid caller, ICommand<T> command)
        where T : class => (await ResultAsync(services, world, caller, command)).Value;

    private static async Task<Result<T>> ResultAsync<T>(ServiceProvider services, World world, Guid caller, ICommand<T> command)
    {
        world.Caller = caller;
        await using var scope = services.CreateAsyncScope();
        scope.ServiceProvider.GetRequiredService<IOrganizationContextSetter>().Set(new Context(new OrganizationId(world.Platform), "platform", new Uri("https://platform.auth.localhost/")));
        return await scope.ServiceProvider.GetRequiredService<ICommandBus>().SendAsync(command);
    }

    private async Task<string> ScalarAsync(string sql, Guid organization)
    {
        await using var c = await pg.Migrator.OpenConnectionAsync();
        await using var cmd = new NpgsqlCommand(sql, c);
        cmd.Parameters.AddWithValue("o", organization);
        return Convert.ToString(await cmd.ExecuteScalarAsync(), System.Globalization.CultureInfo.InvariantCulture) ?? string.Empty;
    }

    private async Task EnforceAsync(Guid organization, string mode = "enforce")
    {
        await using var c = await pg.Migrator.OpenConnectionAsync();
        await using var cmd = new NpgsqlCommand(
            "INSERT INTO sessions.device_policies (organization_id, scope_type, mode, approval_mode, max_devices_per_user, reason, row_version, updated_at) VALUES (@o, 'organization', @m, 'admin', 4, 'lock', 0, now())", c);
        cmd.Parameters.AddWithValue("o", organization);
        cmd.Parameters.AddWithValue("m", mode);
        await cmd.ExecuteNonQueryAsync();
    }

    private const string Policy = "SELECT mode || ' ' || approval_mode || ' ' || max_devices_per_user || ' ' || row_version FROM sessions.device_policies WHERE organization_id = @o";

    private static string Records(string action) => $"SELECT count(*) FROM audit.audit_events WHERE scope_key = @o::text AND action = '{action}' AND outcome = 'success'";

    [Fact]
    [Trait("AS", "AS-SES-33")]
    public async Task Two_other_administrators_one_an_owner_return_a_locked_out_tenant_to_monitor()
    {
        var world = new World();
        await using var services = Services(world);
        await EnforceAsync(world.Tenant);

        var requested = await SendAsync(services, world, world.Requester, new RequestDevicePolicyResetCommand(world.Tenant, "all administrators lost their laptops", "T-1"));
        Assert.Equal(("AwaitingApproval", 0, world.UtcNow + TimeSpan.FromHours(24)), (requested.Status, requested.Approvals, requested.ExpiresAt));
        var first = await SendAsync(services, world, world.Admin, new ApproveDevicePolicyResetCommand(world.Tenant, requested.Id));
        Assert.Equal(("AwaitingApproval", 1), (first.Status, first.Approvals));
        Assert.Equal("enforce admin 4 0", await ScalarAsync(Policy, world.Tenant));

        var second = await SendAsync(services, world, world.Owner, new ApproveDevicePolicyResetCommand(world.Tenant, requested.Id));

        Assert.Equal(("Completed", 2), (second.Status, second.Approvals));
        Assert.Equal("monitor admin 4 1", await ScalarAsync(Policy, world.Tenant));
        foreach (var organization in new[] { world.Platform, world.Tenant })
        {
            Assert.Equal("1", await ScalarAsync(Records("device.policy_reset.request"), organization));
            Assert.Equal("2", await ScalarAsync(Records("device.policy_reset.approve"), organization));
        }

        // The owners are told at the request and at the change; no event carries the reason.
        const string Events = "SELECT count(*) FROM core.outbox_messages WHERE organization_id = @o AND type = ";
        Assert.Equal("2", await ScalarAsync(Events + "'device.policy_reset'", world.Tenant));
        Assert.Equal("1", await ScalarAsync(Events + "'device.policy_changed'", world.Tenant));
        Assert.Equal("0", await ScalarAsync("SELECT count(*) FROM core.outbox_messages WHERE organization_id = @o AND payload::text ILIKE '%laptops%'", world.Tenant));
    }

    [Fact]
    [Trait("AS", "AS-SES-34")]
    public async Task The_requester_the_same_approver_twice_two_non_owners_and_a_lapsed_request_change_nothing()
    {
        var world = new World();
        await using var services = Services(world);
        await EnforceAsync(world.Tenant);
        var id = (await SendAsync(services, world, world.Requester, new RequestDevicePolicyResetCommand(world.Tenant, "lockout", "T-2"))).Id;
        ApproveDevicePolicyResetCommand approve = new(world.Tenant, id);
        async Task<string> RefusedAsync(Guid caller)
        {
            var result = await ResultAsync(services, world, caller, approve);
            Assert.True(result.IsFailure);
            return result.Error.Code;
        }

        Assert.Equal("approval.same_person", await RefusedAsync(world.Requester));
        await SendAsync(services, world, world.Admin, approve);
        Assert.Equal("approval.same_person", await RefusedAsync(world.Admin));
        Assert.Equal("approval.owner_required", await RefusedAsync(world.SecondAdmin));
        world.SteppedUp = false;
        Assert.True((await ResultAsync(services, world, world.Owner, approve)).IsFailure);
        world.SteppedUp = true;
        world.UtcNow += TimeSpan.FromHours(24);
        Assert.Equal("approval.expired", await RefusedAsync(world.Owner));
        Assert.Equal("enforce admin 4 0", await ScalarAsync(Policy, world.Tenant));

        // A lapsed request does not block a new one.
        Assert.True((await ResultAsync(services, world, world.Requester, new RequestDevicePolicyResetCommand(world.Tenant, "lockout", "T-2"))).IsSuccess);
    }

    [Fact]
    [Trait("AS", "AS-SES-35")]
    public async Task Only_an_enforcing_tenant_can_be_asked_for_and_only_once_at_a_time()
    {
        var world = new World();
        await using var services = Services(world);
        async Task<string> RefusedAsync(Guid target, string? reason = "lockout", string? ticket = "T-3")
        {
            var result = await ResultAsync(services, world, world.Requester, new RequestDevicePolicyResetCommand(target, reason, ticket));
            Assert.True(result.IsFailure);
            return result.Error.Code;
        }

        Assert.Equal("device.reset_not_needed", await RefusedAsync(world.Tenant));
        await EnforceAsync(world.Tenant);
        Assert.Equal("device.reset_invalid", await RefusedAsync(world.Tenant, reason: " "));
        Assert.Equal("device.reset_invalid", await RefusedAsync(world.Tenant, ticket: null));
        Assert.Equal("organization.platform_protected", await RefusedAsync(world.Platform));
        Assert.Equal("organization.not_found", await RefusedAsync(Guid.CreateVersion7()));
        await SendAsync(services, world, world.Requester, new RequestDevicePolicyResetCommand(world.Tenant, "lockout", "T-3"));
        Assert.Equal("device.reset_open", await RefusedAsync(world.Tenant));
    }
}
