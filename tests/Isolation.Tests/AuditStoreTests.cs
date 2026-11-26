using Npgsql;
using Synvro.BuildingBlocks.Application;
using Synvro.BuildingBlocks.Application.Commands;
using Synvro.BuildingBlocks.Application.Events;
using Synvro.BuildingBlocks.Domain;
using Synvro.BuildingBlocks.Infrastructure.Persistence;
using Synvro.BuildingBlocks.Organizations;

namespace Synvro.Isolation.Tests;

/// <summary>
/// The stored audit trail of module 015 on real PostgreSQL: every audit record of a committed transaction is appended to a per-scope hash chain (FR-AUD-001, FR-AUD-002, ADR-010),
/// the application role can only read it, and an organization reads only its own (Constitution I and V). The platform chain is shared by the whole test database, so tests never
/// assume what it holds; a test that damages a chain damages only the chain of its own new organization.
/// </summary>
[Collection("postgres")]
public sealed class AuditStoreTests(PostgresFixture pg)
{
    private sealed record Ctx(OrganizationId OrganizationId, string Slug, Uri Issuer) : IOrganizationContext;

    private sealed class Accessor(Guid? organization) : IOrganizationContextAccessor
    {
        public IOrganizationContext? Current => organization is { } id ? new Ctx(new OrganizationId(id), "x", new Uri("https://x.auth.localhost/")) : null;
    }

    private sealed class UtcClock : IClock
    {
        public DateTimeOffset UtcNow => DateTimeOffset.UtcNow;
    }

    private sealed class Correlation : ICorrelationContext
    {
        public string Id { get; init; } = "corr-" + Guid.NewGuid().ToString("N")[..12];
    }

    private sealed class FixedActor(string type, Guid? id) : ICurrentActor
    {
        public EventActor Actor { get; } = new(type, id);
    }

    private sealed record Row(long Seq, string ScopeKey, Guid? Organization, string ActorType, Guid? ActorId, string Action, string? TargetType, string? TargetId, string Outcome, string CorrelationId, string Data);

    /// <summary>The real writer of the command pipeline, in a real unit of work.</summary>
    private async Task WriteAsync(Guid organization, string action, bool commit = true, EventActor? actor = null, string correlation = "corr-1")
    {
        await using var uow = new NpgsqlUnitOfWork(pg.App, new Accessor(organization));
        await uow.BeginAsync(default);
        await new OutboxAuditWriter(uow).WriteAsync(new AuditRecord(action, new OrganizationId(organization), actor ?? new EventActor("user", Guid.CreateVersion7()), correlation, DateTimeOffset.UtcNow), default);
        if (commit)
        {
            await uow.CommitAsync(default);
        }
        else
        {
            await uow.RollbackAsync(default);
        }
    }

    [Fact]
    [Trait("FR", "FR-AUD-001")]
    [Trait("AS", "AS-AUD-01")]
    public async Task A_command_record_stores_what_was_acted_on()
    {
        var organization = Guid.CreateVersion7();
        var user = Guid.CreateVersion7().ToString();
        await using (var uow = new NpgsqlUnitOfWork(pg.App, new Accessor(organization)))
        {
            await uow.BeginAsync(default);
            var writer = new OutboxAuditWriter(uow);
            var actor = new EventActor("user", Guid.CreateVersion7());
            await writer.WriteAsync(new AuditRecord("role.assign", new OrganizationId(organization), actor, "corr-t", DateTimeOffset.UtcNow, new AuditTarget("user", user), ["organization-admin"]), default);
            await writer.WriteAsync(new AuditRecord("organization.reserved_slugs.replace", new OrganizationId(organization), actor, "corr-t", DateTimeOffset.UtcNow), default);
            await uow.CommitAsync(default);
        }

        var rows = await OfAsync(organization);

        Assert.Equal(("user", user, "{\"roles\": [\"organization-admin\"]}"), (rows[0].TargetType, rows[0].TargetId, rows[0].Data));
        Assert.Equal(((string?)null, (string?)null, "{}"), (rows[1].TargetType, rows[1].TargetId, rows[1].Data));
        Assert.Empty(await VerifyAsync(organization.ToString()));
    }

    /// <summary>An audit record as the other modules write it inside their own transactions.</summary>
    private async Task WriteRawAsync(Guid organization, string payload)
    {
        await using var connection = await pg.App.OpenConnectionAsync();
        await using var tx = await connection.BeginTransactionAsync();
        await SetOrganizationAsync(connection, tx, organization);
        await using var insert = new NpgsqlCommand("INSERT INTO core.outbox_messages (id, organization_id, type, payload, correlation_id, created_at) VALUES (@id, @org, 'audit.recorded', @p::jsonb, 'corr-raw', now())", connection, tx);
        insert.Parameters.AddWithValue("id", Guid.CreateVersion7());
        insert.Parameters.AddWithValue("org", organization);
        insert.Parameters.AddWithValue("p", payload);
        await insert.ExecuteNonQueryAsync();
        await tx.CommitAsync();
    }

