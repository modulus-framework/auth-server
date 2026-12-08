using Microsoft.Extensions.DependencyInjection;
using Npgsql;
using Synvro.BuildingBlocks.Application;
using Synvro.BuildingBlocks.Application.Commands;
using Synvro.BuildingBlocks.Application.Events;
using Synvro.BuildingBlocks.Domain;
using Synvro.BuildingBlocks.Infrastructure.Persistence;
using Synvro.Modules.OrganizationTenancy.Application.Create;
using Synvro.Modules.OrganizationTenancy.Application.Erasure;
using Synvro.Modules.OrganizationTenancy.Application.Lifecycle;
using Synvro.Modules.OrganizationTenancy.Application.Provisioning;
using Synvro.Modules.OrganizationTenancy.Application.ReservedSlugs;
using Synvro.Modules.OrganizationTenancy.Application.Settings;
using Synvro.BuildingBlocks.Organizations;
using Synvro.Modules.OrganizationTenancy.Contracts;
using Synvro.Modules.OrganizationTenancy.Infrastructure;

namespace Synvro.Isolation.Tests;

/// <summary>FR-RLM-003 on a real database: transitions persist with their event and audit, and the completion of an erasure leaves only a tombstone (AS-RLM-07).</summary>
[Collection("postgres")]
public class LifecycleIntegrationTests(PostgresFixture pg)
{
    private sealed class AllowAll : IPermissionAuthorizer, IStepUpVerifier, IPlatformCaller
    {
        public Task<bool> IsPlatformCallerAsync(CancellationToken ct) => Task.FromResult(true);

        public Task<bool> IsAllowedAsync(string permission, CancellationToken cancellationToken) => Task.FromResult(true);

        public Task<bool> IsSatisfiedAsync(CancellationToken cancellationToken) => Task.FromResult(true);
    }

    /// <summary>Finds nothing outstanding: the check itself is covered by <c>ErasureDataTests</c>.</summary>
    private sealed class NothingOutstanding : IErasureVerifier
    {
        public Task<IReadOnlyList<string>> OutstandingAsync(Guid organizationId, CancellationToken cancellationToken) => Task.FromResult<IReadOnlyList<string>>([]);
    }

    private sealed class TestActor : ICurrentActor
    {
        public EventActor Actor { get; } = new("system", Guid.Parse("11111111-1111-7111-8111-111111111111"));
    }

    private sealed class TestCorrelation : ICorrelationContext
    {
        public string Id => "it-lifecycle";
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
        s.AddTenantSignOutForTests(); // real: suspension writes the sign-out gate of AS-RLM-50
        s.AddSingleton<IErasureVerifier, NothingOutstanding>();
        var allow = new AllowAll();
        s.AddSingleton<IPermissionAuthorizer>(allow);
        s.AddSingleton<IStepUpVerifier>(allow);
        s.AddSingleton<IPlatformCaller>(allow); // these tests act as the platform
        s.AddSingleton<ICurrentActor, TestActor>();
        s.AddSingleton<ICorrelationContext, TestCorrelation>();
        s.AddSingleton<IClock, TestClock>();
        s.AddSingleton<IIdempotencyStore, InMemoryIdempotencyStore>();
        return s.BuildServiceProvider();
    }

    private async Task<string> ScalarAsync(string sql, Guid id)
    {
        await using var c = await pg.Migrator.OpenConnectionAsync();
        await using var cmd = new NpgsqlCommand(sql, c);
        cmd.Parameters.AddWithValue("id", id);
        return Convert.ToString(await cmd.ExecuteScalarAsync(), System.Globalization.CultureInfo.InvariantCulture)!;
    }

    private async Task ExecuteAsync(string sql, Guid id)
    {
        await using var c = await pg.Migrator.OpenConnectionAsync();
        await using var cmd = new NpgsqlCommand(sql, c);
        cmd.Parameters.AddWithValue("id", id);
        await cmd.ExecuteNonQueryAsync();
    }

    private static async Task<Result<T>> SendAsync<T>(ServiceProvider sp, ICommand<T> command)
    {
        await using var scope = sp.CreateAsyncScope();
        return await scope.ServiceProvider.GetRequiredService<ICommandBus>().SendAsync(command);
    }

