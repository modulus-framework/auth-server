using System.Net;
using Npgsql;
using Synvro.BuildingBlocks.Application.Commands;
using Synvro.BuildingBlocks.Application.Events;
using Synvro.BuildingBlocks.Infrastructure.Http;
using Synvro.BuildingBlocks.Infrastructure.Migrations;
using Synvro.BuildingBlocks.Infrastructure.Persistence;
using Synvro.BuildingBlocks.Organizations;
using Synvro.Modules.Audit.Infrastructure;

namespace Synvro.Isolation.Tests;

/// <summary>
/// The client's IP address in the audit trail (FR-AUD-001; owner decision 2026-11-26, spec 015 section 9): kept apart from the chain, which holds only a digest of the address and a
/// random value of that record. The address can be erased (ADR-018) and the chain still verifies; a changed address is found while it is kept.
/// </summary>
[Collection("postgres")]
public sealed class AuditAddressTests(PostgresFixture pg)
{
    private const string Address = "203.0.113.77";

    private sealed record Ctx(OrganizationId OrganizationId, string Slug, Uri Issuer) : IOrganizationContext;

    private sealed class Accessor(Guid organization) : IOrganizationContextAccessor
    {
        public IOrganizationContext? Current => new Ctx(new OrganizationId(organization), "x", new Uri("https://x.auth.localhost/"));
    }

    private async Task WriteAsync(Guid organization, string? address, int records = 1)
    {
        using var client = ClientAddress.Use(address is null ? null : IPAddress.Parse(address));
        await using var uow = new NpgsqlUnitOfWork(pg.App, new Accessor(organization));
        await uow.BeginAsync(default);
        for (var i = 0; i < records; i++)
        {
            await new OutboxAuditWriter(uow).WriteAsync(new AuditRecord("user.update", new OrganizationId(organization), new EventActor("user", Guid.CreateVersion7()), "corr-address", DateTimeOffset.UtcNow), default);
        }

        await uow.CommitAsync(default);
    }

    private static async Task<T?> ScalarAsync<T>(NpgsqlDataSource source, string sql, Guid organization)
    {
        await using var command = source.CreateCommand(sql);
        command.Parameters.AddWithValue("o", organization);
        var value = await command.ExecuteScalarAsync();
        return value is null or DBNull ? default : (T)value;
    }

    private Task<long> CountAsync(string sql, Guid organization) => ScalarAsync<long>(pg.Migrator, sql, organization)!;

    private Task<string?> ProblemsAsync(Guid organization) =>
        ScalarAsync<string>(pg.Migrator, "SELECT string_agg(broken_seq || ' ' || problem, ', ') FROM audit.verify_chain(@o::text)", organization);

    private Task<int> ChangeAsync(string sql, Guid organization) => ExecuteAsync(pg.Migrator, sql, organization);

    private static async Task<int> ExecuteAsync(NpgsqlDataSource source, string sql, Guid organization)
    {
        await using var command = source.CreateCommand(sql);
        command.Parameters.AddWithValue("o", organization);
        return await command.ExecuteNonQueryAsync();
    }

    [Fact]
    [Trait("FR", "FR-AUD-001")]
    [Trait("AS", "AS-AUD-01")]
    public async Task The_address_is_stored_apart_and_the_chain_holds_a_digest_of_it_with_a_random_value_per_record()
    {
        var organization = Guid.CreateVersion7();

        await WriteAsync(organization, Address, records: 2);

        Assert.Equal(2, await CountAsync("SELECT count(*) FROM audit.audit_events e JOIN audit.event_addresses a ON a.event_id = e.id WHERE e.organization_id = @o AND host(a.ip) = '" + Address + "' AND length(a.salt) = 32 AND e.ip IS NULL AND e.hash_version = 2 AND e.ip_digest = sha256(a.salt || convert_to(host(a.ip), 'UTF8'))", organization));
        // The same address gives different digests: without the record's random value the digest says nothing, even to someone who tries every address.
        Assert.Equal(2, await CountAsync("SELECT count(DISTINCT ip_digest) FROM audit.audit_events WHERE organization_id = @o", organization));
        // No copy anywhere else: the outbox is never pruned, so an address there could not be erased.
        Assert.Equal(0, await CountAsync("SELECT count(*) FROM core.outbox_messages WHERE organization_id = @o AND position('" + Address + "' in payload::text) > 0", organization));
        Assert.Equal(0, await CountAsync("SELECT count(*) FROM audit.audit_events WHERE organization_id = @o AND position('" + Address + "' in audit_events::text) > 0", organization));
        Assert.Null(await ProblemsAsync(organization));
    }

