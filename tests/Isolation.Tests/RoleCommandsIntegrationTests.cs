using Microsoft.Extensions.DependencyInjection;
using Npgsql;
using Synvro.BuildingBlocks.Application;
using Synvro.BuildingBlocks.Application.Commands;
using Synvro.BuildingBlocks.Application.Events;
using Synvro.BuildingBlocks.Domain;
using Synvro.BuildingBlocks.Infrastructure.Persistence;
using Synvro.BuildingBlocks.Organizations;
using Synvro.Modules.Authorization.Application.Roles;
using Synvro.Modules.Authorization.Contracts;
using Synvro.Modules.Authorization.Infrastructure;

namespace Synvro.Isolation.Tests;

/// <summary>Role commands through the real pipeline and PostgreSQL: RBAC authorizer, grant ceiling, RLS, event and audit in the same transaction (FR-AZ-001, FR-AZ-002, AS-AZ-04).</summary>
[Collection("postgres")]
public class RoleCommandsIntegrationTests(PostgresFixture pg)
{
    private sealed class StepUpOk : IStepUpVerifier
    {
        public Task<bool> IsSatisfiedAsync(CancellationToken cancellationToken) => Task.FromResult(true);
    }

    private sealed class FixedActor(Guid id) : ICurrentActor
    {
        public EventActor Actor { get; } = new("user", id);
    }

    private sealed class Correlation : ICorrelationContext
    {
        public string Id => "it-roles";
    }

    private sealed class Clock : IClock
    {
        public DateTimeOffset UtcNow => DateTimeOffset.UtcNow;
    }

    private sealed record Ctx(OrganizationId OrganizationId, string Slug, Uri Issuer) : IOrganizationContext;

    private ServiceProvider Services(Guid actor)
    {
        var s = new ServiceCollection();
        s.AddLogging();
        s.AddSynvroCommands();
        s.AddSynvroPersistence(pg.AppConnectionString);
        s.AddAuthorizationModule();
        s.AddSingleton<Synvro.Modules.UsersCredentials.Contracts.IActiveUserDirectory, EveryoneActive>();
        s.AddSingleton<IStepUpVerifier, StepUpOk>();
        s.AddSingleton<ICurrentActor>(new FixedActor(actor));
        s.AddSingleton<ICorrelationContext, Correlation>();
        s.AddSingleton<IClock, Clock>();
        s.AddSingleton<IIdempotencyStore, InMemoryIdempotencyStore>();
        return s.BuildServiceProvider();
    }

    private static async Task<Result<T>> InAsync<T>(ServiceProvider sp, Guid org, ICommand<T> command)
    {
        await using var scope = sp.CreateAsyncScope();
        scope.ServiceProvider.GetRequiredService<IOrganizationContextSetter>().Set(new Ctx(new OrganizationId(org), "acme", new Uri("https://acme.auth.localhost/")));
        return await scope.ServiceProvider.GetRequiredService<ICommandBus>().SendAsync(command);
    }

    private async Task<long> CountAsync(string sql, params (string, object)[] ps)
    {
        await using var c = await pg.Migrator.OpenConnectionAsync();
        await using var cmd = new NpgsqlCommand(sql, c);
        foreach (var (n, v) in ps)
        {
            cmd.Parameters.AddWithValue(n, v);
        }

        return (long)(await cmd.ExecuteScalarAsync())!;
    }

    private async Task SeedAsync(Guid org, Guid user, string role)
    {
        await using var c = await pg.Migrator.OpenConnectionAsync();
        await using var cmd = new NpgsqlCommand("INSERT INTO authz.role_assignments (id, organization_id, subject_type, subject_id, role_ref, assigned_by) VALUES (@id, @org, 'user', @u, @r, @u)", c);
        cmd.Parameters.AddWithValue("id", Guid.CreateVersion7());
        cmd.Parameters.AddWithValue("org", org);
        cmd.Parameters.AddWithValue("u", user);
        cmd.Parameters.AddWithValue("r", role);
        await cmd.ExecuteNonQueryAsync();
    }