    [Fact]
    [Trait("FR", "FR-RLM-003")]
    [Trait("AS", "AS-RLM-05")]
    [Trait("AS", "AS-RLM-07")]
    public async Task The_full_lifecycle_persists_each_step_and_completion_leaves_only_a_tombstone()
    {
        await using var sp = Services();
        var slug = "life-" + Guid.NewGuid().ToString("N")[..8];
        var created = await SendAsync(sp, new CreateOrganizationCommand("Lifecycle", slug, $"{slug}.auth.localhost", null, "owner@example.test"));
        var id = created.Value.Id;
        await ExecuteAsync("UPDATE organizations.organizations SET status = 'Active' WHERE id = @id", id); // stands in for the provisioning saga

        Assert.True((await SendAsync(sp, new TransitionOrganizationCommand(id, OrganizationAction.Suspend, "test"))).IsSuccess);
        Assert.Equal("Suspended", await ScalarAsync("SELECT status FROM organizations.organizations WHERE id = @id", id));
        Assert.True((await SendAsync(sp, new TransitionOrganizationCommand(id, OrganizationAction.Archive, "test"))).IsSuccess);
        var deleted = await SendAsync(sp, new TransitionOrganizationCommand(id, OrganizationAction.Delete, "test"));
        Assert.Equal("PendingDeletion", deleted.Value.Status);
        Assert.Equal("3", await ScalarAsync("SELECT count(*) FROM core.outbox_messages WHERE organization_id = @id AND type = 'organization.status_changed'", id));

        var early = await SendAsync(sp, new CompleteErasureCommand(id));
        Assert.Equal("organization.grace_period_active", early.Error.Code);

        await ExecuteAsync("UPDATE organizations.organizations SET delete_after = now() - interval '1 minute' WHERE id = @id", id);
        await ExecuteAsync("INSERT INTO organizations.owner_recoveries (id, organization_id, status, email, reason, ticket_reference, requested_by, requested_at) VALUES (gen_random_uuid(), @id, 'AwaitingApproval', 'claimant@example.test', 'r', 't', gen_random_uuid(), now())", id);
        await ExecuteAsync("UPDATE organizations.organizations SET erasure_started_at = now() WHERE id = @id", id); // stands in for the job that starts erasures
        var completed = await SendAsync(sp, new CompleteErasureCommand(id));

        Assert.True(completed.IsSuccess, completed.IsFailure ? completed.Error.Code : null);
        Assert.Equal("0", await ScalarAsync("SELECT count(*) FROM organizations.organizations WHERE id = @id", id));
        Assert.Equal("0", await ScalarAsync("SELECT count(*) FROM organizations.organization_domains WHERE organization_id = @id", id));
        Assert.Equal("0", await ScalarAsync("SELECT count(*) FROM organizations.provisioning_runs WHERE organization_id = @id", id));
        Assert.Equal("0", await ScalarAsync("SELECT count(*) FROM organizations.owner_recoveries WHERE organization_id = @id", id));
        Assert.Equal(slug, await ScalarAsync("SELECT slug FROM organizations.organization_tombstones WHERE organization_id = @id", id));
        Assert.Equal("1", await ScalarAsync("SELECT count(*) FROM core.outbox_messages WHERE organization_id = @id AND type = 'organization.deleted'", id));

        // The slug stays reserved: a new organization with the same slug is refused with 409.
        var again = await SendAsync(sp, new CreateOrganizationCommand("Again", slug, $"{slug}-2.auth.localhost", null, "owner@example.test"));
        Assert.Equal("organization.slug_taken", again.Error.Code);
    }

