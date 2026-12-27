using Microsoft.Extensions.Logging.Abstractions;
using Npgsql;
using Synvro.BuildingBlocks.Infrastructure.Persistence;

namespace Synvro.Isolation.Tests;

/// <summary>
/// Finished outbox rows and ended sessions are deleted after their period (FR-FND-010; owner, 2026-12-20: 30 days), and the database lets the retention identity delete nothing else. The
/// run covers every organization of the shared database.
/// </summary>
[Collection("postgres")]
[Trait("Category", "Isolation")]
public sealed class OperationalRetentionTests(PostgresFixture pg)
{
    private async Task ExecAsync(string sql, params (string, object)[] parameters)
    {
        await using var command = pg.Migrator.CreateCommand(sql);
        foreach (var (name, value) in parameters)
        {
            command.Parameters.AddWithValue(name, value);
        }

        await command.ExecuteNonQueryAsync();
    }

    private async Task<bool> ExistsAsync(string table, Guid id)
    {
        await using var command = pg.Migrator.CreateCommand($"SELECT EXISTS (SELECT 1 FROM {table} WHERE id = @id)");
        command.Parameters.AddWithValue("id", id);
        return (bool)(await command.ExecuteScalarAsync())!;
    }

    private NpgsqlDataSource RetentionRole() => NpgsqlDataSource.Create(
        new NpgsqlConnectionStringBuilder(pg.AppConnectionString) { Username = "synvro_retention", Password = PostgresFixture.RetentionPassword, Pooling = false }.ConnectionString);

    private async Task<Guid> HeldOrganizationAsync()
    {
        var id = Guid.CreateVersion7();
        var slug = "held-" + id.ToString("N")[^12..];
        await ExecAsync("INSERT INTO organizations.organizations (id, slug, name, status, primary_hostname, issuer, legal_hold_reason) VALUES (@id, @slug, 'Held', 'Active', @host, 'https://' || @host || '/', 'case 7')", ("id", id), ("slug", slug), ("host", slug + ".auth.localhost"));
        return id;
    }

    private async Task<Guid> MessageAsync(int ageDays, string state = "Dispatched", string type = "test.retention", Guid? organization = null)
    {
        var id = Guid.CreateVersion7();
        await ExecAsync(
            "INSERT INTO core.outbox_messages (id, organization_id, type, payload, correlation_id, state, created_at) VALUES (@id, @o, @t, '{\"action\":\"user.update\",\"actor\":{\"type\":\"system\"}}', 'corr-r', @s, now() - make_interval(days => @age))",
            ("id", id), ("o", organization ?? Guid.CreateVersion7()), ("t", type), ("s", state), ("age", ageDays));
        return id;
    }

    private async Task<Guid> SessionAsync(int? revokedDaysAgo, int expiredDaysAgo, Guid? organization = null)
    {
        var id = Guid.CreateVersion7();
        await ExecAsync(
            "INSERT INTO sessions.sessions (id, organization_id, user_id, token_hash, created_at, auth_time, last_seen_at, absolute_expires_at, revoked_at) VALUES (@id, @o, @u, sha256(convert_to(@id::text, 'UTF8')), now(), now(), now(), now() - make_interval(days => @exp), CASE WHEN @rev < 0 THEN NULL ELSE now() - make_interval(days => @rev) END)",
            ("id", id), ("o", organization ?? Guid.CreateVersion7()), ("u", Guid.CreateVersion7()), ("exp", expiredDaysAgo), ("rev", revokedDaysAgo ?? -1));
        return id;
    }

    private async Task<OperationalPruneResult> RunAsync(int batchSize = 5000)
    {
        await using var source = RetentionRole();
        return await new OperationalRetention(source, new OperationalRetentionOptions(), TimeProvider.System, NullLogger<OperationalRetention>.Instance, batchSize).RunAsync(default);
    }

    [Fact]
    [Trait("FR", "FR-API-003")]
    [Trait("AS", "AS-API-04")]
    public async Task Idempotency_records_past_their_24_hours_are_deleted_and_a_held_organization_keeps_them()
    {
        var held = await HeldOrganizationAsync();
        var organization = Guid.CreateVersion7();
        async Task KeyAsync(Guid owner, string key, int hours) => await ExecAsync(
            "INSERT INTO core.idempotency_keys (organization_id, key, request_hash, response_type, response, created_at) VALUES (@o, @k, 'h', 't', '{}'::jsonb, now() - make_interval(hours => @h))",
            ("o", owner), ("k", key), ("h", hours));
        await KeyAsync(organization, "expired", 25);
        await KeyAsync(organization, "current", 23);
        await KeyAsync(held, "expired-held", 25);

        var result = await RunAsync(batchSize: 1);

        Assert.True(result.IdempotencyKeys >= 1);
        Assert.Equal(["current"], await KeysAsync(organization));
        Assert.Equal(["expired-held"], await KeysAsync(held));
    }

