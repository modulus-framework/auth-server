using Microsoft.Extensions.DependencyInjection;
using Npgsql;
using Synvro.BuildingBlocks.Application;
using Synvro.BuildingBlocks.Application.Commands;
using Synvro.BuildingBlocks.Application.Events;
using Synvro.BuildingBlocks.Domain;
using Synvro.BuildingBlocks.Infrastructure.Persistence;
using Synvro.Modules.OrganizationTenancy.Application.Create;
using Synvro.Modules.OrganizationTenancy.Contracts;
using Synvro.Modules.OrganizationTenancy.Infrastructure;

namespace Synvro.Isolation.Tests;

/// <summary>FR-RLM-001 through the real command pipeline on a real database: the organization, its domain, provisioning steps, outbox events and audit commit together or not at all.</summary>
[Collection("postgres")]
public class CreateOrganizationIntegrationTests(PostgresFixture pg)
{
    private sealed class AllowAll : IPermissionAuthorizer
    {
        public Task<bool> IsAllowedAsync(string permission, CancellationToken cancellationToken) => Task.FromResult(true);
    }

    private sealed class TestActor : ICurrentActor
    {
        public EventActor Actor { get; } = new("platform_admin", Guid.Parse("11111111-1111-7111-8111-111111111111"));
    }

    private sealed class TestCorrelation : ICorrelationContext
    {
        public string Id => "it-corr";
    }

    private sealed class TestClock : IClock
    {
        public DateTimeOffset UtcNow => DateTimeOffset.UtcNow;
    }

    private ServiceProvider Services()
    {
        var s = new ServiceCollection();
        s.AddSynvroCommands();
        s.AddSynvroPersistence(pg.AppConnectionString);
        s.AddOrganizationTenancy();
        s.AddSingleton<IPermissionAuthorizer, AllowAll>();
        s.AddSingleton<ICurrentActor, TestActor>();
        s.AddSingleton<ICorrelationContext, TestCorrelation>();
        s.AddSingleton<IClock, TestClock>();
        s.AddSingleton<IIdempotencyStore, InMemoryIdempotencyStore>();
        return s.BuildServiceProvider();
    }

    private async Task<long> CountAsync(string sql, params (string Name, object Value)[] parameters)
    {
        await using var c = await pg.Migrator.OpenConnectionAsync();
        await using var cmd = new NpgsqlCommand(sql, c);
        foreach (var (name, value) in parameters)
        {
            cmd.Parameters.AddWithValue(name, value);
        }

        return (long)(await cmd.ExecuteScalarAsync())!;
    }

    private static async Task<Result<OrganizationDto>> CreateAsync(ServiceProvider sp, string name, string slug, string host, string? key = null)
    {
        await using var scope = sp.CreateAsyncScope();
        return await scope.ServiceProvider.GetRequiredService<ICommandBus>().SendAsync(new CreateOrganizationCommand(name, slug, host, key, "owner@example.test"));
    }

    [Fact]
    [Trait("FR", "FR-RLM-001")]
    public async Task Creating_an_organization_commits_rows_events_and_audit_together()
    {
        await using var sp = Services();
        var slug = "it-" + Guid.NewGuid().ToString("N")[..8];
        var auditBefore = await CountAsync("SELECT count(*) FROM core.outbox_messages WHERE type = 'audit.recorded' AND payload->>'action' = 'organization.create'");

        var result = await CreateAsync(sp, "Integration Org", slug, $"{slug}.auth.localhost");

        Assert.True(result.IsSuccess, result.IsFailure ? result.Error.Code : null);
        var id = result.Value.Id;
        Assert.Equal(1, await CountAsync("SELECT count(*) FROM organizations.organizations WHERE id = @id AND status = 'Provisioning'", ("id", id)));
        Assert.Equal(1, await CountAsync("SELECT count(*) FROM organizations.organization_domains WHERE organization_id = @id AND kind = 'primary'", ("id", id)));
        Assert.Equal(5, await CountAsync("SELECT count(*) FROM organizations.provisioning_runs WHERE organization_id = @id AND state = 'Pending'", ("id", id)));
        Assert.Equal(2, await CountAsync("SELECT count(*) FROM organizations.provisioning_runs WHERE organization_id = @id AND state = 'Done'", ("id", id)));
        Assert.Equal(1, await CountAsync("SELECT count(*) FROM core.outbox_messages WHERE organization_id = @id AND type = 'organization.created'", ("id", id)));
        Assert.Equal(1, await CountAsync("SELECT count(*) FROM core.outbox_messages WHERE organization_id = @id AND type = 'organization.provisioning_requested'", ("id", id)));
        // The audit record of a platform command has no organization context (organization_id NULL); the change itself is traceable through organization.created in the same transaction.
        Assert.Equal(auditBefore + 1, await CountAsync("SELECT count(*) FROM core.outbox_messages WHERE type = 'audit.recorded' AND payload->>'action' = 'organization.create'"));
        // The scope entry is audited too (platform event, no organization id) and carries the correlation id.
        Assert.True(await CountAsync("SELECT count(*) FROM core.outbox_messages WHERE organization_id IS NULL AND type = 'audit.platform_scope_entered' AND correlation_id = 'it-corr'") >= 1);
    }

