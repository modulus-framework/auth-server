using System.Text.Json;
using Microsoft.Extensions.Logging.Abstractions;
using Npgsql;
using Synvro.BuildingBlocks.Application;
using Synvro.BuildingBlocks.Application.Commands;
using Synvro.BuildingBlocks.Infrastructure.Persistence;
using Synvro.BuildingBlocks.Organizations;
using Synvro.Modules.Audit.Application;
using Synvro.Modules.Audit.Contracts;
using Synvro.Modules.Audit.Infrastructure;

namespace Synvro.Isolation.Tests;

/// <summary>
/// Retention of audit records and security events (FR-AUD-004, AS-AUD-06; decided by the owner 2026-12-25): kept until the organization sets a period of at least a year, never under
/// either legal hold, and the chain still verifies after its oldest records are gone. Real PostgreSQL; the job signs in as synvro_retention.
/// </summary>
[Collection("postgres")]
[Trait("Category", "Isolation")]
public sealed class AuditRetentionTests(PostgresFixture pg)
{
    private sealed record Ctx(OrganizationId OrganizationId, string Slug, Uri Issuer) : IOrganizationContext;

    private sealed record Accessor(Guid Organization) : IOrganizationContextAccessor
    {
        public IOrganizationContext? Current => new Ctx(new OrganizationId(Organization), "r", new Uri("https://r.auth.localhost/"));
    }

    private NpgsqlDataSource Retention() => NpgsqlDataSource.Create(
        new NpgsqlConnectionStringBuilder(pg.AppConnectionString) { Username = "synvro_retention", Password = PostgresFixture.RetentionPassword, Pooling = false }.ConnectionString);

    private async Task<long> RunJobAsync()
    {
        await using var retention = Retention();
        return await new AuditRetention(retention, batch: 2).RunAsync(default);
    }

    private async Task RecordAsync(Guid organization, int daysAgo)
    {
        await using var uow = new NpgsqlUnitOfWork(pg.App, new Accessor(organization));
        await uow.BeginAsync(default);
        var payload = JsonSerializer.Serialize(new { action = "user.create", actor = new { Type = "user", Id = Guid.CreateVersion7() }, target = new { Type = "user", Id = "u" } });
        await AuditOutbox.InsertAsync(uow.Connection, uow.Transaction, AuditOutbox.Recorded, organization, payload, "corr-r", DateTimeOffset.UtcNow.AddDays(-daysAgo), default);
        await uow.CommitAsync(default);
    }

    private async Task<Guid> OrganizationWithRecordsAsync(params int[] daysAgo)
    {
        var organization = Guid.CreateVersion7();
        foreach (var days in daysAgo)
        {
            await RecordAsync(organization, days);
        }

        return organization;
    }

    private async Task<T> InOrganizationAsync<T>(Guid organization, Func<PostgresAuditRetentionStore, Task<T>> work)
    {
        await using var uow = new NpgsqlUnitOfWork(pg.App, new Accessor(organization));
        await uow.BeginAsync(default);
        var result = await work(new PostgresAuditRetentionStore(uow));
        await uow.CommitAsync(default);
        return result;
    }

    private Task<bool> SetAsync(Guid organization, int? auditDays, int? securityDays = null, bool hold = false, int version = 0) =>
        InOrganizationAsync(organization, s => s.SaveAsync(organization, new RetentionSettings(auditDays, securityDays, hold, hold ? "litigation" : null), version, DateTimeOffset.UtcNow, default));

    private async Task<string> ScalarAsync(string sql, Guid organization)
    {
        await using var command = pg.Migrator.CreateCommand(sql);
        command.Parameters.AddWithValue("o", organization);
        return (await command.ExecuteScalarAsync())?.ToString() ?? string.Empty;
    }

    // The job's own record of what it did is not one of the records written by a test.
    private Task<string> RecordsAsync(Guid organization) => ScalarAsync("SELECT count(*) FROM audit.audit_events WHERE organization_id = @o AND action = 'user.create'", organization);

    private Task<string> BrokenAsync(Guid organization) => ScalarAsync("SELECT coalesce(string_agg(broken_seq || ' ' || problem, ','), '') FROM audit.verify_chain(@o::text)", organization);

    [Fact]
    [Trait("FR", "FR-AUD-004")]
    [Trait("AS", "AS-AUD-06")]
    public async Task Only_records_past_the_period_of_an_organization_that_set_one_are_deleted_and_its_chain_still_verifies()
    {
        var organization = await OrganizationWithRecordsAsync(500, 450, 400, 30, 1);
        var other = await OrganizationWithRecordsAsync(500, 1);
        Assert.True(await SetAsync(organization, 365));

        var folder = Directory.CreateTempSubdirectory("synvro-retention-").FullName;
        await new AuditAnchorExporter(pg.App, new AuditAnchorOptions(folder), TimeProvider.System, NullLogger<AuditAnchorExporter>.Instance).ExportAsync(default);
        Assert.True(await RunJobAsync() >= 3);
        await RecordAsync(organization, 0);

        Assert.Equal("3", await RecordsAsync(organization));
        Assert.Equal("2", await RecordsAsync(other));
        Assert.Equal(string.Empty, await BrokenAsync(organization));
        Assert.Equal("True", await ScalarAsync("SELECT count(*) > 0 FROM audit.audit_events WHERE organization_id = @o AND action = 'audit.retention.apply' AND actor_type = 'system'", organization));
        // Anchors taken before the records went do not count against what is left.
        using var metrics = new AuditMetrics();
        var report = await new AuditIntegrityCheck(pg.App, new AuditAnchorOptions(folder), metrics, TimeProvider.System, NullLogger<AuditIntegrityCheck>.Instance).RunAsync(default);
        Assert.Equal(AuditCheckOutcome.Passed, report.Chains[organization.ToString()]);
    }

