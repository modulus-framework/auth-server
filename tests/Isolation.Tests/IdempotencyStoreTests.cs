using Microsoft.Extensions.DependencyInjection;
using Npgsql;
using Synvro.BuildingBlocks.Application;
using Synvro.BuildingBlocks.Application.Commands;
using Synvro.BuildingBlocks.Application.Events;
using Synvro.BuildingBlocks.Domain;
using Synvro.BuildingBlocks.Infrastructure.Persistence;
using Synvro.BuildingBlocks.Organizations;
using Synvro.Modules.UsersCredentials.Application;
using Synvro.Modules.UsersCredentials.Contracts;
using Synvro.Modules.UsersCredentials.Infrastructure;

namespace Synvro.Isolation.Tests;

/// <summary>The production idempotency store (FR-FND-006, FR-API-004) through the real command pipeline: an identical repeat replays the first answer without a second change, a different request under the same key is refused, and keys are per organization.</summary>
[Collection("postgres")]
[Trait("Category", "Isolation")]
public sealed class IdempotencyStoreTests(PostgresFixture pg)
{
    private sealed class AllowAll : IPermissionAuthorizer, IStepUpVerifier
    {
        public Task<bool> IsAllowedAsync(string permission, CancellationToken cancellationToken) => Task.FromResult(true);

        public Task<bool> IsSatisfiedAsync(CancellationToken cancellationToken) => Task.FromResult(true);
    }

    private sealed class TestActor : ICurrentActor
    {
        public EventActor Actor { get; } = new("user", Guid.CreateVersion7());
    }

    private sealed class Correlation : ICorrelationContext
    {
        public string Id => "it-idempotency";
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
        s.AddSynvroPersistence(pg.AppConnectionString); // registers the PostgreSQL idempotency store
        s.AddSingleton<Microsoft.Extensions.Configuration.IConfiguration>(new Microsoft.Extensions.Configuration.ConfigurationBuilder().Build()); // the host always has one
        s.AddUsersModule(new Synvro.Modules.UsersCredentials.Infrastructure.BreachedPasswordOptions(null));
        s.AddSingleton<Synvro.Modules.OrganizationTenancy.Contracts.IOrganizationPasswordPolicy>(new TestPasswordPolicy());
        var allow = new AllowAll();
        s.AddSingleton<IPermissionAuthorizer>(allow);
        s.AddSingleton<IStepUpVerifier>(allow);
        s.AddSingleton<ICurrentActor, TestActor>();
        s.AddSingleton<ICorrelationContext, Correlation>();
        s.AddSingleton<IClock, Clock>();
        return s.BuildServiceProvider();
    }

    private static async Task<Result<UserDto>> CreateAsync(ServiceProvider sp, Guid organization, string username, string key)
    {
        await using var scope = sp.CreateAsyncScope();
        scope.ServiceProvider.GetRequiredService<IOrganizationContextSetter>().Set(new Ctx(new OrganizationId(organization), "i", new Uri("https://i.auth.localhost/")));
        return await scope.ServiceProvider.GetRequiredService<ICommandBus>().SendAsync(new CreateUserCommand(username, null, "Ada", null, key, null, null));
    }

    private async Task<long> CountAsync(string sql, params (string, object)[] ps)
    {
        await using var c = await pg.Migrator.OpenConnectionAsync();
        await using var cmd = new NpgsqlCommand(sql, c);
        foreach (var (n, v) in ps)
        {
            cmd.Parameters.AddWithValue(n, v);
        }

        return Convert.ToInt64(await cmd.ExecuteScalarAsync(), System.Globalization.CultureInfo.InvariantCulture);
    }

    [Fact]
    [Trait("FR", "FR-FND-006")]
    public async Task An_identical_repeat_replays_the_first_answer_a_different_request_is_refused_and_organizations_do_not_share_keys()
    {
        await using var sp = Services();
        var a = Guid.CreateVersion7();
        var b = Guid.CreateVersion7();
        var key = Guid.NewGuid().ToString();
        var name = "idem" + Guid.NewGuid().ToString("N")[^10..];

        var first = await CreateAsync(sp, a, name, key);
        Assert.True(first.IsSuccess, first.IsFailure ? first.Error.Code : null);
        var again = await CreateAsync(sp, a, name, key);
        Assert.True(again.IsSuccess, again.IsFailure ? again.Error.Code : null);
        Assert.Equal(first.Value.Id, again.Value.Id); // the same answer, not a second user
        Assert.Equal(1, await CountAsync("SELECT count(*) FROM users.users WHERE organization_id = @o AND username = @u", ("o", a), ("u", name)));

        var different = await CreateAsync(sp, a, name + "x", key);
        Assert.Equal("idempotency.key_reuse", different.Error.Code);
        Assert.Equal(0, await CountAsync("SELECT count(*) FROM users.users WHERE organization_id = @o AND username = @u", ("o", a), ("u", name + "x")));

        var other = await CreateAsync(sp, b, name, key); // the same key in another organization is a different key
        Assert.True(other.IsSuccess, other.IsFailure ? other.Error.Code : null);
        Assert.NotEqual(first.Value.Id, other.Value.Id);
        Assert.Equal(1, await CountAsync("SELECT count(*) FROM core.idempotency_keys WHERE organization_id = @o AND key = @k", ("o", a), ("k", key)));
    }

