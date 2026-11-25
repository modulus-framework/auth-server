using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using Npgsql;
using OpenIddict.Abstractions;
using OpenIddict.Core;

namespace Synvro.Spikes.S1;

[Trait("Spike", "S1")]
public sealed class E5Tests : IAsyncLifetime
{
    private readonly string _db = "s1_" + Guid.NewGuid().ToString("N")[..10];
    private const string Admin = "Host=127.0.0.1;Port=55433;Username=postgres;Password=spike;Database=postgres;Pooling=false";
    private static readonly Guid OrgA = Guid.CreateVersion7();
    private static readonly Guid OrgB = Guid.CreateVersion7();

    private string Conn => $"Host=127.0.0.1;Port=55433;Username=postgres;Password=spike;Database={_db}";

    public async Task InitializeAsync()
    {
        await using var admin = new NpgsqlConnection(Admin);
        await admin.OpenAsync();
        await using var cmd = new NpgsqlCommand($"CREATE DATABASE {_db}", admin);
        await cmd.ExecuteNonQueryAsync();
        await using var sp = Build(caching: true).BuildServiceProvider();
        await using var scope = sp.CreateAsyncScope();
        await scope.ServiceProvider.GetRequiredService<OrgDbContext>().Database.EnsureCreatedAsync();
    }

    public async Task DisposeAsync()
    {
        NpgsqlConnection.ClearAllPools();
        await using var admin = new NpgsqlConnection(Admin);
        await admin.OpenAsync();
        await using var cmd = new NpgsqlCommand($"DROP DATABASE IF EXISTS {_db} WITH (FORCE)", admin);
        await cmd.ExecuteNonQueryAsync();
    }

    private ServiceCollection Build(bool caching)
    {
        var s = new ServiceCollection();
        s.AddLogging();
        s.AddScoped<DataOrg>();
        s.AddDbContext<OrgDbContext>(o => o.UseNpgsql(Conn));
        s.AddOpenIddict().AddCore(c =>
        {
            c.UseEntityFrameworkCore().UseDbContext<OrgDbContext>().ReplaceDefaultEntities<OrgApplication, OrgAuthorization, OrgScope, OrgToken, Guid>();
            if (!caching)
            {
                c.DisableEntityCaching();
            }
        });
        return s;
    }

    private static AsyncServiceScope InOrg(ServiceProvider sp, Guid? org)
    {
        var scope = sp.CreateAsyncScope();
        scope.ServiceProvider.GetRequiredService<DataOrg>().OrganizationId = org;
        return scope;
    }

    private static async Task CreateAppAsync(ServiceProvider sp, Guid org, string clientId, string display)
    {
        await using var scope = InOrg(sp, org);
        var db = scope.ServiceProvider.GetRequiredService<OrgDbContext>();
        db.Set<OrgApplication>().Add(new OrgApplication { Id = Guid.CreateVersion7(), OrganizationId = org, ClientId = clientId, DisplayName = display, ClientType = "confidential" });
        await db.SaveChangesAsync();
    }

    // E5: the same client_id can exist in two organizations (composite unique), duplicates inside one organization are rejected,
    // and every store operation without an organization context sees nothing.
    [Fact]
    public async Task E5_composite_uniqueness_and_filter_with_the_real_stores()
    {
        await using var sp = Build(caching: false).BuildServiceProvider();
        await CreateAppAsync(sp, OrgA, "client-1", "A's client-1");
        await CreateAppAsync(sp, OrgB, "client-1", "B's client-1");
        await Assert.ThrowsAnyAsync<DbUpdateException>(() => CreateAppAsync(sp, OrgA, "client-1", "duplicate in A"));

        await using (var scope = InOrg(sp, OrgA))
        {
            var m = scope.ServiceProvider.GetRequiredService<IOpenIddictApplicationManager>();
            Assert.Equal("A's client-1", await m.GetDisplayNameAsync((await m.FindByClientIdAsync("client-1"))!));
            Assert.Equal(1L, await m.CountAsync());
        }

        await using (var scope = InOrg(sp, null))
        {
            var m = scope.ServiceProvider.GetRequiredService<IOpenIddictApplicationManager>();
            Assert.Null(await m.FindByClientIdAsync("client-1"));
            Assert.Equal(0L, await m.CountAsync());
        }

        await using (var scope = InOrg(sp, Guid.CreateVersion7()))
        {
            Assert.Null(await scope.ServiceProvider.GetRequiredService<IOpenIddictApplicationManager>().FindByClientIdAsync("client-1"));
        }
    }

