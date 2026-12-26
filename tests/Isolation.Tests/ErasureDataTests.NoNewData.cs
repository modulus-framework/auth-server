using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging.Abstractions;
using Npgsql;
using Synvro.BuildingBlocks.Application.Events;
using Synvro.BuildingBlocks.Infrastructure.Persistence;
using Synvro.Modules.KeyLifecycle.Application;
using Synvro.Modules.KeyLifecycle.Contracts;
using Synvro.Modules.KeyLifecycle.Infrastructure;
using Synvro.Modules.OrganizationTenancy.Infrastructure.Resolution;

namespace Synvro.Isolation.Tests;

/// <summary>AS-RLM-36: from the start of an erasure nothing creates data or keys for the organization.</summary>
public partial class ErasureDataTests
{
    private sealed class Recording(string type) : IIntegrationEventConsumer
    {
        public List<Guid?> Seen { get; } = [];

        public string Consumer => "it.erasure." + type;

        public string EventType => type;

        public Task HandleAsync(EventMessage message, CancellationToken cancellationToken)
        {
            Seen.Add(message.OrganizationId);
            return Task.CompletedTask;
        }
    }

    private OutboxDispatcher Dispatcher(IIntegrationEventConsumer consumer)
    {
        var services = new ServiceCollection();
        services.AddSingleton(consumer);
        return new OutboxDispatcher(pg.App, services.BuildServiceProvider().GetRequiredService<IServiceScopeFactory>(), TimeProvider.System, NullLogger<OutboxDispatcher>.Instance);
    }

    private static async Task DrainAsync(OutboxDispatcher dispatcher)
    {
        OutboxDispatchSummary summary;
        do
        {
            summary = await dispatcher.RunOnceAsync(100, default);
        }
        while (summary.Dispatched + summary.Dropped > 0);
    }

    private Task StartAsync(Guid organization) => SqlAsync("UPDATE organizations.organizations SET erasure_started_at = now() WHERE id = @o", organization);

    /// <summary>Runs as one of the application's roles with the organization in context, and rolls back.</summary>
    private async Task AsRoleAsync(string role, Guid organization, string sql)
    {
        await using var c = await pg.Migrator.OpenConnectionAsync();
        await using var tx = await c.BeginTransactionAsync();
        foreach (var statement in new[] { "SELECT set_config('app.organization_id', @o::text, true)", "SET LOCAL ROLE " + role, sql })
        {
            await using var command = new NpgsqlCommand(statement, c, tx);
            command.Parameters.AddWithValue("o", organization);
            await command.ExecuteNonQueryAsync();
        }
    }

    /// <summary>
    /// Events nobody subscribes to, audit records among them, are never delivered, so without the dispatcher settling them the core step would wait for good.
    /// </summary>
    [Fact]
    [Trait("AS", "AS-RLM-37")]
    public async Task After_a_dispatcher_pass_the_core_step_completes_although_nothing_subscribes_to_some_pending_events()
    {
        var id = await SeededAsync();
        await SqlAsync(Event("Pending"), id);
        await SqlAsync(
            """
            INSERT INTO core.outbox_messages (id, organization_id, type, payload, correlation_id)
            VALUES (gen_random_uuid(), @o, 'audit.recorded', '{"action":"organization.updated","actor":{"type":"system"}}', 'it')
            """, id);

        await DrainAsync(Dispatcher(new Recording("it.unrelated")));

        await using var eraser = Eraser();
        Assert.True((await new ErasureStepRunner(eraser, new TestClock()).RunAsync(CoreErasure.Step, id, default)).Completed);
    }

    [Fact]
    [Trait("AS", "AS-RLM-36")]
    public async Task The_dispatcher_drops_a_late_event_of_an_erasing_organization_and_delivers_those_of_others()
    {
        var erasing = await SeededAsync();
        var living = await SeededAsync(started: false);
        var type = "it.late." + Guid.NewGuid().ToString("N");
        var insert = $"INSERT INTO core.outbox_messages (id, organization_id, type, payload, correlation_id, available_at) VALUES (gen_random_uuid(), @o, '{type}', '{{}}', 'it', now())";
        await SqlAsync(insert, erasing);
        await SqlAsync(insert, living);
        // One that already failed and waits for its retry: it is not waited for.
        await SqlAsync(insert.Replace("now())", "now() + interval '1 hour')", StringComparison.Ordinal), erasing);
        var consumer = new Recording(type);

        await DrainAsync(Dispatcher(consumer));

        Assert.Equal([living], consumer.Seen);
        Assert.DoesNotContain(await RowsAsync("core.outbox_messages", erasing), r => r.Contains("\"Pending\"", StringComparison.Ordinal));
        Assert.Contains(await RowsAsync("core.outbox_messages", living), r => r.Contains(type, StringComparison.Ordinal) && r.Contains("\"Dispatched\"", StringComparison.Ordinal));
    }