    [Fact]
    [Trait("FR", "FR-AZ-001")]
    [Trait("Category", "Isolation")]
    public async Task An_owner_creates_a_role_and_assigns_it_with_event_and_audit()
    {
        Guid org = Guid.CreateVersion7(), owner = Guid.CreateVersion7(), target = Guid.CreateVersion7();
        await SeedAsync(org, owner, "organization-owner");
        await using var sp = Services(owner);

        var role = await InAsync(sp, org, new CreateCustomRoleCommand("Support", null, ["user.read"], null));
        Assert.True(role.IsSuccess, role.IsFailure ? role.Error.Code : null);
        var assigned = await InAsync(sp, org, new AssignRoleCommand(target, role.Value.Id, null));
        Assert.True(assigned.IsSuccess, assigned.IsFailure ? assigned.Error.Code : null);

        Assert.Equal(1, await CountAsync("SELECT count(*) FROM authz.role_assignments WHERE organization_id = @o AND subject_id = @u AND role_ref = @r", ("o", org), ("u", target), ("r", role.Value.Id)));
        Assert.Equal(1, await CountAsync("SELECT count(*) FROM core.outbox_messages WHERE organization_id = @o AND type = 'role.assigned'", ("o", org)));
        Assert.Equal(2, await CountAsync("SELECT count(*) FROM core.outbox_messages WHERE organization_id = @o AND type = 'audit.recorded'", ("o", org)));

        var unassigned = await InAsync(sp, org, new UnassignRoleCommand(target, role.Value.Id));
        Assert.True(unassigned.IsSuccess);
        Assert.Equal(0, await CountAsync("SELECT count(*) FROM authz.role_assignments WHERE organization_id = @o AND subject_id = @u", ("o", org), ("u", target)));
    }

    [Fact]
    [Trait("FR", "FR-APP-005")]
    [Trait("AS", "AS-APP-38")]
    [Trait("Category", "Isolation")]
    public async Task A_restricted_scope_is_judged_from_the_registered_permissions_a_person_holds()
    {
        Guid org = Guid.CreateVersion7(), other = Guid.CreateVersion7(), owner = Guid.CreateVersion7(), person = Guid.CreateVersion7();
        await SeedAsync(org, owner, "organization-owner");
        await using var sp = Services(owner);
        var check = sp.GetRequiredService<Synvro.Modules.Authorization.Contracts.IScopePermissionCheck>();

        var registered = await InAsync(sp, org, new Synvro.Modules.Authorization.Application.ApplicationPermissions.CreateApplicationPermissionCommand("orders.view", null, null, null));
        Assert.True(registered.IsSuccess, registered.IsFailure ? registered.Error.Code : null);
        Assert.Equal(["orders.edit"], await check.UnregisteredAsync(org, ["orders.view", "orders.edit"], default));
        Assert.Empty(await check.HeldAsync(org, person, default));

        var role = await InAsync(sp, org, new CreateCustomRoleCommand("Orders", null, ["orders.view"], null));
        await InAsync(sp, org, new AssignRoleCommand(person, role.Value.Id, null));
        Assert.Equal(["orders.view"], await check.HeldAsync(org, person, default));

        // Another organization's registrations and roles answer nothing.
        Assert.Empty(await check.HeldAsync(other, person, default));
        Assert.Equal(["orders.view"], await check.UnregisteredAsync(other, ["orders.view"], default));
    }

    // AS-AZ-04 on a real database: the denied command leaves no row and no event.
    [Fact]
    [Trait("FR", "FR-AZ-002")]
    [Trait("AS", "AS-AZ-04")]
    [Trait("Category", "Isolation")]
    public async Task A_security_admin_cannot_assign_organization_owner()
    {
        Guid org = Guid.CreateVersion7(), admin = Guid.CreateVersion7(), target = Guid.CreateVersion7();
        await SeedAsync(org, admin, "security-admin");
        await using var sp = Services(admin);

        var result = await InAsync(sp, org, new AssignRoleCommand(target, "organization-owner", null));

        Assert.Equal("authz.grant_ceiling", result.Error.Code);
        Assert.Equal(0, await CountAsync("SELECT count(*) FROM authz.role_assignments WHERE subject_id = @u", ("u", target)));
        Assert.Equal(0, await CountAsync("SELECT count(*) FROM core.outbox_messages WHERE organization_id = @o AND type = 'role.assigned'", ("o", org)));
    }

