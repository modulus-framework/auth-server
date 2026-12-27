using Npgsql;
using Synvro.BuildingBlocks.Application.Commands;
using Synvro.BuildingBlocks.Domain;
using Synvro.BuildingBlocks.Infrastructure.Persistence;
using Synvro.Bff;
using Synvro.Modules.Applications.Infrastructure;
using Synvro.Modules.Authorization.Infrastructure;
using Synvro.Modules.MfaTotp.Infrastructure;
using Synvro.Modules.Notifications.Infrastructure;
using Synvro.Modules.Protocol.Infrastructure;
using Synvro.Modules.Sessions.Infrastructure;
using Synvro.Modules.UsersCredentials.Infrastructure;

namespace Synvro.Isolation.Tests;

/// <summary>FR-RLM-010 on a real database: the data steps of the modules, run as <c>synvro_eraser</c>.</summary>
[Collection("postgres")]
[Trait("FR", "FR-RLM-010")]
public partial class ErasureDataTests(PostgresFixture pg)
{
    private static readonly IOrganizationErasureStep[] Steps =
    [
        UsersErasure.Step, MfaErasure.Step, SessionsErasure.Step, Synvro.Modules.Consent.Infrastructure.ConsentErasure.Step, BffErasure.Step, ApplicationsErasure.Step, Synvro.Modules.UnitsGroups.Infrastructure.UnitsErasure.Step, Synvro.Modules.OidcFederation.Infrastructure.FederationErasure.Step,
        Synvro.Modules.ManagementApi.Infrastructure.ManagementApiErasure.Step,
        ProtocolErasure.Step, AuthorizationErasure.Step, NotificationsErasure.Step, Synvro.Modules.Audit.Infrastructure.AuditErasure.Step, CoreErasure.Step,
    ];

    /// <summary>Tables with an <c>organization_id</c> that stay (data-model.md, erasure inventory).</summary>
    private static readonly string[] Kept = ["audit.audit_events", "audit.event_addresses", "audit.security_events", "organizations.organization_tombstones"];

    /// <summary>Erased after the secrets and keys are destroyed (task E006): the key records, and module 001's own rows at completion.</summary>
    private static readonly string[] ErasedAtCompletion =
    [
        "keys.key_versions", "keys.key_events", "keys.platform_key_approvals",
        "organizations.organization_domains", "organizations.provisioning_runs", "organizations.owner_invitations", "organizations.owner_recoveries", "organizations.erasure_steps",
    ];

    private sealed class TestClock : IClock
    {
        public DateTimeOffset UtcNow => DateTimeOffset.UtcNow;
    }

    private NpgsqlDataSource Eraser() => NpgsqlDataSource.Create(
        new NpgsqlConnectionStringBuilder(pg.AdminConnectionString) { Options = "-c role=synvro_eraser", MaxPoolSize = 2 }.ConnectionString);

    private async Task SqlAsync(string sql, Guid organization)
    {
        await using var c = await pg.Migrator.OpenConnectionAsync();
        await using var cmd = new NpgsqlCommand(sql, c);
        cmd.Parameters.AddWithValue("o", organization);
        await cmd.ExecuteNonQueryAsync();
    }

    /// <summary>Every row of the organization in the table, as text, in a fixed order.</summary>
    private async Task<List<string>> RowsAsync(string table, Guid organization)
    {
        await using var c = await pg.Migrator.OpenConnectionAsync();
        await using var cmd = new NpgsqlCommand($"SELECT to_jsonb(t)::text FROM {table} t WHERE organization_id = @o ORDER BY 1", c);
        cmd.Parameters.AddWithValue("o", organization);
        var rows = new List<string>();
        await using var reader = await cmd.ExecuteReaderAsync();
        while (await reader.ReadAsync())
        {
            rows.Add(reader.GetString(0));
        }

        return rows;
    }

    /// <summary>An organization whose erasure has started (or not), with rows in every table the steps name.</summary>
    private async Task<Guid> SeededAsync(bool started = true)
    {
        var id = Guid.CreateVersion7();
        var slug = "data-" + Guid.NewGuid().ToString("N")[..10];
        await SqlAsync(
            $"""
            INSERT INTO organizations.organizations (id, slug, name, status, primary_hostname, issuer, pending_deletion_at, delete_after)
            VALUES (@o, '{slug}', 'Erasable', 'PendingDeletion', '{slug}.auth.localhost', 'https://{slug}.auth.localhost/', now(), now() - interval '1 minute')
            """, id);
        if (started)
        {
            await SqlAsync("UPDATE organizations.organizations SET erasure_started_at = now() WHERE id = @o", id);
        }

        foreach (var statement in Seed)
        {
            await SqlAsync(statement, id);
        }

        return id;
    }

