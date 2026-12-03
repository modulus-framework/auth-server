using Synvro.Modules.Applications.Infrastructure;
using Microsoft.Extensions.DependencyInjection;
using Npgsql;
using Synvro.BuildingBlocks.Application;
using Synvro.BuildingBlocks.Application.Commands;
using Synvro.BuildingBlocks.Application.Events;
using Synvro.BuildingBlocks.Domain;
using Synvro.BuildingBlocks.Infrastructure.Persistence;
using Synvro.Modules.Authorization.Infrastructure;
using Synvro.Modules.OrganizationTenancy.Infrastructure;
using Synvro.Modules.PlatformBootstrap.Application;
using Synvro.Modules.PlatformBootstrap.Application.Admins;
using Synvro.Modules.PlatformBootstrap.Application.Setup;
using Synvro.Modules.PlatformBootstrap.Contracts;
using Synvro.Modules.PlatformBootstrap.Infrastructure;

namespace Synvro.Isolation.Tests;

/// <summary>Module 002 on a real database: setup (FR-PLT-001/002), exactly-once completion under concurrency, last-owner rule with row locks (FR-PLT-003), platform caller (FR-PLT-004).</summary>
[Collection("postgres")]
public partial class PlatformBootstrapIntegrationTests(PostgresFixture pg)
{
    private const string Password = "correct-horse-battery";

    private sealed class Identity : IPlatformIdentityPort
    {
        public int Owners { get; private set; }

        public Task<Result<Guid>> CreateOwnerAsync(Guid platformOrganizationId, string email, string displayName, string password, IReadOnlyList<string> organizationNames, CancellationToken ct)
        {
            Owners++;
            return Task.FromResult(Result.Success(Guid.CreateVersion7()));
        }

        public Task<IReadOnlyDictionary<Guid, string>> EmailsAsync(IReadOnlyList<Guid> userRefs, CancellationToken ct) =>
            Task.FromResult<IReadOnlyDictionary<Guid, string>>(userRefs.ToDictionary(u => u, u => $"{u:N}@example.com"));

        public Task<Result<Guid>> InviteAsync(Guid platformOrganizationId, string email, CancellationToken ct) => Task.FromResult(Result.Success(Guid.CreateVersion7()));
    }

    private sealed class Allow : IPermissionAuthorizer, IStepUpVerifier
    {
        public Task<bool> IsAllowedAsync(string permission, CancellationToken ct) => Task.FromResult(true);

        public Task<bool> IsSatisfiedAsync(CancellationToken ct) => Task.FromResult(true);
    }

    private sealed class Anonymous : ICurrentActor
    {
        public EventActor Actor { get; } = new("anonymous", null);
    }

    private sealed class Correlation : ICorrelationContext
    {
        public string Id => "it-platform";
    }

    private sealed class SystemClock2 : IClock
    {
        public DateTimeOffset UtcNow => DateTimeOffset.UtcNow;
    }

    /// <summary>Fails after the real grant has run, to show that nothing of the setup survives.</summary>
    private sealed class FailingAfterGrant(IPlatformOwnerRolePort inner) : IPlatformOwnerRolePort
    {
        public async Task GrantAsync(Guid platformOrganizationId, Guid userRef, CancellationToken cancellationToken)
        {
            await inner.GrantAsync(platformOrganizationId, userRef, cancellationToken);
            throw new InvalidOperationException("injected failure after the grant");
        }
    }

    private ServiceProvider Services(Identity identity, bool failAfterGrant = false, Action<IServiceCollection>? more = null)
    {
        var s = new ServiceCollection();
        s.AddLogging();
        s.AddSynvroCommands();
        s.AddSynvroPersistence(pg.AppConnectionString);
        s.AddOrganizationTenancy();
        s.AddAuthorizationModule();
        s.AddSingleton<Synvro.Modules.UsersCredentials.Contracts.IActiveUserDirectory, EveryoneActive>();
        s.AddPlatformBootstrap(new PlatformOptions("platform.auth.localhost", AdminSignInRedirectUris: ["http://127.0.0.1:8765/callback"]));
        s.AddApplicationsModule(new ClientSecretPepperOptions(Convert.ToBase64String(new byte[32])));
        if (failAfterGrant)
        {
            var real = s.Last(d => d.ServiceType == typeof(IPlatformOwnerRolePort));
            s.Remove(real);
            s.AddScoped<IPlatformOwnerRolePort>(sp => new FailingAfterGrant((IPlatformOwnerRolePort)ActivatorUtilities.CreateInstance(sp, real.ImplementationType!)));
        }

        s.AddSingleton<IPlatformIdentityPort>(identity);
        var allow = new Allow();
        s.AddSingleton<IPermissionAuthorizer>(allow);
        s.AddSingleton<IStepUpVerifier>(allow);
        s.AddSingleton<ICurrentActor, Anonymous>();
        s.AddSingleton<ICorrelationContext, Correlation>();
        s.AddSingleton<IClock, SystemClock2>();
        s.AddSingleton<IIdempotencyStore, InMemoryIdempotencyStore>();
        more?.Invoke(s);
        return s.BuildServiceProvider();
    }