    private static async Task SetOrganizationAsync(NpgsqlConnection connection, NpgsqlTransaction tx, Guid organization)
    {
        await using var set = new NpgsqlCommand("SELECT set_config('app.organization_id', @id, true)", connection, tx);
        set.Parameters.AddWithValue("id", organization.ToString());
        await set.ExecuteScalarAsync();
    }

    private async Task<List<Row>> ReadAsync(string where, params (string, object)[] parameters)
    {
        await using var connection = await pg.Migrator.OpenConnectionAsync();
        await using var command = new NpgsqlCommand("SELECT seq, scope_key, organization_id, actor_type, actor_id, action, target_type, target_id, outcome, correlation_id, data_jsonb::text FROM audit.audit_events WHERE " + where + " ORDER BY scope_key, seq", connection);
        foreach (var (name, value) in parameters)
        {
            command.Parameters.AddWithValue(name, value);
        }

        var rows = new List<Row>();
        await using var r = await command.ExecuteReaderAsync();
        while (await r.ReadAsync())
        {
            rows.Add(new Row(r.GetInt64(0), r.GetString(1), r.IsDBNull(2) ? null : r.GetGuid(2), r.GetString(3), r.IsDBNull(4) ? null : r.GetGuid(4), r.GetString(5), r.IsDBNull(6) ? null : r.GetString(6), r.IsDBNull(7) ? null : r.GetString(7), r.GetString(8), r.GetString(9), r.GetString(10)));
        }

        return rows;
    }

    private Task<List<Row>> OfAsync(Guid organization) => ReadAsync("scope_key = @s", ("s", organization.ToString()));

    private async Task<List<(long Seq, string Problem)>> VerifyAsync(string scope, string? timeZone = null)
    {
        await using var connection = await pg.Migrator.OpenConnectionAsync();
        await using var tx = await connection.BeginTransactionAsync();
        if (timeZone is not null)
        {
            await using var zone = new NpgsqlCommand("SELECT set_config('TimeZone', @z, true)", connection, tx);
            zone.Parameters.AddWithValue("z", timeZone);
            await zone.ExecuteScalarAsync();
        }

        await using var command = new NpgsqlCommand("SELECT broken_seq, problem FROM audit.verify_chain(@s)", connection, tx);
        command.Parameters.AddWithValue("s", scope);
        var problems = new List<(long, string)>();
        await using var r = await command.ExecuteReaderAsync();
        while (await r.ReadAsync())
        {
            problems.Add((r.GetInt64(0), r.GetString(1)));
        }

        return problems;
    }

    private async Task SuperuserAsync(string sql, Guid organization)
    {
        await using var connection = await pg.Migrator.OpenConnectionAsync();
        await using var command = new NpgsqlCommand(sql, connection);
        command.Parameters.AddWithValue("s", organization.ToString());
        Assert.Equal(1, await command.ExecuteNonQueryAsync());
    }

    [Fact]
    [Trait("FR", "FR-AUD-001")]
    [Trait("AS", "AS-AUD-01")]
    public async Task A_committed_change_has_exactly_one_stored_record_and_a_rolled_back_one_has_none()
    {
        var organization = Guid.CreateVersion7();
        var user = Guid.CreateVersion7();

        await WriteAsync(organization, "user.create", actor: new EventActor("platform_admin", user), correlation: "corr-commit");
        await WriteAsync(organization, "user.delete", commit: false);

        var row = Assert.Single(await OfAsync(organization));
        Assert.Equal(new Row(1, organization.ToString(), organization, "platform_admin", user, "user.create", null, null, "success", "corr-commit", "{}"), row);
    }

    [Fact]
    [Trait("FR", "FR-AUD-001")]
    [Trait("AS", "AS-AUD-01")]
    public async Task A_record_written_by_a_module_keeps_its_target_and_only_allowed_data()
    {
        var organization = Guid.CreateVersion7();
        Guid actor = Guid.CreateVersion7(), target = Guid.CreateVersion7();

        await WriteRawAsync(organization, $$"""{"action":"organization.owner.accept","actor":{"Type":"client","Id":"{{actor}}"},"target":{"Type":"user","Id":"{{target}}"},"roles":["organization-owner"],"token":"canary-token","email":"a@example.com"}""");

        var row = Assert.Single(await OfAsync(organization));
        Assert.Equal(("application", (Guid?)actor, "user", target.ToString()), (row.ActorType, row.ActorId, row.TargetType, row.TargetId)); // a service client is an application
        Assert.Equal("""{"roles": ["organization-owner"]}""", row.Data);
    }