    [Fact]
    [Trait("FR", "FR-FND-006")]
    public async Task A_failed_command_leaves_no_record_so_the_same_key_can_be_used_after_a_fix()
    {
        await using var sp = Services();
        var org = Guid.CreateVersion7();
        var key = Guid.NewGuid().ToString();

        var bad = await CreateAsync(sp, org, "not a valid username!", key);
        Assert.True(bad.IsFailure);
        Assert.Equal(0, await CountAsync("SELECT count(*) FROM core.idempotency_keys WHERE organization_id = @o", ("o", org)));

        var good = await CreateAsync(sp, org, "fixed" + Guid.NewGuid().ToString("N")[^8..], key);
        Assert.True(good.IsSuccess, good.IsFailure ? good.Error.Code : null);
    }

    private Task AgeAsync(Guid organization, string key, int hours) => ExecuteAsync(
        "UPDATE core.idempotency_keys SET created_at = now() - make_interval(hours => @h) WHERE organization_id = @o AND key = @k", ("h", hours), ("o", organization), ("k", key));

    private async Task ExecuteAsync(string sql, params (string, object)[] ps)
    {
        await using var c = await pg.Migrator.OpenConnectionAsync();
        await using var cmd = new NpgsqlCommand(sql, c);
        foreach (var (n, v) in ps)
        {
            cmd.Parameters.AddWithValue(n, v);
        }

        await cmd.ExecuteNonQueryAsync();
    }

    private static string Name() => "idem" + Guid.NewGuid().ToString("N")[^10..];

    [Fact]
    [Trait("FR", "FR-API-003")]
    [Trait("AS", "AS-API-04")]
    public async Task A_key_is_remembered_for_24_hours_and_then_stands_for_a_new_request()
    {
        await using var sp = Services();
        var org = Guid.CreateVersion7();
        var key = Guid.NewGuid().ToString();
        var name = Name();
        var first = await CreateAsync(sp, org, name, key);
        Assert.True(first.IsSuccess, first.IsFailure ? first.Error.Code : null);

        await AgeAsync(org, key, 23);
        Assert.Equal(first.Value.Id, (await CreateAsync(sp, org, name, key)).Value.Id);

        await AgeAsync(org, key, 25);
        var later = await CreateAsync(sp, org, name + "x", key);
        Assert.True(later.IsSuccess, later.IsFailure ? later.Error.Code : null);
        Assert.Equal(later.Value.Id, (await CreateAsync(sp, org, name + "x", key)).Value.Id); // the new request took the key
    }

    [Fact]
    [Trait("FR", "FR-API-003")]
    [Trait("AS", "AS-API-04")]
    public async Task Requests_with_one_key_that_arrive_together_make_one_change_and_get_one_answer()
    {
        await using var sp = Services();
        var org = Guid.CreateVersion7();
        var key = Guid.NewGuid().ToString();
        var name = Name();

        var results = await Task.WhenAll(Enumerable.Range(0, 8).Select(_ => Task.Run(() => CreateAsync(sp, org, name, key))));

        Assert.All(results, r => Assert.True(r.IsSuccess, r.IsFailure ? r.Error.Code : null));
        Assert.Single(results.Select(r => r.Value.Id).Distinct());
        Assert.Equal(1, await CountAsync("SELECT count(*) FROM users.users WHERE organization_id = @o", ("o", org)));
    }

    [Fact]
    [Trait("FR", "FR-API-003")]
    [Trait("AS", "AS-API-04")]
    public async Task Another_caller_does_not_get_the_answer_kept_for_a_key()
    {
        await using var first = Services();
        await using var second = Services(); // its own caller
        var org = Guid.CreateVersion7();
        var key = Guid.NewGuid().ToString();
        var name = Name();
        Assert.True((await CreateAsync(first, org, name, key)).IsSuccess);

        var other = await CreateAsync(second, org, name, key);

        Assert.Equal("idempotency.key_reuse", other.Error.Code);
    }

    [Fact]
    [Trait("FR", "FR-API-003")]
    public async Task A_key_longer_than_128_characters_is_refused_before_anything_changes()
    {
        await using var sp = Services();
        var org = Guid.CreateVersion7();

        var tooLong = await CreateAsync(sp, org, Name(), new string('k', 129));

        Assert.Equal("idempotency.key_invalid", tooLong.Error.Code);
        Assert.Equal(0, await CountAsync("SELECT count(*) FROM users.users WHERE organization_id = @o", ("o", org)));
        Assert.True((await CreateAsync(sp, org, Name(), new string('k', 128))).IsSuccess);
    }
}