    private async Task<List<string>> KeysAsync(Guid organization)
    {
        await using var c = await pg.Migrator.OpenConnectionAsync();
        await using var command = new NpgsqlCommand("SELECT key FROM core.idempotency_keys WHERE organization_id = @o ORDER BY key", c);
        command.Parameters.AddWithValue("o", organization);
        await using var reader = await command.ExecuteReaderAsync();
        var keys = new List<string>();
        while (await reader.ReadAsync())
        {
            keys.Add(reader.GetString(0));
        }

        return keys;
    }

    [Fact]
    [Trait("FR", "FR-FND-010")]
    [Trait("AS", "AS-FND-18")]
    public async Task Finished_messages_past_the_period_are_deleted_and_everything_else_stays()
    {
        var held = await HeldOrganizationAsync();
        var oldDelivered = await MessageAsync(31);
        var oldDiscarded = await MessageAsync(31, "Discarded");
        var recent = await MessageAsync(29);
        var pending = await MessageAsync(31, "Pending");
        var dead = await MessageAsync(31, "DeadLettered");
        var underHold = await MessageAsync(31, organization: held);
        var audited = await MessageAsync(31, type: "audit.recorded"); // the trigger copied it to the audit store
        var unaudited = await MessageAsync(31, type: "audit.old"); // then made to look like a record from before the store existed
        await ExecAsync("UPDATE core.outbox_messages SET type = 'audit.recorded' WHERE id = @id", ("id", unaudited));

        await RunAsync(batchSize: 1);

        Assert.False(await ExistsAsync("core.outbox_messages", oldDelivered));
        Assert.False(await ExistsAsync("core.outbox_messages", oldDiscarded));
        Assert.False(await ExistsAsync("core.outbox_messages", audited));
        Assert.True(await ExistsAsync("audit.audit_events", audited));
        foreach (var kept in new[] { recent, pending, dead, underHold, unaudited })
        {
            Assert.True(await ExistsAsync("core.outbox_messages", kept), kept.ToString());
        }
    }

    [Fact]
    [Trait("FR", "FR-FND-010")]
    [Trait("AS", "AS-SES-32")]
    public async Task Sessions_that_ended_before_the_period_are_deleted_and_live_recent_and_held_ones_stay()
    {
        var held = await HeldOrganizationAsync();
        var revoked = await SessionAsync(31, expiredDaysAgo: 0);
        var expired = await SessionAsync(null, expiredDaysAgo: 31);
        var live = await SessionAsync(null, expiredDaysAgo: -1);
        var recent = await SessionAsync(29, expiredDaysAgo: 29);
        var underHold = await SessionAsync(31, expiredDaysAgo: 31, organization: held);

        await RunAsync(batchSize: 1);

        Assert.False(await ExistsAsync("sessions.sessions", revoked));
        Assert.False(await ExistsAsync("sessions.sessions", expired));
        Assert.True(await ExistsAsync("sessions.sessions", live));
        Assert.True(await ExistsAsync("sessions.sessions", recent));
        Assert.True(await ExistsAsync("sessions.sessions", underHold));
    }

    [Fact]
    [Trait("FR", "FR-FND-010")]
    [Trait("AS", "AS-FND-18")]
    public async Task The_retention_identity_cannot_delete_or_read_more_than_the_job_needs()
    {
        var pending = await MessageAsync(31, "Pending");
        var live = await SessionAsync(null, expiredDaysAgo: -1);
        await using var source = RetentionRole();

        foreach (var (table, id) in new[] { ("core.outbox_messages", pending), ("sessions.sessions", live) })
        {
            await using var delete = source.CreateCommand($"DELETE FROM {table} WHERE id = @id");
            delete.Parameters.AddWithValue("id", id);
            Assert.Equal(0, await delete.ExecuteNonQueryAsync());
        }

        foreach (var sql in new[] { "SELECT payload FROM core.outbox_messages LIMIT 1", "SELECT token_hash FROM sessions.sessions LIMIT 1", "SELECT 1 FROM organizations.organizations LIMIT 1" })
        {
            await using var read = source.CreateCommand(sql);
            var refused = await Assert.ThrowsAsync<PostgresException>(() => read.ExecuteScalarAsync());
            Assert.Equal(PostgresErrorCodes.InsufficientPrivilege, refused.SqlState);
        }
    }
}