    // --- AS-RLM-01 / AS-RLM-02 on a real database: a refused command leaves no organization, domain, steps, events or audit behind.
    [Fact]
    [Trait("FR", "FR-RLM-001")]
    [Trait("AS", "AS-RLM-01")]
    [Trait("AS", "AS-RLM-02")]
    public async Task A_refused_command_leaves_nothing_behind()
    {
        await using var sp = Services();
        var orgs = await CountAsync("SELECT count(*) FROM organizations.organizations");
        var outbox = await CountAsync("SELECT count(*) FROM core.outbox_messages WHERE type IN ('organization.created', 'audit.recorded')");

        var reserved = await CreateAsync(sp, "Admin", "admin", "admin.auth.localhost");
        Assert.Equal("organization.slug_reserved", reserved.Error.Code);

        var slug = "dup-" + Guid.NewGuid().ToString("N")[..8];
        Assert.True((await CreateAsync(sp, "First", slug, $"{slug}.auth.localhost")).IsSuccess);
        var sameHost = await CreateAsync(sp, "Second", slug + "-b", $"{slug}.auth.localhost");
        var sameSlug = await CreateAsync(sp, "Third", slug, $"{slug}-c.auth.localhost");

        Assert.Equal("organization.hostname_taken", sameHost.Error.Code);
        Assert.Equal("organization.slug_taken", sameSlug.Error.Code);
        Assert.Equal(orgs + 1, await CountAsync("SELECT count(*) FROM organizations.organizations"));
        Assert.Equal(outbox + 2, await CountAsync("SELECT count(*) FROM core.outbox_messages WHERE type IN ('organization.created', 'audit.recorded')")); // only the one success: organization.created + its audit.recorded; the three refusals add nothing
        Assert.Equal(0, await CountAsync("SELECT count(*) FROM organizations.organizations WHERE slug = 'admin'"));
    }

    [Fact]
    [Trait("FR", "FR-RLM-002")]
    [Trait("AS", "AS-RLM-04")]
    public async Task A_replay_with_the_same_idempotency_key_creates_one_organization()
    {
        await using var sp = Services();
        var slug = "idem-" + Guid.NewGuid().ToString("N")[..8];

        var first = await CreateAsync(sp, "Idem", slug, $"{slug}.auth.localhost", "key-" + slug);
        var replay = await CreateAsync(sp, "Idem", slug, $"{slug}.auth.localhost", "key-" + slug);

        Assert.Equal(first.Value.Id, replay.Value.Id);
        Assert.Equal(1, await CountAsync("SELECT count(*) FROM organizations.organizations WHERE slug = @slug", ("slug", slug)));
    }

    // The repository reads back what it wrote (FindAsync rehydrates the aggregate).
    [Fact]
    [Trait("FR", "FR-RLM-001")]
    public async Task The_repository_rehydrates_a_stored_organization()
    {
        await using var sp = Services();
        var slug = "rd-" + Guid.NewGuid().ToString("N")[..8];
        var created = (await CreateAsync(sp, "Rehydrate Me", slug, $"{slug}.auth.localhost")).Value;

        await using var scope = sp.CreateAsyncScope();
        var uow = scope.ServiceProvider.GetRequiredService<IUnitOfWork>();
        await uow.BeginAsync(CancellationToken.None);
        var found = await scope.ServiceProvider.GetRequiredService<Synvro.Modules.OrganizationTenancy.Application.IOrganizationRepository>()
            .FindAsync(new Synvro.BuildingBlocks.Organizations.OrganizationId(created.Id), CancellationToken.None);
        await uow.RollbackAsync(CancellationToken.None);

        Assert.NotNull(found);
        Assert.Equal("Rehydrate Me", found!.Name);
        Assert.Equal(slug, found.Slug.Value);
        Assert.Equal(Synvro.Modules.OrganizationTenancy.Domain.OrganizationStatus.Provisioning, found.Status);
        Assert.Equal(new Uri($"https://{slug}.auth.localhost/"), found.Issuer);
    }
}

