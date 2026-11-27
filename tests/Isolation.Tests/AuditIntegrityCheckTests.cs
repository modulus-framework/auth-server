using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Logging.Abstractions;
using Npgsql;
using Synvro.BuildingBlocks.Application.Commands;
using Synvro.BuildingBlocks.Application.Events;
using Synvro.BuildingBlocks.Infrastructure.Metrics;
using Synvro.BuildingBlocks.Infrastructure.Persistence;
using Synvro.BuildingBlocks.Organizations;
using Synvro.Modules.Audit.Infrastructure;

namespace Synvro.Isolation.Tests;

/// <summary>
/// The Worker's hourly check of every chain and what it reports (FR-AUD-002, owner decisions 2026-11-27: hourly, the whole chain, logs and metrics). The check covers every chain of the
/// shared database, which other tests damage on purpose, so a test asserts only about the chains it made.
/// </summary>
[Collection("postgres")]
[Trait("Category", "Isolation")]
public sealed class AuditIntegrityCheckTests(PostgresFixture pg) : IDisposable
{
    private readonly string _folder = Directory.CreateTempSubdirectory("synvro-check-").FullName;

    public void Dispose() => Directory.Delete(_folder, recursive: true);

    private sealed record Ctx(OrganizationId OrganizationId, string Slug, Uri Issuer) : IOrganizationContext;

    private sealed record Accessor(Guid Organization) : IOrganizationContextAccessor
    {
        public IOrganizationContext? Current => new Ctx(new OrganizationId(Organization), "t", new Uri("https://t.auth.localhost/"));
    }

    private sealed class Captured : ILogger<AuditIntegrityCheck>
    {
        public List<(LogLevel Level, string Message)> Entries { get; } = [];

        public IDisposable? BeginScope<TState>(TState state)
            where TState : notnull => null;

        public bool IsEnabled(LogLevel logLevel) => true;

        public void Log<TState>(LogLevel logLevel, EventId eventId, TState state, Exception? exception, Func<TState, Exception?, string> formatter) =>
            Entries.Add((logLevel, formatter(state, exception)));
    }

    private async Task<Guid> ChainAsync(int records)
    {
        var organization = Guid.CreateVersion7();
        for (var i = 0; i < records; i++)
        {
            await using var uow = new NpgsqlUnitOfWork(pg.App, new Accessor(organization));
            await uow.BeginAsync(default);
            await new OutboxAuditWriter(uow).WriteAsync(
                new AuditRecord("user.create", new OrganizationId(organization), new EventActor("user", Guid.CreateVersion7()), "corr-c", DateTimeOffset.UtcNow), default);
            await uow.CommitAsync(default);
        }

        return organization;
    }

    private async Task ExportAsync() =>
        await new AuditAnchorExporter(pg.App, new AuditAnchorOptions(_folder), TimeProvider.System, NullLogger<AuditAnchorExporter>.Instance).ExportAsync(default);

    private async Task<AuditCheckReport> CheckAsync(Captured? log = null, string? folder = "")
    {
        using var metrics = new AuditMetrics();
        return await new AuditIntegrityCheck(pg.App, new AuditAnchorOptions(folder == string.Empty ? _folder : folder), metrics, TimeProvider.System, log ?? new Captured()).RunAsync(default);
    }

    private async Task SqlAsync(string sql, Guid organization)
    {
        await using var command = pg.Migrator.CreateCommand(sql);
        command.Parameters.AddWithValue("s", organization.ToString());
        await command.ExecuteNonQueryAsync();
    }

    private async Task<T> ScalarAsync<T>(string sql, Guid organization)
    {
        await using var command = pg.Migrator.CreateCommand(sql);
        command.Parameters.AddWithValue("s", organization.ToString());
        return (T)(await command.ExecuteScalarAsync())!;
    }

    private static AuditCheckOutcome? Of(AuditCheckReport report, Guid organization) =>
        report.Chains.TryGetValue(organization.ToString(), out var outcome) ? outcome : null;

    [Fact]
    [Trait("FR", "FR-AUD-002")]
    public async Task An_intact_chain_passes_and_the_check_writes_no_record()
    {
        var organization = await ChainAsync(3);
        await ExportAsync();
        var total = await ScalarAsync<long>("SELECT count(*) FROM audit.audit_events WHERE @s <> ''", organization);

        var report = await CheckAsync();

        Assert.Equal((AuditCheckOutcome.Passed, true), (Of(report, organization), report.AnchorsAvailable));
        // An hourly record per check would grow the chains it checks without anyone having done anything.
        Assert.Equal(total, await ScalarAsync<long>("SELECT count(*) FROM audit.audit_events WHERE @s <> ''", organization));
    }

    [Fact]
    [Trait("FR", "FR-AUD-002")]
    [Trait("AS", "AS-AUD-03")]
    public async Task A_modified_record_fails_its_chain_only_and_is_logged_as_critical_with_its_id()
    {
        var damaged = await ChainAsync(3);
        var intact = await ChainAsync(2);
        var id = await ScalarAsync<Guid>("SELECT id FROM audit.audit_events WHERE scope_key = @s AND seq = 2", damaged);
        await SqlAsync("UPDATE audit.audit_events SET action = 'user.delete' WHERE scope_key = @s AND seq = 2", damaged);
        var log = new Captured();

        var report = await CheckAsync(log);

        Assert.Equal((AuditCheckOutcome.Failed, AuditCheckOutcome.Passed), (Of(report, damaged), Of(report, intact)));
        var entry = Assert.Single(log.Entries, e => e.Message.Contains(damaged.ToString(), StringComparison.Ordinal));
        Assert.Equal(LogLevel.Critical, entry.Level);
        Assert.Contains(id.ToString(), entry.Message, StringComparison.Ordinal);
        Assert.DoesNotContain("user.delete", entry.Message, StringComparison.Ordinal); // nothing of the record's content
    }