    private async Task<Dictionary<string, ErasureStepResult>> EraseAsync(Guid organization, int batchSize = 1)
    {
        await using var eraser = Eraser();
        var runner = new ErasureStepRunner(eraser, new TestClock(), batchSize);
        var results = new Dictionary<string, ErasureStepResult>();
        foreach (var step in Steps)
        {
            results[step.Name] = await runner.RunAsync(step, organization, default);
        }

        return results;
    }

    private static IEnumerable<string> Named => Steps.SelectMany(s => s.Tables).Select(t => t.Name);

    private async Task<Dictionary<string, List<string>>> SnapshotAsync(IEnumerable<string> tables, Guid organization)
    {
        var snapshot = new Dictionary<string, List<string>>();
        foreach (var table in tables)
        {
            snapshot[table] = await RowsAsync(table, organization);
        }

        return snapshot;
    }

    [Fact]
    [Trait("AS", "AS-RLM-33")]
    public async Task Every_table_with_an_organization_column_is_erased_kept_or_left_to_completion()
    {
        await using var c = await pg.Migrator.OpenConnectionAsync();
        await using var cmd = new NpgsqlCommand(
            """
            SELECT n.nspname || '.' || k.relname FROM pg_attribute a
            JOIN pg_class k ON k.oid = a.attrelid JOIN pg_namespace n ON n.oid = k.relnamespace
            WHERE a.attname = 'organization_id' AND NOT a.attisdropped AND k.relkind IN ('r', 'p') AND NOT k.relispartition
              AND n.nspname NOT IN ('pg_catalog', 'information_schema')
            """, c);
        var inDatabase = new List<string>();
        await using (var reader = await cmd.ExecuteReaderAsync())
        {
            while (await reader.ReadAsync())
            {
                inDatabase.Add(reader.GetString(0));
            }
        }

        var claimed = Named.Concat(Kept).Concat(ErasedAtCompletion);

        Assert.Equal(inDatabase.Order(StringComparer.Ordinal), claimed.Order(StringComparer.Ordinal));
    }

    [Fact]
    [Trait("AS", "AS-RLM-32")]
    public async Task Erasing_one_organization_removes_its_rows_from_every_named_table_and_changes_nothing_of_another()
    {
        var erased = await SeededAsync();
        var other = await SeededAsync(); // started as well: only the organization in context may lose rows
        var mine = await SnapshotAsync(Named.Concat(Kept), erased);
        var theirs = await SnapshotAsync(Named.Concat(Kept), other);
        Assert.All(Named, t => Assert.True(mine[t].Count > 0, $"the seed puts no row in {t}"));

        var results = await EraseAsync(erased);

        Assert.All(results, r => Assert.True(r.Value.Completed, r.Key));
        foreach (var step in Steps)
        {
            Assert.Equal(step.Tables.Sum(t => mine[t.Name].Count), results[step.Name].Items);
        }

        foreach (var table in Named)
        {
            Assert.Empty(await RowsAsync(table, erased));
        }

        foreach (var table in Named.Concat(Kept))
        {
            Assert.Equal(theirs[table], await RowsAsync(table, other));
        }

        Assert.Equal(mine["audit.audit_events"], await RowsAsync("audit.audit_events", erased));
        Assert.Equal(Steps.Length, (await RowsAsync("organizations.erasure_steps", erased)).Count);
        Assert.Empty(await RowsAsync("organizations.erasure_steps", other));
    }

    [Fact]
    [Trait("AS", "AS-RLM-37")]
    public async Task Running_a_completed_step_again_changes_nothing_and_answers_the_same()
    {
        var id = await SeededAsync();
        var first = await EraseAsync(id, batchSize: 500);
        var recorded = await RowsAsync("organizations.erasure_steps", id);

        var second = await EraseAsync(id);

        Assert.Equal(first, second);
        Assert.Equal(recorded, await RowsAsync("organizations.erasure_steps", id));
    }

    [Fact]
    [Trait("AS", "AS-RLM-37")]
    public async Task A_step_that_fails_part_way_is_not_recorded_and_continues_on_the_next_run()
    {
        var id = await SeededAsync();
        await using var eraser = Eraser();
        var runner = new ErasureStepRunner(eraser, new TestClock(), 1);
        var first = UsersErasure.Step.Tables[0];
        var total = (await SnapshotAsync(UsersErasure.Step.Tables.Select(t => t.Name), id)).Sum(t => t.Value.Count);
        var broken = new OrganizationErasureStep(UsersErasure.Step.Name, [first, new ErasureTable("users.no_such_table", ["id"])]);

        await Assert.ThrowsAsync<PostgresException>(() => runner.RunAsync(broken, id, default));

        Assert.Empty(await RowsAsync(first.Name, id));
        Assert.Contains("\"completed_at\": null", Assert.Single(await RowsAsync("organizations.erasure_steps", id)));
        var again = await runner.RunAsync(UsersErasure.Step, id, default);
        Assert.True(again.Completed);
        Assert.Equal(total, again.Items); // what the failed run removed is counted too
        Assert.Empty(await RowsAsync("users.users", id));
    }