    private async Task ResetAsync()
    {
        await using var c = await pg.Migrator.OpenConnectionAsync();
        foreach (var sql in new[]
        {
            "DELETE FROM platform.platform_admins",
            "UPDATE platform.setup_state SET setup_completed_at = NULL, token_hash = NULL, token_expires_at = NULL, platform_organization_id = NULL",
            "DELETE FROM organizations.provisioning_runs WHERE organization_id IN (SELECT id FROM organizations.organizations WHERE slug = 'platform')",
            "DELETE FROM organizations.organization_domains WHERE organization_id IN (SELECT id FROM organizations.organizations WHERE slug = 'platform')",
            "DELETE FROM organizations.organizations WHERE slug = 'platform'",
        })
        {
            await using var cmd = new NpgsqlCommand(sql, c);
            await cmd.ExecuteNonQueryAsync();
        }
    }

    private async Task<string> ScalarAsync(string sql)
    {
        await using var c = await pg.Migrator.OpenConnectionAsync();
        await using var cmd = new NpgsqlCommand(sql, c);
        return Convert.ToString(await cmd.ExecuteScalarAsync(), System.Globalization.CultureInfo.InvariantCulture)!;
    }

    private static async Task<Result<T>> SendAsync<T>(ServiceProvider sp, ICommand<T> command)
    {
        await using var scope = sp.CreateAsyncScope();
        return await scope.ServiceProvider.GetRequiredService<ICommandBus>().SendAsync(command);
    }

    private static async Task<string?> IssueAsync(ServiceProvider sp)
    {
        await using var scope = sp.CreateAsyncScope();
        return await scope.ServiceProvider.GetRequiredService<SetupTokenIssuer>().IssueIfSetupOpenAsync(default);
    }

    [Fact]
    [Trait("FR", "FR-PLT-001")]
    [Trait("FR", "FR-PLT-002")]
    [Trait("AS", "AS-PLT-01")]
    [Trait("AS", "AS-PLT-02")]
    public async Task Setup_stores_only_the_token_hash_creates_the_platform_organization_and_owner_once_and_then_closes()
    {
        await ResetAsync();
        var identity = new Identity();
        await using var sp = Services(identity);

        var token = await IssueAsync(sp);

        Assert.NotNull(token);
        Assert.DoesNotContain(token, await ScalarAsync("SELECT encode(token_hash, 'base64') FROM platform.setup_state"), StringComparison.Ordinal);
        Assert.Equal("32", await ScalarAsync("SELECT length(token_hash) FROM platform.setup_state"));

        var result = await SendAsync(sp, new CompleteSetupCommand(token, "owner@example.com", "Owner", Password));

        Assert.True(result.IsSuccess, result.IsFailure ? result.Error.Code : null);
        var orgId = result.Value.PlatformOrganizationId;
        Assert.Equal("platform", await ScalarAsync($"SELECT slug FROM organizations.organizations WHERE id = '{orgId}'"));
        Assert.Equal("Provisioning", await ScalarAsync($"SELECT status FROM organizations.organizations WHERE id = '{orgId}'")); // becomes Active when modules 006/007/013 report their steps
        Assert.Equal("1", await ScalarAsync("SELECT count(*) FROM platform.platform_admins WHERE role = 'platform-owner' AND status = 'Active'"));
        Assert.Equal(orgId.ToString(), await ScalarAsync("SELECT platform_organization_id FROM platform.setup_state"));
        Assert.Equal("", await ScalarAsync("SELECT coalesce(encode(token_hash, 'hex'), '') FROM platform.setup_state"));
        Assert.Equal("1", await ScalarAsync($"SELECT count(*) FROM core.outbox_messages WHERE organization_id = '{orgId}' AND type = 'platform.setup_completed'"));

        var again = await SendAsync(sp, new CompleteSetupCommand(token, "evil@example.com", "Evil", Password));
        Assert.Equal("setup.completed", again.Error.Code);
        Assert.Null(await IssueAsync(sp));
        Assert.Equal(1, identity.Owners);
    }