    [Fact]
    [Trait("FR", "FR-AUD-001")]
    [Trait("AS", "AS-AUD-01")]
    public async Task An_audit_record_that_cannot_be_stored_stops_the_change()
    {
        var organization = Guid.CreateVersion7();

        await Assert.ThrowsAsync<PostgresException>(() => WriteAsync(organization, "user.create", actor: new EventActor("robot", null)));

        Assert.Empty(await OfAsync(organization));
        await using var connection = await pg.Migrator.OpenConnectionAsync();
        await using var count = new NpgsqlCommand("SELECT count(*) FROM core.outbox_messages WHERE organization_id = @o", connection);
        count.Parameters.AddWithValue("o", organization);
        Assert.Equal(0L, await count.ExecuteScalarAsync());
    }

    [Fact]
    [Trait("FR", "FR-AUD-001")]
    public async Task Entering_the_platform_scope_is_stored_in_the_platform_chain()
    {
        var correlation = new Correlation();
        await using var uow = new NpgsqlUnitOfWork(pg.App, new Accessor(null));
        await uow.BeginAsync(default);
        await new PlatformScope(uow, new UtcClock(), correlation, new FixedActor("anonymous", null)).EnterAsync("platform.setup.save", default);
        await uow.CommitAsync(default);

        var row = Assert.Single(await ReadAsync("correlation_id = @c", ("c", correlation.Id)));
        Assert.Equal(("platform", (Guid?)null, "platform.scope.enter", "anonymous", """{"reason": "platform.setup.save"}"""), (row.ScopeKey, row.Organization, row.Action, row.ActorType, row.Data));
        Assert.Empty(await VerifyAsync("platform"));
    }

    [Fact]
    [Trait("FR", "FR-AUD-002")]
    [Trait("AS", "AS-AUD-03")]
    public async Task Each_organization_has_its_own_chain_and_an_untouched_one_verifies_in_any_time_zone()
    {
        Guid first = Guid.CreateVersion7(), second = Guid.CreateVersion7();
        foreach (var organization in new[] { first, second, first, first, second })
        {
            await WriteAsync(organization, "user.update");
        }

        Assert.Equal([1L, 2L, 3L], (await OfAsync(first)).Select(r => r.Seq));
        Assert.Equal([1L, 2L], (await OfAsync(second)).Select(r => r.Seq));
        Assert.Empty(await VerifyAsync(first.ToString()));
        Assert.Empty(await VerifyAsync(first.ToString(), "Asia/Dhaka"));
        Assert.Empty(await VerifyAsync(second.ToString()));
    }

    [Fact]
    [Trait("FR", "FR-AUD-002")]
    public async Task Concurrent_writers_cannot_fork_a_chain()
    {
        var organization = Guid.CreateVersion7();

        await Task.WhenAll(Enumerable.Range(0, 24).Select(i => WriteAsync(organization, "user.update")));

        Assert.Equal(Enumerable.Range(1, 24).Select(i => (long)i), (await OfAsync(organization)).Select(r => r.Seq));
        Assert.Empty(await VerifyAsync(organization.ToString()));
    }

    [Theory]
    [Trait("FR", "FR-AUD-002")]
    [Trait("AS", "AS-AUD-03")]
    [InlineData("UPDATE audit.audit_events SET action = 'user.view' WHERE scope_key = @s AND seq = 2", 2, "hash")]
    [InlineData("UPDATE audit.audit_events SET actor_id = gen_random_uuid() WHERE scope_key = @s AND seq = 2", 2, "hash")]
    [InlineData("UPDATE audit.audit_events SET occurred_at = occurred_at - interval '1 second' WHERE scope_key = @s AND seq = 2", 2, "hash")]
    [InlineData("DELETE FROM audit.audit_events WHERE scope_key = @s AND seq = 2", 2, "missing")]
    [InlineData("DELETE FROM audit.audit_events WHERE scope_key = @s AND seq = 3", 3, "missing")] // the newest record: only the chain head still knows it
    public async Task Verification_reports_the_first_record_that_was_changed_or_removed(string tamper, long broken, string problem)
    {
        var organization = Guid.CreateVersion7();
        for (var i = 0; i < 3; i++)
        {
            await WriteAsync(organization, "user.update");
        }

        await SuperuserAsync(tamper, organization);

        Assert.Equal((broken, problem), Assert.Single(await VerifyAsync(organization.ToString())));
    }