    [Fact]
    [Trait("FR", "FR-AUD-004")]
    public async Task Nothing_goes_without_a_period_and_an_old_record_behind_a_newer_one_waits_for_it()
    {
        var none = await OrganizationWithRecordsAsync(900);
        var organization = await OrganizationWithRecordsAsync(400, 1, 500);
        Assert.True(await SetAsync(organization, 365));

        await RunJobAsync();

        Assert.Equal("1", await RecordsAsync(none));
        Assert.Equal("2", await RecordsAsync(organization)); // deleting goes from the start of the chain only
        Assert.Equal(string.Empty, await BrokenAsync(organization));
    }

    [Theory]
    [Trait("FR", "FR-AUD-004")]
    [Trait("AS", "AS-AUD-06")]
    [InlineData("organization")]
    [InlineData("platform")]
    public async Task Neither_legal_hold_lets_anything_go(string holder)
    {
        var organization = await OrganizationWithRecordsAsync(500, 450);
        await ScalarAsync(
            "INSERT INTO audit.security_events (organization_id, occurred_at, type, severity, data_jsonb) VALUES (@o, now() - interval '500 days', 'key_revoked', 'high', '{}')", organization);
        await ScalarAsync(
            "INSERT INTO audit.event_addresses (event_id, scope_key, organization_id, occurred_at, ip, salt) VALUES (gen_random_uuid(), @o::text, @o, now() - interval '500 days', '192.0.2.1', sha256('s'))",
            organization);
        Assert.True(await SetAsync(organization, 365, 365, hold: holder == "organization"));
        if (holder == "platform")
        {
            await ScalarAsync(
                "INSERT INTO organizations.organizations (id, slug, name, status, primary_hostname, issuer, legal_hold_reason) VALUES (@o, 'h-' || left(@o::text, 8) || right(@o::text, 8), 'Held', 'Active', @o::text || '.test', 'https://' || @o::text || '.test/', 'order')",
                organization);
        }

        await RunJobAsync();
        await using (var retention = Retention())
        await using (var addresses = retention.CreateCommand("DELETE FROM audit.event_addresses WHERE organization_id = @o"))
        {
            addresses.Parameters.AddWithValue("o", organization);
            Assert.Equal(0, await addresses.ExecuteNonQueryAsync());
        }

        Assert.Equal("2", await RecordsAsync(organization));
        Assert.Equal("1", await ScalarAsync("SELECT count(*) FROM audit.security_events WHERE organization_id = @o", organization));
    }

    [Fact]
    [Trait("FR", "FR-AUD-004")]
    public async Task Security_events_go_by_their_own_period()
    {
        var organization = Guid.CreateVersion7();
        foreach (var days in new[] { 500, 1 })
        {
            await ScalarAsync(
                $"INSERT INTO audit.security_events (organization_id, occurred_at, type, severity, data_jsonb) VALUES (@o, now() - interval '{days} days', 'key_revoked', 'high', '{{}}')", organization);
        }

        Assert.True(await SetAsync(organization, null, 365));
        await RunJobAsync();

        Assert.Equal("1", await ScalarAsync("SELECT count(*) FROM audit.security_events WHERE organization_id = @o", organization));
    }

    [Fact]
    [Trait("FR", "FR-AUD-004")]
    public async Task A_chain_that_does_not_verify_keeps_everything_and_the_job_says_so()
    {
        var organization = await OrganizationWithRecordsAsync(500, 450, 1);
        await ScalarAsync("UPDATE audit.audit_events SET action = 'changed.after' WHERE organization_id = @o AND seq = 1", organization);
        Assert.True(await SetAsync(organization, 365));

        await RunJobAsync();

        Assert.Equal("3", await ScalarAsync("SELECT count(*) FROM audit.audit_events WHERE organization_id = @o", organization));
    }

    [Fact]
    [Trait("FR", "FR-AUD-004")]
    public async Task The_database_holds_the_floor_and_the_version_and_the_job_may_not_delete_for_itself()
    {
        var organization = Guid.CreateVersion7();
        await Assert.ThrowsAsync<PostgresException>(() => SetAsync(organization, 364));
        Assert.True(await SetAsync(organization, 365));
        Assert.False(await SetAsync(organization, 400)); // the version read is gone
        Assert.True(await SetAsync(organization, 400, version: 1));

        await using var retention = Retention();
        await using var delete = retention.CreateCommand("DELETE FROM audit.audit_events");
        await Assert.ThrowsAsync<PostgresException>(() => delete.ExecuteNonQueryAsync());
    }
}