    // AS-RLM-50 on PostgreSQL: suspending writes the organization's sign-out time (the gate every session, code and token is checked against), and reactivating keeps it.
    [Fact]
    [Trait("FR", "FR-RLM-003")]
    [Trait("AS", "AS-RLM-50")]
    public async Task Suspending_sets_the_organization_sign_out_gate_and_reactivating_keeps_it()
    {
        await using var sp = Services();
        var slug = "gate-" + Guid.NewGuid().ToString("N")[..8];
        var created = await SendAsync(sp, new CreateOrganizationCommand("Gate", slug, $"{slug}.auth.localhost", null, "owner@example.test"));
        var id = created.Value.Id;
        await ExecuteAsync("UPDATE organizations.organizations SET status = 'Active' WHERE id = @id", id);
        Assert.Equal("0", await ScalarAsync("SELECT count(*) FROM sessions.organization_sign_outs WHERE organization_id = @id", id));

        Assert.True((await SendAsync(sp, new TransitionOrganizationCommand(id, OrganizationAction.Suspend, "abuse"))).IsSuccess);
        var suspendedAt = await ScalarAsync("SELECT valid_from FROM sessions.organization_sign_outs WHERE organization_id = @id", id);
        Assert.False(string.IsNullOrEmpty(suspendedAt));
        Assert.Equal("1", await ScalarAsync("SELECT count(*) FROM core.outbox_messages WHERE organization_id = @id AND type = 'organization.status_changed'", id));

        Assert.True((await SendAsync(sp, new TransitionOrganizationCommand(id, OrganizationAction.Activate, "resolved"))).IsSuccess);
        Assert.Equal(suspendedAt, await ScalarAsync("SELECT valid_from FROM sessions.organization_sign_outs WHERE organization_id = @id", id));
    }

    [Fact]
    [Trait("FR", "FR-RLM-002")]
    [Trait("AS", "AS-RLM-03")]
    public async Task Provisioning_activates_after_all_steps_and_compensation_leaves_no_rows()
    {
        await using var sp = Services();
        var slug = "saga-" + Guid.NewGuid().ToString("N")[..8];
        var ok = (await SendAsync(sp, new CreateOrganizationCommand("Saga", slug, $"{slug}.auth.localhost", null, "owner@example.test"))).Value.Id;
        foreach (var step in new[] { "keys", "rbac-defaults", "console-client" })
        {
            Assert.Equal(ProvisioningState.InProgress, (await SendAsync(sp, new CompleteProvisioningStepCommand(ok, step))).Value.State);
        }

        Assert.Equal("Provisioning", await ScalarAsync("SELECT status FROM organizations.organizations WHERE id = @id", ok));
        Assert.Equal(ProvisioningState.Active, (await SendAsync(sp, new CompleteProvisioningStepCommand(ok, "notifications-defaults"))).Value.State);
        Assert.Equal("Active", await ScalarAsync("SELECT status FROM organizations.organizations WHERE id = @id", ok));
        Assert.Equal("7", await ScalarAsync("SELECT count(*) FROM organizations.provisioning_runs WHERE organization_id = @id AND state = 'Done'", ok));

        var slug2 = "fail-" + Guid.NewGuid().ToString("N")[..8];
        var bad = (await SendAsync(sp, new CreateOrganizationCommand("Fail", slug2, $"{slug2}.auth.localhost", null, "owner@example.test"))).Value.Id;
        await SendAsync(sp, new CompleteProvisioningStepCommand(bad, "rbac-defaults"));
        ProvisioningState state = default;
        for (var i = 0; i < 3; i++)
        {
            state = (await SendAsync(sp, new FailProvisioningStepCommand(bad, "keys", "kms unavailable"))).Value.State;
        }

        Assert.Equal(ProvisioningState.Compensated, state);
        Assert.Equal("0", await ScalarAsync("SELECT count(*) FROM organizations.organizations WHERE id = @id", bad));
        Assert.Equal("0", await ScalarAsync("SELECT count(*) FROM organizations.provisioning_runs WHERE organization_id = @id", bad));
        Assert.Equal("0", await ScalarAsync("SELECT count(*) FROM organizations.organization_domains WHERE organization_id = @id", bad));
        Assert.Equal("0", await ScalarAsync("SELECT count(*) FROM organizations.organization_tombstones WHERE organization_id = @id", bad));
        Assert.Equal("1", await ScalarAsync("SELECT count(*) FROM core.outbox_messages WHERE organization_id = @id AND type = 'organization.provisioning_failed'", bad));
    }