    // E5 background work: pruning removes only the current organization's expired tokens, and does nothing without an organization context.
    [Fact]
    public async Task E5_pruning_is_per_organization_and_a_no_op_without_context()
    {
        await using var sp = Build(caching: false).BuildServiceProvider();
        var old = DateTimeOffset.UtcNow.AddDays(-60);
        foreach (var org in new[] { OrgA, OrgB })
        {
            await using var scope = InOrg(sp, org);
            var db = scope.ServiceProvider.GetRequiredService<OrgDbContext>();
            db.Set<OrgToken>().Add(new OrgToken { Id = Guid.CreateVersion7(), OrganizationId = org, Status = OpenIddictConstants.Statuses.Redeemed, Type = "refresh_token", CreationDate = old.UtcDateTime, ExpirationDate = old.UtcDateTime.AddDays(1), Subject = "u" });
            await db.SaveChangesAsync();
        }

        async Task<long> CountIn(Guid? org)
        {
            await using var scope = InOrg(sp, org);
            return await scope.ServiceProvider.GetRequiredService<IOpenIddictTokenManager>().CountAsync();
        }

        await using (var scope = InOrg(sp, null))
        {
            await scope.ServiceProvider.GetRequiredService<IOpenIddictTokenManager>().PruneAsync(DateTimeOffset.UtcNow);
        }

        Assert.Equal(1, await CountIn(OrgA));
        Assert.Equal(1, await CountIn(OrgB));

        await using (var scope = InOrg(sp, OrgA))
        {
            await scope.ServiceProvider.GetRequiredService<IOpenIddictTokenManager>().PruneAsync(DateTimeOffset.UtcNow);
        }

        Assert.Equal(0, await CountIn(OrgA));
        Assert.Equal(1, await CountIn(OrgB));
    }

    // E3 cache check: warm the manager in A, then look up the same client_id in B (and concurrently). Reports what the default entity cache does.
    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task E3_entity_cache_check(bool caching)
    {
        await using var sp = Build(caching).BuildServiceProvider();
        await CreateAppAsync(sp, OrgA, "client-1", "A's client-1");
        await CreateAppAsync(sp, OrgB, "client-1", "B's client-1");

        async Task<string?> NameIn(Guid org)
        {
            await using var scope = InOrg(sp, org);
            var m = scope.ServiceProvider.GetRequiredService<IOpenIddictApplicationManager>();
            var app = await m.FindByClientIdAsync("client-1");
            return app is null ? null : await m.GetDisplayNameAsync(app);
        }

        Assert.Equal("A's client-1", await NameIn(OrgA)); // warm the cache in A
        var results = await Task.WhenAll(Enumerable.Range(0, 200).Select(i => i % 2 == 0 ? NameIn(OrgA) : NameIn(OrgB)));
        var wrongForB = results.Where((r, i) => i % 2 == 1 && r != "B's client-1").Count();
        Console.WriteLine($"S1-E3 cache check: caching={(caching ? "default (enabled)" : "disabled")}: B received another organization's application in {wrongForB} of 100 lookups");
        Assert.Equal(0, wrongForB);
    }
}

[Trait("Spike", "S1")]
public sealed class E3CacheActiveTests : IAsyncLifetime
{
    private readonly string _db = "s1c_" + Guid.NewGuid().ToString("N")[..10];
    private const string Admin = "Host=127.0.0.1;Port=55433;Username=postgres;Password=spike;Database=postgres;Pooling=false";

