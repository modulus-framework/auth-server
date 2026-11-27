using System.Net;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Options;
using Npgsql;
using Synvro.BuildingBlocks.Application.Commands;
using Synvro.BuildingBlocks.Application.Events;
using Synvro.BuildingBlocks.Infrastructure.Configuration;
using Synvro.BuildingBlocks.Infrastructure.Http;
using Synvro.BuildingBlocks.Infrastructure.Metrics;
using Synvro.BuildingBlocks.Infrastructure.Persistence;
using Synvro.BuildingBlocks.Organizations;
using Synvro.Modules.Audit.Infrastructure;

namespace Synvro.Isolation.Tests;

/// <summary>
/// Client addresses are deleted when their period ends (FR-AUD-001; decided 2026-11-27, spec 015 section 9: 90 days, one platform-wide setting from 30 to 365). The record stays and its
/// chain still verifies. The run covers every organization of the shared database.
/// </summary>
[Collection("postgres")]
[Trait("Category", "Isolation")]
public sealed class ClientAddressRetentionTests(PostgresFixture pg)
{
    private sealed record Ctx(OrganizationId OrganizationId, string Slug, Uri Issuer) : IOrganizationContext;

    private sealed record Accessor(Guid Organization) : IOrganizationContextAccessor
    {
        public IOrganizationContext? Current => new Ctx(new OrganizationId(Organization), "r", new Uri("https://r.auth.localhost/"));
    }

    private async Task<Guid> RecordsAsync(params double[] ageInDays)
    {
        var organization = Guid.CreateVersion7();
        using var client = ClientAddress.Use(IPAddress.Parse("203.0.113.90"));
        foreach (var age in ageInDays)
        {
            await using var uow = new NpgsqlUnitOfWork(pg.App, new Accessor(organization));
            await uow.BeginAsync(default);
            await new OutboxAuditWriter(uow).WriteAsync(
                new AuditRecord("user.update", new OrganizationId(organization), new EventActor("user", Guid.CreateVersion7()), "corr-r", DateTimeOffset.UtcNow.AddDays(-age)), default);
            await uow.CommitAsync(default);
        }

        return organization;
    }

    private async Task<T?> ScalarAsync<T>(string sql, Guid organization)
    {
        await using var command = pg.Migrator.CreateCommand(sql);
        command.Parameters.AddWithValue("o", organization);
        var value = await command.ExecuteScalarAsync();
        return value is null or DBNull ? default : (T)value;
    }

    /// <summary>The ages, in whole days, of the records that still have an address.</summary>
    private async Task<string?> KeptAgesAsync(Guid organization) => await ScalarAsync<string>(
        "SELECT string_agg(round(extract(epoch FROM now() - occurred_at) / 86400)::text, ',' ORDER BY occurred_at DESC) FROM audit.event_addresses WHERE organization_id = @o", organization);

    private Task<string?> ProblemsAsync(Guid organization) =>
        ScalarAsync<string>("SELECT string_agg(broken_seq || ' ' || problem, ', ') FROM audit.verify_chain(@o::text)", organization);

    private NpgsqlDataSource RetentionRole() => NpgsqlDataSource.Create(
        new NpgsqlConnectionStringBuilder(pg.AppConnectionString) { Username = "synvro_retention", Password = PostgresFixture.RetentionPassword, Pooling = false }.ConnectionString);

    private static async Task<long> RunAsync(NpgsqlDataSource source, AuditMetrics metrics, int? days = null, int batchSize = 5000)
    {
        var options = new ClientAddressRetentionOptions();
        if (days is { } configured)
        {
            options.RetentionDays = configured;
        }

        return await new ClientAddressRetention(source, options, metrics, TimeProvider.System, NullLogger<ClientAddressRetention>.Instance, batchSize).RunAsync(default);
    }