    private sealed record TestContext(OrganizationId OrganizationId, string Slug, Uri Issuer) : IOrganizationContext;

    [Fact]
    [Trait("FR", "FR-RLM-005")]
    [Trait("AS", "AS-RLM-10")]
    public async Task Settings_round_trip_with_optimistic_concurrency_on_a_real_database()
    {
        await using var sp = Services();
        var slug = "set-" + Guid.NewGuid().ToString("N")[..8];
        var id = (await SendAsync(sp, new CreateOrganizationCommand("Settings", slug, $"{slug}.auth.localhost", null, "owner@example.test"))).Value.Id;

        async Task<Result<T>> InOrganizationAsync<T>(Func<IServiceProvider, Task<Result<T>>> action)
        {
            await using var scope = sp.CreateAsyncScope();
            scope.ServiceProvider.GetRequiredService<IOrganizationContextSetter>().Set(new TestContext(new OrganizationId(id), slug, new Uri($"https://{slug}.auth.localhost/")));
            return await action(scope.ServiceProvider);
        }

        var read = await InOrganizationAsync(p => p.GetRequiredService<OrganizationSettingsReader>().GetAsync(default));
        Assert.Equal(1, read.Value.RowVersion);

        var next = read.Value.Settings;
        next.Password["minLength"] = 20;
        var saved = await InOrganizationAsync(p => p.GetRequiredService<ICommandBus>().SendAsync(new UpdateOrganizationSettingsCommand(next, 1)));
        Assert.True(saved.IsSuccess, saved.IsFailure ? saved.Error.Code : null);
        var stale = await InOrganizationAsync(p => p.GetRequiredService<ICommandBus>().SendAsync(new UpdateOrganizationSettingsCommand(next, 1)));
        Assert.Equal("settings.stale_version", stale.Error.Code);

        var again = await InOrganizationAsync(p => p.GetRequiredService<OrganizationSettingsReader>().GetAsync(default));
        Assert.Equal(2, again.Value.RowVersion);
        Assert.Equal(20, again.Value.Settings.Password["minLength"]!.GetValue<int>());
        Assert.Equal("1", await ScalarAsync("SELECT count(*) FROM core.outbox_messages WHERE organization_id = @id AND type = 'organization.settings_changed'", id));
    }

    [Fact]
    [Trait("FR", "FR-RLM-008")]
    public async Task Replacing_the_reserved_list_persists_and_a_reserved_slug_blocks_creation()
    {
        await using var sp = Services();
        var brand = "brand" + Guid.NewGuid().ToString("N")[..6];
        List<Synvro.Modules.OrganizationTenancy.Contracts.ReservedSlugDto> list;
        await using (var scope = sp.CreateAsyncScope())
        {
            list = [.. (await scope.ServiceProvider.GetRequiredService<ReservedSlugReader>().ListAsync(default)).Value];
        }

        Assert.Contains(list, s => s.Slug == "auth");
        list.Add(new(brand, "test", null));
        Assert.True((await SendAsync(sp, new ReplaceReservedSlugsCommand(list, await ReservedVersionAsync(sp)))).IsSuccess);

        var blocked = await SendAsync(sp, new CreateOrganizationCommand("Brand", brand, $"{brand}.auth.localhost", null, "owner@example.test"));
        Assert.Equal("organization.slug_reserved", blocked.Error.Code);

        list.RemoveAll(s => s.Slug == brand);
        Assert.True((await SendAsync(sp, new ReplaceReservedSlugsCommand(list, await ReservedVersionAsync(sp)))).IsSuccess);
        Assert.True((await SendAsync(sp, new CreateOrganizationCommand("Brand", brand, $"{brand}.auth.localhost", null, "owner@example.test"))).IsSuccess);
    }

    private static async Task<string> ReservedVersionAsync(IServiceProvider sp)
    {
        await using var scope = sp.CreateAsyncScope();
        var current = (await scope.ServiceProvider.GetRequiredService<ReservedSlugReader>().ListAsync(default)).Value;
        return Synvro.BuildingBlocks.Application.ContentVersion.Of(ReservedSlugVersion.Entries(current));
    }
}