/// <summary>FR-RLM-004 against the real database: the directory resolves through a read-only platform-scope transaction.</summary>
[Collection("postgres")]
public class ResolutionIntegrationTests(PostgresFixture pg)
{
    private sealed class AllowAll : IPermissionAuthorizer
    {
        public Task<bool> IsAllowedAsync(string permission, CancellationToken cancellationToken) => Task.FromResult(true);
    }

    private sealed class TestActor : ICurrentActor
    {
        public EventActor Actor { get; } = new("platform_admin", null);
    }

    private sealed class TestCorrelation : ICorrelationContext
    {
        public string Id => "it-resolution";
    }

    private sealed class TestClock : IClock
    {
        public DateTimeOffset UtcNow => DateTimeOffset.UtcNow;
    }

    private ServiceProvider Services()
    {
        var s = new ServiceCollection();
        s.AddSynvroCommands();
        s.AddSynvroPersistence(pg.AppConnectionString);
        s.AddOrganizationTenancy();
        s.AddSingleton<IPermissionAuthorizer, AllowAll>();
        s.AddSingleton<ICurrentActor, TestActor>();
        s.AddSingleton<ICorrelationContext, TestCorrelation>();
        s.AddSingleton<IClock, TestClock>();
        s.AddSingleton<IIdempotencyStore, InMemoryIdempotencyStore>();
        return s.BuildServiceProvider();
    }

    [Fact]
    [Trait("FR", "FR-RLM-004")]
    [Trait("AS", "AS-RLM-08")]
    public async Task The_directory_resolves_known_hosts_with_their_status_and_returns_nothing_for_unknown_hosts()
    {
        await using var sp = Services();
        var slug = "res-" + Guid.NewGuid().ToString("N")[..8];
        await using (var scope = sp.CreateAsyncScope())
        {
            var created = await scope.ServiceProvider.GetRequiredService<ICommandBus>().SendAsync(new CreateOrganizationCommand("Resolve Me", slug, $"{slug}.auth.localhost", null, "owner@example.test"));
            Assert.True(created.IsSuccess);
        }

        var resolver = sp.GetRequiredService<Synvro.Modules.OrganizationTenancy.Application.Resolution.OrganizationResolver>();
        var provisioning = await resolver.ResolveAsync($"{slug}.auth.localhost", CancellationToken.None);
        Assert.Equal(Synvro.Modules.OrganizationTenancy.Application.Resolution.ResolutionKind.NotServing, provisioning.Kind); // still Provisioning: not served
        Assert.Equal($"https://{slug}.auth.localhost/", provisioning.Organization!.Issuer);

        await using (var c = await pg.Migrator.OpenConnectionAsync())
        {
            await using var cmd = new NpgsqlCommand("UPDATE organizations.organizations SET status = 'Active' WHERE slug = @slug", c);
            cmd.Parameters.AddWithValue("slug", slug);
            await cmd.ExecuteNonQueryAsync();
        }

        resolver.InvalidateHost($"{slug}.auth.localhost");
        var active = await resolver.ResolveAsync($"{slug}.auth.localhost", CancellationToken.None);
        Assert.Equal(Synvro.Modules.OrganizationTenancy.Application.Resolution.ResolutionKind.Resolved, active.Kind);
        Assert.Equal(slug, active.Organization!.Slug);

        Assert.Equal(Synvro.Modules.OrganizationTenancy.Application.Resolution.ResolutionKind.UnknownHost, (await resolver.ResolveAsync("nobody.example", CancellationToken.None)).Kind);
    }

    // The resolution transaction is READ ONLY: even though synvro_platform can write these tables, the directory cannot (defence in depth for the hot path).
    [Fact]
    [Trait("FR", "FR-RLM-004")]
    public async Task The_resolution_transaction_is_read_only()
    {
        await using var connection = await pg.App.OpenConnectionAsync();
        await using var tx = await connection.BeginTransactionAsync();
        await using (var ro = new NpgsqlCommand("SET TRANSACTION READ ONLY", connection, tx))
        {
            await ro.ExecuteNonQueryAsync();
        }

        await using (var role = new NpgsqlCommand("SET LOCAL ROLE synvro_platform", connection, tx))
        {
            await role.ExecuteNonQueryAsync();
        }

        await using var write = new NpgsqlCommand("UPDATE organizations.organizations SET name = name", connection, tx);
        var ex = await Assert.ThrowsAsync<PostgresException>(() => write.ExecuteNonQueryAsync());
        Assert.Equal(PostgresErrorCodes.ReadOnlySqlTransaction, ex.SqlState);
    }
}