    [Fact]
    [Trait("FR", "FR-AUD-001")]
    public async Task A_change_without_a_client_has_no_address_and_a_pooled_connection_keeps_none()
    {
        var organization = Guid.CreateVersion7();

        await WriteAsync(organization, Address);
        for (var i = 0; i < 10; i++)
        {
            await WriteAsync(organization, null);
        }

        Assert.Equal(1, await CountAsync("SELECT count(*) FROM audit.event_addresses WHERE organization_id = @o", organization));
        Assert.Equal(10, await CountAsync("SELECT count(*) FROM audit.audit_events WHERE organization_id = @o AND ip_digest IS NULL", organization));
        Assert.Null(await ProblemsAsync(organization));
    }

    [Theory]
    [Trait("FR", "FR-AUD-001")]
    [InlineData("::ffff:203.0.113.7", "203.0.113.7")]
    [InlineData("fe80::1%3", "fe80::1")]
    [InlineData("2001:db8::7", "2001:db8::7")]
    public async Task An_address_has_one_spelling(string given, string stored)
    {
        var organization = Guid.CreateVersion7();

        await WriteAsync(organization, given);

        Assert.Equal(stored, await ScalarAsync<string>(pg.Migrator, "SELECT host(ip) FROM audit.event_addresses WHERE organization_id = @o", organization));
        Assert.Null(await ProblemsAsync(organization));
    }

    [Fact]
    [Trait("FR", "FR-AUD-002")]
    [Trait("AS", "AS-AUD-03")]
    public async Task A_changed_address_is_found_and_so_is_a_changed_digest()
    {
        var organization = Guid.CreateVersion7();
        await WriteAsync(organization, Address);

        await ChangeAsync("UPDATE audit.event_addresses SET ip = '198.51.100.1' WHERE organization_id = @o", organization);
        Assert.Equal("1 address", await ProblemsAsync(organization));

        // Rewriting the digest to fit the new address breaks the record's own hash.
        await ChangeAsync("UPDATE audit.audit_events e SET ip_digest = sha256(a.salt || convert_to(host(a.ip), 'UTF8')) FROM audit.event_addresses a WHERE a.event_id = e.id AND e.organization_id = @o", organization);
        Assert.Equal("1 hash", await ProblemsAsync(organization));
    }

    [Fact]
    [Trait("FR", "FR-AUD-001")]
    public async Task An_address_given_to_a_record_that_had_none_is_found()
    {
        var organization = Guid.CreateVersion7();
        await WriteAsync(organization, null);

        await ChangeAsync("INSERT INTO audit.event_addresses (event_id, scope_key, organization_id, occurred_at, ip, salt) SELECT id, scope_key, organization_id, occurred_at, '198.51.100.1', decode(repeat('01', 32), 'hex') FROM audit.audit_events WHERE organization_id = @o", organization);

        Assert.Equal("1 address", await ProblemsAsync(organization));
    }