    private string Conn => $"Host=127.0.0.1;Port=55433;Username=postgres;Password=spike;Database={_db}";

    public async Task InitializeAsync()
    {
        await using var admin = new NpgsqlConnection(Admin);
        await admin.OpenAsync();
        await using var cmd = new NpgsqlCommand($"CREATE DATABASE {_db}", admin);
        await cmd.ExecuteNonQueryAsync();
    }

    public async Task DisposeAsync()
    {
        NpgsqlConnection.ClearAllPools();
        await using var admin = new NpgsqlConnection(Admin);
        await admin.OpenAsync();
        await using var cmd = new NpgsqlCommand($"DROP DATABASE IF EXISTS {_db} WITH (FORCE)", admin);
        await cmd.ExecuteNonQueryAsync();
    }

    // Proves whether the default entity cache is active: warm it, change the row behind its back, read again.
    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task Entity_caching_is_scope_bound_so_nothing_carries_over_between_requests(bool caching)
    {
        var s = new ServiceCollection();
        s.AddLogging();
        s.AddScoped<DataOrg>();
        s.AddDbContext<OrgDbContext>(o => o.UseNpgsql(Conn));
        s.AddOpenIddict().AddCore(c =>
        {
            c.UseEntityFrameworkCore().UseDbContext<OrgDbContext>().ReplaceDefaultEntities<OrgApplication, OrgAuthorization, OrgScope, OrgToken, Guid>();
            if (!caching)
            {
                c.DisableEntityCaching();
            }
        });
        await using var sp = s.BuildServiceProvider();
        var org = Guid.CreateVersion7();
        await using (var scope = sp.CreateAsyncScope())
        {
            await scope.ServiceProvider.GetRequiredService<OrgDbContext>().Database.EnsureCreatedAsync();
            scope.ServiceProvider.GetRequiredService<DataOrg>().OrganizationId = org;
            var db = scope.ServiceProvider.GetRequiredService<OrgDbContext>();
            db.Set<OrgApplication>().Add(new OrgApplication { Id = Guid.CreateVersion7(), OrganizationId = org, ClientId = "c", DisplayName = "before", ClientType = "confidential" });
            await db.SaveChangesAsync();
        }

        async Task Change()
        {
            await using var conn = new NpgsqlConnection(Conn);
            await conn.OpenAsync();
            await using var cmd = new NpgsqlCommand("UPDATE \"OpenIddictApplications\" SET \"DisplayName\" = 'after'", conn);
            await cmd.ExecuteNonQueryAsync();
        }

        // Within ONE scope (one request) the entity is reused (EF change tracker and, when enabled, the OpenIddict cache).
        await using (var scope = sp.CreateAsyncScope())
        {
            scope.ServiceProvider.GetRequiredService<DataOrg>().OrganizationId = org;
            var m = scope.ServiceProvider.GetRequiredService<IOpenIddictApplicationManager>();
            Assert.Equal("before", await m.GetDisplayNameAsync((await m.FindByClientIdAsync("c"))!));
            await Change();
            var sameScope = await m.GetDisplayNameAsync((await m.FindByClientIdAsync("c"))!);
            Console.WriteLine($"S1-E3 cache scope: caching={(caching ? "default" : "disabled")}: same scope after change -> '{sameScope}'");
            Assert.Equal("before", sameScope); // identity map of the scope (EF tracker and/or OpenIddict cache), in both modes
        }

        // In a NEW scope (next request): the cache must not carry over.
        await using (var scope = sp.CreateAsyncScope())
        {
            scope.ServiceProvider.GetRequiredService<DataOrg>().OrganizationId = org;
            var m = scope.ServiceProvider.GetRequiredService<IOpenIddictApplicationManager>();
            var nextScope = await m.GetDisplayNameAsync((await m.FindByClientIdAsync("c"))!);
            Console.WriteLine($"S1-E3 cache scope: caching={(caching ? "default" : "disabled")}: new scope -> '{nextScope}'");
            Assert.Equal("after", nextScope);
        }
    }
}