    [Fact]
    [Trait("FR", "FR-PLT-001")]
    public async Task Two_simultaneous_setup_requests_with_the_same_token_create_exactly_one_owner()
    {
        await ResetAsync();
        var identity = new Identity();
        await using var sp = Services(identity);
        var token = await IssueAsync(sp);

        var results = await Task.WhenAll(Enumerable.Range(0, 4).Select(i => SendAsync(sp, new CompleteSetupCommand(token, $"o{i}@example.com", "Owner", Password))));

        Assert.Equal(1, results.Count(r => r.IsSuccess));
        Assert.All(results.Where(r => r.IsFailure), r => Assert.Equal("setup.completed", r.Error.Code));
        Assert.Equal("1", await ScalarAsync("SELECT count(*) FROM platform.platform_admins"));
        Assert.Equal("1", await ScalarAsync("SELECT count(*) FROM organizations.organizations WHERE slug = 'platform'"));
    }

    [Fact]
    [Trait("FR", "FR-PLT-001")]
    [Trait("AS", "AS-PLT-03")]
    public async Task An_expired_token_is_refused_on_the_real_database()
    {
        await ResetAsync();
        await using var sp = Services(new Identity());
        var token = await IssueAsync(sp);
        await using (var c = await pg.Migrator.OpenConnectionAsync())
        {
            await using var cmd = new NpgsqlCommand("UPDATE platform.setup_state SET token_expires_at = now() - interval '1 second'", c);
            await cmd.ExecuteNonQueryAsync();
        }

        var result = await SendAsync(sp, new CompleteSetupCommand(token, "owner@example.com", "Owner", Password));

        Assert.Equal("setup.token_expired", result.Error.Code);
        Assert.Equal("0", await ScalarAsync("SELECT count(*) FROM organizations.organizations WHERE slug = 'platform'"));
    }

    [Fact]
    [Trait("FR", "FR-PLT-003")]
    [Trait("AS", "AS-PLT-05")]
    public async Task Concurrent_demotions_of_the_last_two_owners_cannot_both_succeed()
    {
        await ResetAsync();
        await using var sp = Services(new Identity());
        var token = await IssueAsync(sp);
        Assert.True((await SendAsync(sp, new CompleteSetupCommand(token, "owner@example.com", "Owner", Password))).IsSuccess);
        var invited = (await SendAsync(sp, new InvitePlatformAdminCommand("second@example.com", "platform-owner", null))).Value;
        await using (var c = await pg.Migrator.OpenConnectionAsync())
        {
            await using var cmd = new NpgsqlCommand("UPDATE platform.platform_admins SET status = 'Active', invitation_email = NULL", c);
            await cmd.ExecuteNonQueryAsync();
        }

        var ids = new List<(Guid Id, int Version)>();
        await using (var c = await pg.Migrator.OpenConnectionAsync())
        {
            await using var cmd = new NpgsqlCommand("SELECT id, row_version FROM platform.platform_admins", c);
            await using var r = await cmd.ExecuteReaderAsync();
            while (await r.ReadAsync())
            {
                ids.Add((r.GetGuid(0), r.GetInt32(1)));
            }
        }

        Assert.Equal(2, ids.Count);
        var results = await Task.WhenAll(ids.Select(x => SendAsync(sp, new UpdatePlatformAdminCommand(x.Id, "platform-admin", null, x.Version))));

        Assert.Equal(1, results.Count(r => r.IsSuccess));
        Assert.Equal("owner.last_owner", results.Single(r => r.IsFailure).Error.Code);
        Assert.Equal("1", await ScalarAsync("SELECT count(*) FROM platform.platform_admins WHERE role = 'platform-owner' AND status = 'Active'"));
        Assert.NotEqual(Guid.Empty, invited.Id);
    }

    [Fact]
    [Trait("FR", "FR-PLT-004")]
    [Trait("AS", "AS-PLT-07")]
    public async Task The_platform_caller_check_reads_the_real_directory()
    {
        await ResetAsync();
        var identity = new Identity();
        await using var sp = Services(identity);
        var token = await IssueAsync(sp);
        var setup = await SendAsync(sp, new CompleteSetupCommand(token, "owner@example.com", "Owner", Password));
        var directory = sp.GetRequiredService<IPlatformDirectory>();
        var ownerRef = Guid.Parse(await ScalarAsync("SELECT user_ref FROM platform.platform_admins"));

        Assert.Equal(setup.Value.PlatformOrganizationId, await directory.PlatformOrganizationIdAsync(default));
        Assert.True(await directory.IsActiveAdminAsync(ownerRef, default));
        Assert.False(await directory.IsActiveAdminAsync(Guid.NewGuid(), default));
    }

    private Task<string> OwnerAssignmentsAsync(Guid organization) => ScalarAsync(
        $"SELECT coalesce(string_agg(subject_type || ':' || subject_id || ':' || role_ref, ','), '') FROM authz.role_assignments WHERE organization_id = '{organization}'");