    [Fact]
    [Trait("FR", "FR-AUD-002")]
    [Trait("AS", "AS-AUD-04")]
    public async Task Only_the_retention_role_can_erase_an_address_and_the_chain_still_verifies()
    {
        var organization = Guid.CreateVersion7();
        await WriteAsync(organization, Address, records: 2);

        foreach (var sql in new[] { "DELETE FROM audit.event_addresses WHERE organization_id = @o", "UPDATE audit.event_addresses SET ip = '198.51.100.1' WHERE organization_id = @o", "INSERT INTO audit.event_addresses (event_id, scope_key, organization_id, occurred_at, ip, salt) VALUES (gen_random_uuid(), 'x', @o, now(), '198.51.100.1', decode(repeat('01', 32), 'hex'))" })
        {
            var refused = await Assert.ThrowsAsync<PostgresException>(async () =>
            {
                await using var connection = await pg.App.OpenConnectionAsync();
                await using var tx = await connection.BeginTransactionAsync();
                await using var command = new NpgsqlCommand("SELECT set_config('app.organization_id', @o::text, true); " + sql, connection, tx);
                command.Parameters.AddWithValue("o", organization);
                await command.ExecuteNonQueryAsync();
            });
            Assert.Equal(PostgresErrorCodes.InsufficientPrivilege, refused.SqlState);
        }

        var retention = new NpgsqlConnectionStringBuilder(pg.AppConnectionString) { Username = "synvro_retention", Password = PostgresFixture.RetentionPassword, Pooling = false };
        await using var source = NpgsqlDataSource.Create(retention.ConnectionString);
        Assert.Equal(2, await ExecuteAsync(source, "DELETE FROM audit.event_addresses WHERE organization_id = @o", organization));

        Assert.Equal(0, await CountAsync("SELECT count(*) FROM audit.event_addresses WHERE organization_id = @o", organization));
        Assert.Null(await ProblemsAsync(organization));
    }

    [Fact]
    [Trait("FR", "FR-AUD-001")]
    public async Task An_organization_reads_only_its_own_addresses()
    {
        Guid mine = Guid.CreateVersion7(), other = Guid.CreateVersion7();
        await WriteAsync(mine, Address);
        await WriteAsync(other, Address);

        await using var connection = await pg.App.OpenConnectionAsync();
        await using var tx = await connection.BeginTransactionAsync();
        await using (var set = new NpgsqlCommand("SELECT set_config('app.organization_id', @o::text, true)", connection, tx))
        {
            set.Parameters.AddWithValue("o", mine);
            await set.ExecuteScalarAsync();
        }

        await using var read = new NpgsqlCommand("SELECT string_agg(DISTINCT organization_id::text, ',') FROM audit.event_addresses", connection, tx);
        Assert.Equal(mine.ToString(), await read.ExecuteScalarAsync());
    }

    /// <summary>Records stored before addresses were captured keep verifying: their hash is the one they were written with.</summary>
    [Fact]
    [Trait("FR", "FR-AUD-002")]
    public async Task A_chain_started_before_addresses_were_stored_still_verifies_after_the_upgrade()
    {
        var name = "audit_upgrade_" + Guid.NewGuid().ToString("N")[..10];
        await using (var create = pg.Migrator.CreateCommand($"CREATE DATABASE {name}"))
        {
            await create.ExecuteNonQueryAsync();
        }

        var admin = new NpgsqlConnectionStringBuilder(pg.AdminConnectionString) { Database = name, Pooling = false }.ConnectionString;
        await new MigrationRunner(admin, [CoreMigrations.Source, new Until(AuditMigrations.Source, "0003")]).ApplyAsync(default);
        await using var source = NpgsqlDataSource.Create(admin);
        var organization = Guid.CreateVersion7();
        const string Insert = "INSERT INTO core.outbox_messages (id, organization_id, type, payload, correlation_id, created_at) VALUES (gen_random_uuid(), @o, 'audit.recorded', '{\"action\":\"user.update\",\"actor\":{\"Type\":\"system\"}}', 'corr-up', now())";
        await ExecuteAsync(source, Insert, organization);

        // Organizations first, as the migrator runs them: later audit migrations use its rule against new data during an erasure.
        await new MigrationRunner(admin, [CoreMigrations.Source, Synvro.Modules.OrganizationTenancy.Infrastructure.OrganizationTenancyMigrations.Source, AuditMigrations.Source]).ApplyAsync(default);
        await ExecuteAsync(source, Insert, organization);

        Assert.Equal("1,2", await ScalarAsync<string>(source, "SELECT string_agg(hash_version::text, ',' ORDER BY seq) FROM audit.audit_events WHERE organization_id = @o", organization));
        Assert.Null(await ScalarAsync<string>(source, "SELECT string_agg(broken_seq || ' ' || problem, ', ') FROM audit.verify_chain(@o::text)", organization));
    }

    private sealed class Until(IMigrationSource inner, string number) : IMigrationSource
    {
        public string Name => inner.Name;

        public IReadOnlyList<SqlMigration> GetMigrations() => [.. inner.GetMigrations().TakeWhile(m => !m.Id.Contains(number, StringComparison.Ordinal))];
    }
}