    // Deny by default: a user with no assignment in this organization cannot manage roles, even if assigned in another organization.
    [Fact]
    [Trait("FR", "FR-AZ-002")]
    [Trait("Category", "Isolation")]
    public async Task Roles_held_in_another_organization_grant_nothing_here()
    {
        Guid orgA = Guid.CreateVersion7(), orgB = Guid.CreateVersion7(), user = Guid.CreateVersion7();
        await SeedAsync(orgB, user, "organization-owner");
        await using var sp = Services(user);

        var result = await InAsync(sp, orgA, new AssignRoleCommand(Guid.CreateVersion7(), "auditor", null));

        Assert.Equal(ErrorKind.Forbidden, result.Error.Kind);
    }

    [Fact]
    [Trait("FR", "FR-AZ-001")]
    [Trait("Category", "Isolation")]
    public async Task The_last_owner_cannot_be_removed_and_a_second_owner_makes_it_possible()
    {
        Guid org = Guid.CreateVersion7(), first = Guid.CreateVersion7(), second = Guid.CreateVersion7();
        await SeedAsync(org, first, "organization-owner");
        await using var sp = Services(first);

        var blocked = await InAsync(sp, org, new UnassignRoleCommand(first, "organization-owner"));
        Assert.Equal("owner.last_owner", blocked.Error.Code);

        Assert.True((await InAsync(sp, org, new AssignRoleCommand(second, "organization-owner", null))).IsSuccess);
        Assert.True((await InAsync(sp, org, new UnassignRoleCommand(first, "organization-owner"))).IsSuccess);
    }

    [Fact]
    [Trait("FR", "FR-AZ-001")]
    [Trait("FR", "FR-PLT-003")]
    [Trait("Category", "Isolation")]
    public async Task A_service_client_does_not_count_as_the_remaining_owner()
    {
        Guid org = Guid.CreateVersion7(), person = Guid.CreateVersion7(), client = Guid.CreateVersion7();
        await SeedAsync(org, person, "organization-owner");
        await using var sp = Services(person);
        Assert.True((await InAsync(sp, org, new AssignRoleCommand(client, "organization-owner", null, "client"))).IsSuccess);

        Assert.Equal("owner.last_owner", (await InAsync(sp, org, new UnassignRoleCommand(person, "organization-owner"))).Error.Code);
        Assert.Equal("owner.last_owner", (await InAsync(sp, org, new ReplaceRoleAssignmentsCommand("user", person, ["auditor"], Synvro.BuildingBlocks.Application.ContentVersion.Of(["organization-owner"])))).Error.Code);

        // Taking ownership away from the service client never depends on how many people own the organization.
        Assert.True((await InAsync(sp, org, new UnassignRoleCommand(client, "organization-owner", "client"))).IsSuccess);
        Assert.Equal(1, await CountAsync("SELECT count(*) FROM authz.role_assignments WHERE organization_id = @o AND role_ref = 'organization-owner' AND subject_type = 'user'", ("o", org)));
    }

    [Fact]
    [Trait("FR", "FR-AZ-001")]
    [Trait("Category", "Isolation")]
    public async Task Role_names_are_unique_per_organization_but_not_across()
    {
        Guid orgA = Guid.CreateVersion7(), orgB = Guid.CreateVersion7(), owner = Guid.CreateVersion7();
        await SeedAsync(orgA, owner, "organization-owner");
        await SeedAsync(orgB, owner, "organization-owner");
        await using var sp = Services(owner);

        Assert.True((await InAsync(sp, orgA, new CreateCustomRoleCommand("Support", null, [], null))).IsSuccess);
        Assert.Equal("role.name_taken", (await InAsync(sp, orgA, new CreateCustomRoleCommand("support", null, [], null))).Error.Code);
        Assert.True((await InAsync(sp, orgB, new CreateCustomRoleCommand("Support", null, [], null))).IsSuccess);
    }
}