    [Fact]
    [Trait("AS", "AS-RLM-36")]
    public async Task The_application_cannot_insert_into_any_table_of_an_erasing_organization()
    {
        // Seeded while living, so that statements that select from earlier rows have rows to insert.
        var id = await SeededAsync(started: false);
        await StartAsync(id);

        foreach (var statement in Seed.Append(KeyRow))
        {
            var refused = await Assert.ThrowsAsync<PostgresException>(() => AsRoleAsync(
                // A table the application has no grant on is written by the platform role, so the rule is checked with that one.
                statement.Contains("sessions.device_policy_resets", StringComparison.Ordinal) ? "synvro_platform" : "synvro_app", id, statement.Replace("'audit.recorded'", "'organization.something_happened'", StringComparison.Ordinal)));
            Assert.True(refused.MessageText.Contains("\"no_new_data\"", StringComparison.Ordinal), $"{refused.MessageText}: {statement}");
        }
    }

    private const string KeyRow =
        "INSERT INTO keys.key_versions (id, organization_id, kid, purpose, algorithm, state, public_jwk, vault_ref) VALUES (gen_random_uuid(), @o, gen_random_uuid()::text, 'signing', 'ES256', 'Retired', '{}', 'v')";

    [Theory]
    [Trait("AS", "AS-RLM-36")]
    [InlineData("audit.recorded")]
    [InlineData("audit.platform_scope_entered")]
    [InlineData("organization.deleted")]
    public async Task Audit_records_and_the_completion_event_are_still_taken(string type)
    {
        var id = await SeededAsync();

        await AsRoleAsync("synvro_app", id, $$"""INSERT INTO core.outbox_messages (id, organization_id, type, payload, correlation_id) VALUES (gen_random_uuid(), @o, '{{type}}', '{"action":"organization.updated","actor":{"type":"system"},"reason":"r"}', 'it')""");
    }

    /// <summary>Every table with an organization column refuses the application's and the platform role's inserts, so that a new table cannot be forgotten.</summary>
    [Fact]
    [Trait("AS", "AS-RLM-36")]
    public async Task Every_table_that_is_erased_has_the_rule_against_new_data()
    {
        await using var c = await pg.Migrator.OpenConnectionAsync();
        await using var cmd = new NpgsqlCommand(
            """
            SELECT schemaname || '.' || tablename FROM pg_policies
            WHERE policyname = 'no_new_data' AND permissive = 'RESTRICTIVE' AND cmd = 'INSERT' AND roles @> ARRAY['synvro_app', 'synvro_platform']::name[]
            """, c);
        var covered = new List<string>();
        await using (var reader = await cmd.ExecuteReaderAsync())
        {
            while (await reader.ReadAsync())
            {
                covered.Add(reader.GetString(0));
            }
        }

        // Domains are written only when an organization is created (no row-level security there); a step's row only by the eraser.
        var expected = Named.Concat(ErasedAtCompletion).Except(["organizations.organization_domains", "organizations.erasure_steps"]);

        Assert.Equal(expected.Order(StringComparer.Ordinal), covered.Order(StringComparer.Ordinal));
    }

    [Fact]
    [Trait("AS", "AS-RLM-36")]
    public async Task The_jobs_do_not_list_an_erasing_organization()
    {
        var erasing = await SeededAsync();
        var living = await SeededAsync(started: false);

        var ids = await new PostgresOrganizationLister(pg.App).ListIdsAsync(default);

        Assert.Contains(living, ids);
        Assert.DoesNotContain(erasing, ids);
    }

    private sealed class RefusingBackend : IKeyBackend
    {
        public int Calls { get; private set; }

        public Task<string> CreateSigningKeyAsync(string vaultRef, string kid, string algorithm, CancellationToken cancellationToken)
        {
            Calls++;
            return Task.FromResult("{}");
        }

        public byte[] Sign(string vaultRef, string algorithm, ReadOnlySpan<byte> input) => throw new NotSupportedException();

        public Task<string> CreateWrappedDataKeyAsync(string vaultRef, CancellationToken cancellationToken)
        {
            Calls++;
            return Task.FromResult("wrapped");
        }

        public byte[] Unwrap(string vaultRef, string wrapped) => throw new NotSupportedException();
    }

    [Theory]
    [Trait("AS", "AS-RLM-36")]
    [InlineData(KeyPurposes.Signing)]
    [InlineData(KeyPurposes.Encryption)]
    public async Task No_key_is_made_in_OpenBao_for_an_erasing_organization(string purpose)
    {
        var erasing = await SeededAsync();
        var backend = new RefusingBackend();
        var keys = new KeyService(new PostgresKeyStore(pg.App), backend, KeyPolicy.Default, TimeProvider.System);

        await Assert.ThrowsAsync<KeysUnavailableException>(() => keys.PrepareNextAsync(erasing, DateTimeOffset.UtcNow, default, purpose));
        await Assert.ThrowsAsync<KeysUnavailableException>(() => keys.MaintainAsync(erasing, default));

        Assert.Equal(0, backend.Calls);
    }
}