    [Fact]
    [Trait("AS", "AS-RLM-37")]
    public async Task The_core_step_removes_delivered_and_dead_lettered_events_and_waits_for_the_others()
    {
        var id = await SeededAsync();
        await SqlAsync(Event("Pending"), id);
        await using var eraser = Eraser();
        var runner = new ErasureStepRunner(eraser, new TestClock());

        var waiting = await runner.RunAsync(CoreErasure.Step, id, default);

        Assert.False(waiting.Completed);
        Assert.Contains("\"state\": \"Pending\"", Assert.Single(await RowsAsync("core.outbox_messages", id)));
        Assert.Contains("\"completed_at\": null", Assert.Single(await RowsAsync("organizations.erasure_steps", id)));

        await SqlAsync("UPDATE core.outbox_messages SET state = 'Dispatched' WHERE organization_id = @o", id);
        var done = await runner.RunAsync(CoreErasure.Step, id, default);
        Assert.True(done.Completed);
        Assert.Equal(waiting.Items + 1, done.Items);
        Assert.Empty(await RowsAsync("core.outbox_messages", id));
    }

    [Fact]
    [Trait("AS", "AS-RLM-34")]
    public async Task No_step_removes_or_records_anything_for_an_organization_whose_erasure_has_not_started()
    {
        var id = await SeededAsync(started: false);
        var before = await SnapshotAsync(Named, id);
        await using var eraser = Eraser();
        var runner = new ErasureStepRunner(eraser, new TestClock());

        foreach (var step in Steps)
        {
            var refused = await Assert.ThrowsAsync<PostgresException>(() => runner.RunAsync(step, id, default));
            Assert.Equal(PostgresErrorCodes.InsufficientPrivilege, refused.SqlState);
        }

        foreach (var table in Named)
        {
            Assert.Equal(before[table], await RowsAsync(table, id));
        }

        Assert.Empty(await RowsAsync("organizations.erasure_steps", id));
    }

    /// <summary>The policies themselves, without the runner's own filter: a delete that names no organization reaches only the one in context, and only after its start.</summary>
    [Theory]
    [Trait("AS", "AS-RLM-32")]
    [InlineData(true)]
    [InlineData(false)]
    public async Task A_delete_without_a_filter_reaches_only_the_organization_in_context_once_its_erasure_has_started(bool started)
    {
        var context = await SeededAsync(started);
        var other = await SeededAsync();
        var mine = await SnapshotAsync(Named, context);
        var theirs = await SnapshotAsync(Named, other);
        await using var eraser = Eraser();
        await using (var c = await eraser.OpenConnectionAsync())
        {
            await using var tx = await c.BeginTransactionAsync();
            await using (var set = new NpgsqlCommand("SELECT set_config('app.organization_id', @c, true)", c, tx))
            {
                set.Parameters.AddWithValue("c", context.ToString());
                await set.ExecuteNonQueryAsync();
            }

            foreach (var table in Named)
            {
                // Roles go in one statement, so their references to each other do not matter here.
                await using var delete = new NpgsqlCommand($"DELETE FROM {table}", c, tx);
                await delete.ExecuteNonQueryAsync();
            }

            await tx.CommitAsync();
        }

        foreach (var table in Named)
        {
            Assert.Equal(theirs[table], await RowsAsync(table, other));
            Assert.Equal(started ? [] : mine[table], await RowsAsync(table, context));
        }
    }

    [Theory]
    [Trait("AS", "AS-RLM-32")]
    [InlineData("SELECT hash FROM users.password_credentials")]
    [InlineData("SELECT email FROM users.user_emails")]
    [InlineData("SELECT secret_cipher FROM mfa.totp_factors")]
    [InlineData("SELECT payload FROM core.outbox_messages")]
    public async Task The_erasing_role_reads_no_column_but_what_it_chooses_rows_by(string query)
    {
        await using var eraser = Eraser();
        await using var c = await eraser.OpenConnectionAsync();
        await using var cmd = new NpgsqlCommand(query, c);

        var refused = await Assert.ThrowsAsync<PostgresException>(() => cmd.ExecuteScalarAsync());

        Assert.Equal(PostgresErrorCodes.InsufficientPrivilege, refused.SqlState);
    }
}
