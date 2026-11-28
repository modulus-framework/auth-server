using Microsoft.Extensions.DependencyInjection;
using Npgsql;
using Synvro.BuildingBlocks.Application;
using Synvro.BuildingBlocks.Application.Commands;
using Synvro.BuildingBlocks.Application.Events;
using Synvro.BuildingBlocks.Domain;
using Synvro.BuildingBlocks.Infrastructure.Persistence;
using Synvro.BuildingBlocks.Organizations;
using Synvro.Modules.Authorization.Application.Roles;
using Synvro.Modules.Authorization.Infrastructure;
using Synvro.Modules.OrganizationTenancy.Infrastructure;
using Synvro.Modules.UsersCredentials.Application;
using Synvro.Modules.UsersCredentials.Infrastructure;

namespace Synvro.Isolation.Tests;

/// <summary>Owner decision 2026-11-25 (gap G-17) on real PostgreSQL: the last owner who can sign in stays, whichever way someone tries to remove them, also when two attempts race.</summary>
[Collection("postgres")]
[Trait("Category", "Isolation")]
public sealed class OwnerProtectionTests(PostgresFixture pg)
{
    private sealed class Allow : IPermissionAuthorizer, IStepUpVerifier
    {
        public Task<bool> IsAllowedAsync(string permission, CancellationToken ct) => Task.FromResult(true);

        public Task<bool> IsSatisfiedAsync(CancellationToken ct) => Task.FromResult(true);
    }

    private sealed class Actor : ICurrentActor
    {
        EventActor ICurrentActor.Actor { get; } = new("user", Guid.CreateVersion7());
    }

    private sealed class Correlation : ICorrelationContext
    {
        public string Id => "it-owners";
    }

    private sealed class Clock : IClock
    {
        public DateTimeOffset UtcNow => DateTimeOffset.UtcNow;
    }

    private sealed record Ctx(OrganizationId OrganizationId, string Slug, Uri Issuer) : IOrganizationContext;

    private ServiceProvider Services()
    {
        var s = new ServiceCollection();
        s.AddLogging();
        s.AddSynvroCommands();
        s.AddSynvroPersistence(pg.AppConnectionString);
        s.AddOrganizationTenancy();
        s.AddAuthorizationModule();
        s.AddUsersModule(new Synvro.Modules.UsersCredentials.Infrastructure.BreachedPasswordOptions(null));
        var allow = new Allow();
        s.AddSingleton<IPermissionAuthorizer>(allow);
        s.AddSingleton<IStepUpVerifier>(allow);
        s.AddSingleton<ICurrentActor, Actor>();
        s.AddSingleton<ICorrelationContext, Correlation>();
        s.AddSingleton<IClock, Clock>();
        s.AddSingleton<IIdempotencyStore, InMemoryIdempotencyStore>();
        return s.BuildServiceProvider();
    }

    private async Task ExecAsync(string sql, params (string Name, object Value)[] parameters)
    {
        await using var connection = await pg.Migrator.OpenConnectionAsync();
        await using var cmd = new NpgsqlCommand(sql, connection);
        foreach (var (name, value) in parameters)
        {
            cmd.Parameters.AddWithValue(name, value);
        }

        await cmd.ExecuteNonQueryAsync();
    }

    private async Task<Guid> OwnerAsync(Guid organization, string name)
    {
        var user = Guid.CreateVersion7();
        await ExecAsync("INSERT INTO users.users (id, organization_id, username, status) VALUES (@id, @org, @name, 'Active')", ("id", user), ("org", organization), ("name", name));
        await ExecAsync("INSERT INTO authz.role_assignments (id, organization_id, subject_type, subject_id, role_ref, assigned_by) VALUES (gen_random_uuid(), @org, 'user', @id, 'organization-owner', @id)", ("org", organization), ("id", user));
        return user;
    }

    private static async Task<Result<T>> SendAsync<T>(ServiceProvider sp, Guid organization, ICommand<T> command)
    {
        await using var scope = sp.CreateAsyncScope();
        scope.ServiceProvider.GetRequiredService<IOrganizationContextSetter>().Set(new Ctx(new OrganizationId(organization), "o", new Uri("https://o.auth.localhost/")));
        return await scope.ServiceProvider.GetRequiredService<ICommandBus>().SendAsync(command);
    }

    [Fact]
    [Trait("FR", "FR-USR-001")]
    [Trait("AS", "AS-USR-19")]
    public async Task Once_one_of_two_owners_is_suspended_the_other_can_be_neither_disabled_nor_stripped_of_the_role()
    {
        await using var sp = Services();
        var organization = Guid.CreateVersion7();
        var first = await OwnerAsync(organization, "first");
        var second = await OwnerAsync(organization, "second");

        Assert.True((await SendAsync(sp, organization, new SuspendUserCommand(second, "test"))).IsSuccess);

        Assert.Equal("owner.last_owner", (await SendAsync(sp, organization, new SuspendUserCommand(first, "test"))).Error?.Code);
        Assert.Equal("owner.last_owner", (await SendAsync(sp, organization, new ArchiveUserCommand(first, "test"))).Error?.Code);
        Assert.Equal("owner.last_owner", (await SendAsync(sp, organization, new UnassignRoleCommand(first, "organization-owner"))).Error?.Code);
        // The suspended owner's role can go: the first one still signs in.
        Assert.True((await SendAsync(sp, organization, new UnassignRoleCommand(second, "organization-owner"))).IsSuccess);
    }

    [Fact]
    [Trait("FR", "FR-USR-001")]
    [Trait("AS", "AS-USR-19")]
    public async Task Two_owners_suspended_at_the_same_moment_leave_one_of_them_active()
    {
        await using var sp = Services();
        for (var round = 0; round < 5; round++)
        {
            var organization = Guid.CreateVersion7();
            var owners = new[] { await OwnerAsync(organization, "a"), await OwnerAsync(organization, "b") };

            var results = await Task.WhenAll(owners.Select(o => SendAsync(sp, organization, new SuspendUserCommand(o, "race"))));

            Assert.Single(results, r => r.IsSuccess);
            Assert.Equal("owner.last_owner", results.Single(r => r.IsFailure).Error.Code);
        }
    }
}