    [Fact]
    [Trait("FR", "FR-AUD-002")]
    [Trait("AS", "AS-AUD-03")]
    public async Task A_rewritten_record_with_a_recomputed_hash_breaks_the_link_to_the_next_one()
    {
        var organization = Guid.CreateVersion7();
        for (var i = 0; i < 3; i++)
        {
            await WriteAsync(organization, "user.update");
        }

        await SuperuserAsync("UPDATE audit.audit_events SET action = 'user.view' WHERE scope_key = @s AND seq = 2", organization);
        await SuperuserAsync("UPDATE audit.audit_events e SET hash = audit.event_hash(e) WHERE scope_key = @s AND seq = 2", organization);

        Assert.Equal((3L, "link"), Assert.Single(await VerifyAsync(organization.ToString())));
    }

    [Theory]
    [Trait("FR", "FR-AUD-002")]
    [Trait("AS", "AS-AUD-04")]
    [Trait("Category", "Isolation")]
    [InlineData("UPDATE audit.audit_events SET action = 'x'")]
    [InlineData("DELETE FROM audit.audit_events")]
    [InlineData("TRUNCATE audit.audit_events")]
    [InlineData("INSERT INTO audit.audit_events (id, scope_key, seq, occurred_at, actor_type, action, outcome, correlation_id, data_jsonb, prev_hash, hash) VALUES (gen_random_uuid(), 'platform', 999999, now(), 'user', 'x', 'success', 'c', '{}', '\\x00', '\\x00')")]
    [InlineData("UPDATE audit.chain_heads SET last_seq = 0")]
    [InlineData("DELETE FROM audit.chain_heads")]
    public async Task The_application_role_cannot_write_or_rewrite_the_audit_trail(string sql)
    {
        var organization = Guid.CreateVersion7();
        await WriteAsync(organization, "user.update");

        foreach (var role in new[] { null, "synvro_platform" })
        {
            await using var connection = await pg.App.OpenConnectionAsync();
            await using var tx = await connection.BeginTransactionAsync();
            await SetOrganizationAsync(connection, tx, organization);
            if (role is not null)
            {
                await using var enter = new NpgsqlCommand("SET LOCAL ROLE synvro_platform", connection, tx);
                await enter.ExecuteNonQueryAsync();
            }

            await using var command = new NpgsqlCommand(sql, connection, tx);
            var refused = await Assert.ThrowsAsync<PostgresException>(() => command.ExecuteNonQueryAsync());
            Assert.Equal(PostgresErrorCodes.InsufficientPrivilege, refused.SqlState);
        }
    }

    [Fact]
    [Trait("FR", "FR-AUD-001")]
    [Trait("Category", "Isolation")]
    public async Task An_organization_reads_only_its_own_records_and_nothing_without_a_context()
    {
        Guid mine = Guid.CreateVersion7(), theirs = Guid.CreateVersion7();
        await WriteAsync(mine, "user.update");
        await WriteAsync(theirs, "user.update");

        async Task<List<string>> VisibleAsync(Guid? organization, string table)
        {
            await using var connection = await pg.App.OpenConnectionAsync();
            await using var tx = await connection.BeginTransactionAsync();
            if (organization is { } id)
            {
                await SetOrganizationAsync(connection, tx, id);
            }

            await using var command = new NpgsqlCommand($"SELECT DISTINCT scope_key FROM audit.{table}", connection, tx);
            var scopes = new List<string>();
            await using var r = await command.ExecuteReaderAsync();
            while (await r.ReadAsync())
            {
                scopes.Add(r.GetString(0));
            }

            return scopes;
        }

        foreach (var table in new[] { "audit_events", "chain_heads" })
        {
            Assert.Equal([mine.ToString()], await VisibleAsync(mine, table));
            Assert.Empty(await VisibleAsync(null, table));
        }
    }

    [Fact]
    [Trait("FR", "FR-AUD-002")]
    [Trait("Category", "Isolation")]
    public async Task The_partitions_are_closed_to_the_application_role_too()
    {
        await WriteAsync(Guid.CreateVersion7(), "user.update");
        string partition;
        await using (var connection = await pg.Migrator.OpenConnectionAsync())
        await using (var find = new NpgsqlCommand("SELECT tableoid::regclass::text FROM audit.audit_events ORDER BY occurred_at DESC LIMIT 1", connection))
        {
            partition = (string)(await find.ExecuteScalarAsync())!;
        }

        Assert.NotEqual("audit.audit_events", partition); // monthly partitions (ADR-010)
        await using var app = await pg.App.OpenConnectionAsync();
        await using var read = new NpgsqlCommand($"SELECT count(*) FROM {partition}", app);
        Assert.Equal(PostgresErrorCodes.InsufficientPrivilege, (await Assert.ThrowsAsync<PostgresException>(() => read.ExecuteScalarAsync())).SqlState);
    }
}