    [Fact]
    [Trait("FR", "FR-AUD-001")]
    public async Task By_default_an_address_older_than_90_days_is_deleted_and_the_record_and_its_chain_stay()
    {
        var first = await RecordsAsync(200, 91, 89, 0);
        var second = await RecordsAsync(120, 1);
        await using var source = RetentionRole();
        using var metrics = new AuditMetrics();

        var deleted = await RunAsync(source, metrics);

        Assert.True(deleted >= 3, $"deleted {deleted}");
        Assert.Equal("0,89", await KeptAgesAsync(first));
        Assert.Equal("1", await KeptAgesAsync(second));
        Assert.Equal(4, await ScalarAsync<long>("SELECT count(*) FROM audit.audit_events WHERE organization_id = @o AND ip_digest IS NOT NULL", first));
        Assert.Null(await ProblemsAsync(first));
        Assert.Null(await ProblemsAsync(second));
    }

    [Theory]
    [Trait("FR", "FR-AUD-001")]
    [InlineData(30, "29")]
    [InlineData(365, "29,31,200,364")]
    public async Task The_configured_period_decides(int days, string kept)
    {
        var organization = await RecordsAsync(366, 364, 200, 31, 29);
        await using var source = RetentionRole();
        using var metrics = new AuditMetrics();

        await RunAsync(source, metrics, days);

        Assert.Equal(kept, await KeptAgesAsync(organization));
        Assert.Null(await ProblemsAsync(organization));
    }

    [Fact]
    [Trait("FR", "FR-AUD-001")]
    public async Task One_run_deletes_everything_that_is_due_however_small_its_batches()
    {
        var organization = await RecordsAsync(100, 101, 102, 103, 104);
        await using var source = RetentionRole();
        using var metrics = new AuditMetrics();

        await RunAsync(source, metrics, batchSize: 2);

        Assert.Null(await KeptAgesAsync(organization));
        Assert.Equal(0, await RunAsync(source, metrics, batchSize: 2));
    }

    [Fact]
    [Trait("FR", "FR-AUD-001")]
    public async Task A_run_reports_its_success_and_what_it_deleted_and_a_failed_run_reports_neither()
    {
        var organization = await RecordsAsync(100);
        using var metrics = new AuditMetrics();
        using var registry = new PrometheusRegistry();
        const string LastSuccess = "synvro_audit_address_retention_last_success_timestamp_seconds ";

        // The application's own role may not delete an address: such a run fails.
        var refused = await Assert.ThrowsAsync<PostgresException>(() => RunAsync(pg.App, metrics));
        Assert.Equal(PostgresErrorCodes.InsufficientPrivilege, refused.SqlState);
        Assert.DoesNotContain(LastSuccess, registry.Render(), StringComparison.Ordinal);
        Assert.Equal("100", await KeptAgesAsync(organization));

        await using var source = RetentionRole();
        await RunAsync(source, metrics);

        var text = registry.Render();
        Assert.Contains(LastSuccess, text, StringComparison.Ordinal);
        Assert.Contains("synvro_audit_addresses_deleted_total ", text, StringComparison.Ordinal);
    }

    private static ClientAddressRetentionOptions Configured(string? days)
    {
        var services = new ServiceCollection();
        services.AddSingleton<IConfiguration>(new ConfigurationBuilder()
            .AddInMemoryCollection(days is null ? [] : new Dictionary<string, string?> { ["Audit:ClientAddresses:RetentionDays"] = days }).Build());
        services.AddAuditJobs(new AuditAnchorOptions(null), "Host=127.0.0.1;Port=1;Username=none");
        using var provider = services.BuildServiceProvider();
        return provider.GetRequiredService<IOptions<ClientAddressRetentionOptions>>().Value;
    }

    [Theory]
    [Trait("FR", "FR-AUD-001")]
    [InlineData(null, 90)]
    [InlineData("30", 30)]
    [InlineData("365", 365)]
    public void The_period_is_90_days_unless_set_within_the_range(string? configured, int expected) =>
        Assert.Equal(expected, Configured(configured).RetentionDays);

    [Theory]
    [Trait("FR", "FR-AUD-001")]
    [InlineData("29")]
    [InlineData("366")]
    [InlineData("0")]
    [InlineData("-1")]
    public void A_period_outside_the_range_is_refused(string configured)
    {
        var refused = Assert.Throws<OptionsValidationException>(() => Configured(configured));

        Assert.Contains("RetentionDays", refused.Message, StringComparison.Ordinal);
    }
}