    [Fact]
    [Trait("FR", "FR-AUD-002")]
    [Trait("AS", "AS-AUD-03")]
    public async Task A_shortened_chain_is_caught_by_its_anchor_and_without_anchors_the_report_says_so()
    {
        var organization = await ChainAsync(3);
        await ExportAsync();
        await SqlAsync("DELETE FROM audit.audit_events WHERE scope_key = @s AND seq = 3", organization);
        await SqlAsync("UPDATE audit.chain_heads SET last_seq = 2, last_hash = (SELECT hash FROM audit.audit_events WHERE scope_key = @s AND seq = 2) WHERE scope_key = @s", organization);

        var compared = await CheckAsync();
        var without = await CheckAsync(folder: null);
        var gone = await CheckAsync(folder: Path.Combine(_folder, "not-mounted"));

        Assert.Equal(AuditCheckOutcome.Failed, Of(compared, organization));
        Assert.Equal((AuditCheckOutcome.Passed, false), (Of(without, organization), without.AnchorsAvailable));
        Assert.False(gone.AnchorsAvailable);
    }

    [Fact]
    [Trait("FR", "FR-AUD-002")]
    public async Task Records_left_without_a_head_are_still_checked()
    {
        var organization = await ChainAsync(2);
        await SqlAsync("DELETE FROM audit.chain_heads WHERE scope_key = @s", organization);

        var report = await CheckAsync(folder: null);

        Assert.Equal(AuditCheckOutcome.Failed, Of(report, organization));
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    [Trait("FR", "FR-AUD-002")]
    public async Task A_chain_wiped_from_the_database_is_found_from_what_is_left(bool keepRows)
    {
        var organization = await ChainAsync(2);
        await ExportAsync();
        await SqlAsync("DELETE FROM audit.audit_events WHERE scope_key = @s", organization);
        await SqlAsync("DELETE FROM audit.chain_heads WHERE scope_key = @s", organization);
        if (!keepRows)
        {
            await SqlAsync("DELETE FROM audit.anchors WHERE scope_key = @s", organization); // only the file outside the database is left
        }

        var report = await CheckAsync();

        Assert.Equal(AuditCheckOutcome.Failed, Of(report, organization));
    }

    private static AuditCheckReport Report(bool anchors, params (string Chain, AuditCheckOutcome Outcome)[] chains) =>
        new(chains.ToDictionary(c => c.Chain, c => c.Outcome, StringComparer.Ordinal), anchors);

    private static double? Value(PrometheusRegistry registry, string name)
    {
        var line = registry.Render().Split('\n').SingleOrDefault(l => l.StartsWith(name + " ", StringComparison.Ordinal));
        return line is null ? null : double.Parse(line[(name.Length + 1)..], System.Globalization.CultureInfo.InvariantCulture);
    }

    [Fact]
    [Trait("FR", "FR-AUD-002")]
    public void Metrics_report_nothing_before_a_run_and_a_failed_chain_stays_failed_until_it_passes()
    {
        using var registry = new PrometheusRegistry();
        using var metrics = new AuditMetrics();
        var first = DateTimeOffset.FromUnixTimeSeconds(1_800_000_000);
        var chain = Guid.CreateVersion7().ToString();

        Assert.DoesNotContain("synvro_audit_", registry.Render(), StringComparison.Ordinal);

        metrics.Checked(Report(true, (chain, AuditCheckOutcome.Failed), ("platform", AuditCheckOutcome.Passed)), first);

        Assert.Equal(1, Value(registry, "synvro_audit_chains_failed"));
        Assert.Equal(0, Value(registry, "synvro_audit_chains_unchecked"));
        Assert.Equal(0, Value(registry, "synvro_audit_anchors_unavailable"));
        Assert.Equal(1_800_000_000, Value(registry, "synvro_audit_check_last_success_timestamp_seconds")); // the check ran through; what it found is the other metric
        Assert.DoesNotContain(chain, registry.Render(), StringComparison.Ordinal); // no organization ids in labels

        metrics.Checked(Report(false, (chain, AuditCheckOutcome.Unchecked), ("platform", AuditCheckOutcome.Passed)), first.AddHours(1));

        // A check that could not run clears nothing, and is not a success.
        Assert.Equal(1, Value(registry, "synvro_audit_chains_failed"));
        Assert.Equal(1, Value(registry, "synvro_audit_chains_unchecked"));
        Assert.Equal(1, Value(registry, "synvro_audit_anchors_unavailable"));
        Assert.Equal(1_800_000_000, Value(registry, "synvro_audit_check_last_success_timestamp_seconds"));

        metrics.Checked(Report(true, (chain, AuditCheckOutcome.Passed), ("platform", AuditCheckOutcome.Passed)), first.AddHours(2));

        Assert.Equal(0, Value(registry, "synvro_audit_chains_failed"));
        Assert.Equal(1_800_007_200, Value(registry, "synvro_audit_check_last_success_timestamp_seconds"));
    }

    [Fact]
    [Trait("FR", "FR-AUD-002")]
    public void Metrics_report_when_every_anchor_was_last_written()
    {
        using var registry = new PrometheusRegistry();
        using var metrics = new AuditMetrics();

        metrics.AnchorsExported(DateTimeOffset.FromUnixTimeSeconds(1_800_000_000));

        Assert.Equal(1_800_000_000, Value(registry, "synvro_audit_anchor_export_last_success_timestamp_seconds"));
    }
}
