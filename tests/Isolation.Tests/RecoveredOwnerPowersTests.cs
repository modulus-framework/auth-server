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

/// <summary>
/// FR-RLM-009, plan check R007 (owner answer Q3: acceptance changes nothing about earlier owners): what a recovered organization's new owner can do about an earlier one, with
/// nothing but the <c>organization-owner</c> role, through the real role-based authorizer and command pipeline on PostgreSQL. Step-up is assumed given.
/// </summary>
[Collection("postgres")]
[Trait("FR", "FR-RLM-009")]
[Trait("AS", "AS-RLM-26")]
public sealed class RecoveredOwnerPowersTests(PostgresFixture pg)
{
    private sealed class SteppedUp : IStepUpVerifier
    {
        public Task<bool> IsSatisfiedAsync(CancellationToken ct) => Task.FromResult(true);
    }

    private sealed class Caller : ICurrentActor
    {
        public EventActor Actor { get; set; } = new("anonymous", null);
    }

    private sealed class Correlation : ICorrelationContext
    {
        public string Id => "it-recovered-owner";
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
        s.AddUsersModule(new BreachedPasswordOptions(null));
        s.AddSingleton<IStepUpVerifier, SteppedUp>();
        s.AddScoped<Caller>();
        s.AddScoped<ICurrentActor>(sp => sp.GetRequiredService<Caller>());
        s.AddSingleton<ICorrelationContext, Correlation>();
        s.AddSingleton<IClock, Clock>();
        s.AddSingleton<IIdempotencyStore, InMemoryIdempotencyStore>();
        return s.BuildServiceProvider();
    }

    private async Task<string> SqlAsync(string sql, params (string Name, object Value)[] parameters)
    {
        await using var connection = await pg.Migrator.OpenConnectionAsync();
        await using var cmd = new NpgsqlCommand(sql, connection);
        foreach (var (name, value) in parameters)
        {
            cmd.Parameters.AddWithValue(name, value);
        }

        return Convert.ToString(await cmd.ExecuteScalarAsync(), System.Globalization.CultureInfo.InvariantCulture) ?? string.Empty;
    }

    private async Task<Guid> OwnerAsync(Guid organization, string name)
    {
        var user = Guid.CreateVersion7();
        await SqlAsync("INSERT INTO users.users (id, organization_id, username, status) VALUES (@id, @org, @name, 'Active')", ("id", user), ("org", organization), ("name", name));
        await SqlAsync("INSERT INTO authz.role_assignments (id, organization_id, subject_type, subject_id, role_ref, assigned_by) VALUES (gen_random_uuid(), @org, 'user', @id, 'organization-owner', @id)", ("org", organization), ("id", user));
        return user;
    }

    private Task<string> StatusAsync(Guid user) => SqlAsync("SELECT status FROM users.users WHERE id = @id", ("id", user));

    private static async Task<Result<T>> SendAsync<T>(ServiceProvider sp, Guid organization, Guid by, ICommand<T> command)
    {
        await using var scope = sp.CreateAsyncScope();
        scope.ServiceProvider.GetRequiredService<IOrganizationContextSetter>().Set(new Ctx(new OrganizationId(organization), "o", new Uri("https://o.auth.localhost/")));
        scope.ServiceProvider.GetRequiredService<Caller>().Actor = new EventActor("user", by);
        return await scope.ServiceProvider.GetRequiredService<ICommandBus>().SendAsync(command);
    }

    [Fact]
    public async Task The_new_owner_can_take_the_role_from_an_earlier_owner_who_then_has_no_permission_left()
    {
        await using var sp = Services();
        var organization = Guid.CreateVersion7();
        var earlier = await OwnerAsync(organization, "earlier");
        var recovered = await OwnerAsync(organization, "recovered");

        var removed = await SendAsync(sp, organization, recovered, new UnassignRoleCommand(earlier, "organization-owner"));

        Assert.True(removed.IsSuccess, removed.IsFailure ? removed.Error.Code : null);
        // At once: permissions are read at each command, not taken from the token.
        Assert.Equal("authz.denied", (await SendAsync(sp, organization, earlier, new UnassignRoleCommand(recovered, "organization-owner"))).Error?.Code);
        Assert.Equal("authz.denied", (await SendAsync(sp, organization, earlier, new SuspendUserCommand(recovered, "back"))).Error?.Code);
    }

    [Fact]
    public async Task The_new_owner_can_suspend_an_earlier_owner()
    {
        await using var sp = Services();
        var organization = Guid.CreateVersion7();
        var earlier = await OwnerAsync(organization, "earlier");
        var recovered = await OwnerAsync(organization, "recovered");

        var suspended = await SendAsync(sp, organization, recovered, new SuspendUserCommand(earlier, "ownership recovered"));

        Assert.True(suspended.IsSuccess, suspended.IsFailure ? suspended.Error.Code : null);
        Assert.Equal("Suspended", await StatusAsync(earlier));
    }

    // The other side of Q3: until the new owner acts, an earlier owner who can still sign in has the same powers and can act first. The runbook has to say so.
    [Fact]
    public async Task An_earlier_owner_has_the_same_powers_over_the_new_owner_until_one_of_them_acts()
    {
        await using var sp = Services();
        var organization = Guid.CreateVersion7();
        var earlier = await OwnerAsync(organization, "earlier");
        var recovered = await OwnerAsync(organization, "recovered");

        var first = await SendAsync(sp, organization, earlier, new SuspendUserCommand(recovered, "not wanted"));

        Assert.True(first.IsSuccess, first.IsFailure ? first.Error.Code : null);
        Assert.Equal("Suspended", await StatusAsync(recovered));
    }
}