    [Fact]
    [Trait("FR", "FR-PLT-001")]
    [Trait("AS", "AS-PLT-15")]
    public async Task Setup_gives_the_first_person_both_roles_with_an_audit_record()
    {
        await ResetAsync();
        await using var sp = Services(new Identity());
        var token = await IssueAsync(sp);

        var result = await SendAsync(sp, new CompleteSetupCommand(token, "owner@example.com", "Owner", Password));

        Assert.True(result.IsSuccess, result.IsFailure ? result.Error.Code : null);
        var organization = result.Value.PlatformOrganizationId;
        var owner = await ScalarAsync("SELECT user_ref FROM platform.platform_admins WHERE role = 'platform-owner'");
        Assert.Equal($"user:{owner}:organization-owner", await OwnerAssignmentsAsync(organization));
        Assert.Equal("1", await ScalarAsync($"SELECT count(*) FROM core.outbox_messages WHERE organization_id = '{organization}' AND type = 'audit.recorded' AND payload->>'action' = 'platform.setup.owner_roles' AND payload->'target'->>'Id' = '{owner}' AND payload->'roles' = '[\"platform-owner\", \"organization-owner\"]'::jsonb"));
    }

    [Fact]
    [Trait("FR", "FR-PLT-001")]
    [Trait("AS", "AS-PLT-15")]
    public async Task A_failed_owner_grant_leaves_nothing_behind_and_does_not_burn_the_token()
    {
        await ResetAsync();
        await using var failing = Services(new Identity(), failAfterGrant: true);
        var token = await IssueAsync(failing);
        var assignmentsBefore = await ScalarAsync("SELECT count(*) FROM authz.role_assignments");

        await Assert.ThrowsAsync<InvalidOperationException>(() => SendAsync(failing, new CompleteSetupCommand(token, "owner@example.com", "Owner", Password)));

        Assert.Equal(assignmentsBefore, await ScalarAsync("SELECT count(*) FROM authz.role_assignments"));
        Assert.Equal("0", await ScalarAsync("SELECT count(*) FROM platform.platform_admins"));
        Assert.Equal("0", await ScalarAsync("SELECT count(*) FROM organizations.organizations WHERE slug = 'platform'"));
        await using var working = Services(new Identity());
        Assert.True((await SendAsync(working, new CompleteSetupCommand(token, "owner@example.com", "Owner", Password))).IsSuccess);
    }

    [Fact]
    [Trait("FR", "FR-PLT-001")]
    [Trait("AS", "AS-PLT-15")]
    public async Task The_one_time_grant_is_idempotent_and_refused_once_somebody_else_owns_the_organization()
    {
        await ResetAsync();
        await using var sp = Services(new Identity());
        var token = await IssueAsync(sp);
        var organization = (await SendAsync(sp, new CompleteSetupCommand(token, "owner@example.com", "Owner", Password))).Value.PlatformOrganizationId;
        var owner = Guid.Parse(await ScalarAsync("SELECT user_ref FROM platform.platform_admins"));

        async Task GrantAsync(Guid user)
        {
            await using var scope = sp.CreateAsyncScope();
            var unit = scope.ServiceProvider.GetRequiredService<IUnitOfWork>();
            await unit.BeginAsync(default);
            try
            {
                await scope.ServiceProvider.GetRequiredService<IPlatformOwnerRolePort>().GrantAsync(organization, user, default);
                await unit.CommitAsync(default);
            }
            catch
            {
                await unit.RollbackAsync(default);
                throw;
            }
        }

        await GrantAsync(owner); // again: no second row, no second audit record
        await Assert.ThrowsAsync<InvalidOperationException>(() => GrantAsync(Guid.CreateVersion7()));

        Assert.Equal($"user:{owner}:organization-owner", await OwnerAssignmentsAsync(organization));
        Assert.Equal("1", await ScalarAsync($"SELECT count(*) FROM core.outbox_messages WHERE organization_id = '{organization}' AND payload->>'action' = 'platform.setup.owner_roles'"));
    }

    // T004: the application role has no privilege on any platform table; only PlatformScope reaches them.
    [Fact]
    [Trait("FR", "FR-PLT-001")]
    [Trait("Category", "Isolation")]
    public async Task The_application_role_cannot_read_or_write_platform_tables()
    {
        await using var c = await pg.App.OpenConnectionAsync();
        foreach (var sql in new[] { "SELECT count(*) FROM platform.platform_admins", "SELECT count(*) FROM platform.setup_state", "UPDATE platform.setup_state SET setup_completed_at = now()" })
        {
            await using var cmd = new NpgsqlCommand(sql, c);
            var ex = await Assert.ThrowsAsync<PostgresException>(() => cmd.ExecuteNonQueryAsync());
            Assert.Equal("42501", ex.SqlState);
        }
    }
}
