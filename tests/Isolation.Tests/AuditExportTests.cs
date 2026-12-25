using System.Text;
using System.Text.Json;
using Npgsql;
using Synvro.BuildingBlocks.Application;
using Synvro.BuildingBlocks.Application.Commands;
using Synvro.BuildingBlocks.Application.Events;
using Synvro.BuildingBlocks.Domain;
using Synvro.BuildingBlocks.Infrastructure.Persistence;
using Synvro.BuildingBlocks.Organizations;
using Synvro.Modules.Audit.Application;
using Synvro.Modules.Audit.Contracts;
using Synvro.Modules.Audit.Infrastructure;

namespace Synvro.Isolation.Tests;

/// <summary>Export of the audit trail (FR-AUD-003, AS-AUD-05): requested in one transaction, built by the Worker's consumer, kept for a day. Real PostgreSQL, application role.</summary>
[Collection("postgres")]
[Trait("Category", "Isolation")]
public sealed class AuditExportTests(PostgresFixture pg)
{
    private sealed record Ctx(OrganizationId OrganizationId, string Slug, Uri Issuer) : IOrganizationContext;

    private sealed record Accessor(Guid Organization) : IOrganizationContextAccessor
    {
        public IOrganizationContext? Current => new Ctx(new OrganizationId(Organization), "e", new Uri("https://e.auth.localhost/"));
    }

    private sealed class Actor(Guid id) : ICurrentActor
    {
        EventActor ICurrentActor.Actor => new("user", id);
    }

    private sealed class Correlation : ICorrelationContext
    {
        public string Id => "corr-export";
    }

    private sealed class Events : IEventOutbox
    {
        public List<EventEnvelope> Queued { get; } = [];

        public Task EnqueueAsync(EventEnvelope envelope, CancellationToken cancellationToken)
        {
            Queued.Add(envelope);
            return Task.CompletedTask;
        }
    }

    private sealed class Clock(DateTimeOffset now) : IClock
    {
        public DateTimeOffset UtcNow => now;
    }

    private static readonly Guid Requester = Guid.CreateVersion7();

    private async Task RecordAsync(Guid organization, string action, string targetId, DateTimeOffset? at = null)
    {
        await using var uow = new NpgsqlUnitOfWork(pg.App, new Accessor(organization));
        await uow.BeginAsync(default);
        var payload = JsonSerializer.Serialize(new { action, actor = new { Type = "user", Id = Requester }, target = new { Type = "user", Id = targetId } });
        await AuditOutbox.InsertAsync(uow.Connection, uow.Transaction, AuditOutbox.Recorded, organization, payload, "corr-r", at ?? DateTimeOffset.UtcNow, default);
        await uow.CommitAsync(default);
    }

    private async Task<(Result<ExportJobDto> Result, Events Events)> RequestAsync(Guid organization, string format, Dictionary<string, string>? filters = null, DateTimeOffset? from = null, DateTimeOffset? now = null)
    {
        await using var uow = new NpgsqlUnitOfWork(pg.App, new Accessor(organization));
        await uow.BeginAsync(default);
        var events = new Events();
        var handler = new RequestAuditExportHandler(
            new PostgresAuditExportStore(uow), events, new Accessor(organization), new Actor(Requester), new Correlation(), new Clock(now ?? DateTimeOffset.UtcNow));
        var result = await handler.HandleAsync(
            new RequestAuditExportCommand(from ?? DateTimeOffset.UtcNow.AddDays(-1), DateTimeOffset.UtcNow.AddMinutes(1), format, filters), default);
        await uow.CommitAsync(default);
        return (result, events);
    }

    private Task BuildAsync(Guid organization, Guid job, int limit = 100_000) =>
        new AuditExportConsumer(pg.App, TimeProvider.System, limit).HandleAsync(
            new EventMessage(Guid.CreateVersion7(), organization, AuditEventTypes.ExportRequested, new EventActor("user", Requester),
                JsonSerializer.SerializeToElement(new AuditExportRequested(job), JsonSerializerOptions.Web), "corr", DateTimeOffset.UtcNow),
            default);

    private async Task<(ExportJobDto Job, ExportFile? File)> ReadAsync(Guid organization, Guid job, DateTimeOffset? now = null)
    {
        await using var uow = new NpgsqlUnitOfWork(pg.App, new Accessor(organization));
        await uow.BeginAsync(default);
        var store = new PostgresAuditExportStore(uow);
        var found = await store.FindAsync(organization, job, default);
        var file = await new DownloadAuditExportHandler(store, new Accessor(organization), new Clock(now ?? DateTimeOffset.UtcNow)).HandleAsync(new DownloadAuditExportCommand(job), default);
        return (found!.ToDto(organization, now ?? DateTimeOffset.UtcNow), file.IsSuccess ? file.Value : null);
    }

    [Fact]
    [Trait("FR", "FR-AUD-003")]
    [Trait("AS", "AS-AUD-05")]
    public async Task A_requested_export_is_queued_built_by_the_worker_and_holds_the_records_that_match()
    {
        var organization = Guid.CreateVersion7();
        await RecordAsync(organization, "user.suspend", "u-1");
        await RecordAsync(organization, "user.create", "u-2");
        await RecordAsync(Guid.CreateVersion7(), "user.suspend", "other-organization");

        var (requested, events) = await RequestAsync(organization, "json", new() { ["action"] = "user.suspend" });
        Assert.True(requested.IsSuccess, requested.IsFailure ? requested.Error.Code : null);
        Assert.Equal(("Queued", null), (requested.Value.Status, requested.Value.ResultUrl));
        Assert.Equal(AuditEventTypes.ExportRequested, Assert.Single(events.Queued).Type);
        Assert.Null((await ReadAsync(organization, requested.Value.JobId)).File);

        await BuildAsync(organization, requested.Value.JobId);
        var (job, file) = await ReadAsync(organization, requested.Value.JobId);

        Assert.Equal("Completed", job.Status);
        Assert.Equal($"/admin/v1/organizations/{organization}/audit-events/exports/{job.JobId}/content", job.ResultUrl);
        Assert.Equal("application/json", file!.ContentType);
        using var document = JsonDocument.Parse(file.Content);
        var record = Assert.Single(document.RootElement.EnumerateArray().ToList());
        Assert.Equal(("user.suspend", "u-1"), (record.GetProperty("action").GetString(), record.GetProperty("targetId").GetString()));
    }

    [Fact]
    [Trait("FR", "FR-AUD-003")]
    public async Task A_csv_export_quotes_every_cell_and_no_cell_is_read_as_a_formula()
    {
        var organization = Guid.CreateVersion7();
        await RecordAsync(organization, "user.suspend", "=HYPERLINK(\"https://evil.example\")");

        var (requested, _) = await RequestAsync(organization, "csv");
        await BuildAsync(organization, requested.Value.JobId);
        var (_, file) = await ReadAsync(organization, requested.Value.JobId);

        var lines = Encoding.UTF8.GetString(file!.Content).Split("\r\n", StringSplitOptions.RemoveEmptyEntries);
        Assert.Equal("text/csv", file.ContentType);
        Assert.StartsWith("\"id\",\"occurredAt\",\"actorType\"", lines[0], StringComparison.Ordinal);
        Assert.Contains("\"'=HYPERLINK(\"\"https://evil.example\"\")\"", lines[1], StringComparison.Ordinal);
    }

    [Theory]
    [Trait("FR", "FR-AUD-003")]
    [InlineData("xml", null, "audit.export_invalid")]
    [InlineData("csv", "colour", "audit.filter_invalid")]
    public async Task An_export_that_cannot_be_done_as_asked_is_refused(string format, string? filter, string code)
    {
        var (requested, events) = await RequestAsync(Guid.CreateVersion7(), format, filter is null ? null : new() { [filter] = "x" });

        Assert.Equal(code, requested.Error.Code);
        Assert.Empty(events.Queued);
    }

    [Fact]
    [Trait("FR", "FR-AUD-003")]
    public async Task At_most_five_exports_of_an_organization_are_kept_at_once_and_one_with_too_many_records_fails()
    {
        var organization = Guid.CreateVersion7();
        await RecordAsync(organization, "user.create", "a");
        await RecordAsync(organization, "user.create", "b");
        var jobs = new List<Guid>();
        for (var i = 0; i < 5; i++)
        {
            jobs.Add((await RequestAsync(organization, "csv")).Result.Value.JobId);
        }

        Assert.Equal("audit.export_limit", (await RequestAsync(organization, "csv")).Result.Error.Code);

        await BuildAsync(organization, jobs[0], limit: 1);
        var (job, file) = await ReadAsync(organization, jobs[0]);
        Assert.Equal(("Failed", null), (job.Status, job.ResultUrl));
        Assert.Null(file);
    }

    [Fact]
    [Trait("FR", "FR-AUD-003")]
    public async Task After_a_day_the_file_is_gone_and_another_organization_never_sees_the_job()
    {
        var organization = Guid.CreateVersion7();
        await RecordAsync(organization, "user.create", "a");
        var (requested, _) = await RequestAsync(organization, "csv", now: DateTimeOffset.UtcNow.AddHours(-25));
        await BuildAsync(organization, requested.Value.JobId);

        await using (var uow = new NpgsqlUnitOfWork(pg.App, new Accessor(Guid.CreateVersion7())))
        {
            await uow.BeginAsync(default);
            Assert.Null(await new PostgresAuditExportStore(uow).FindAsync(organization, requested.Value.JobId, default));
        }

        var (job, file) = await ReadAsync(organization, requested.Value.JobId);
        Assert.Equal("Expired", job.Status);
        Assert.Null(file);

        await using var retention = NpgsqlDataSource.Create(
            new NpgsqlConnectionStringBuilder(pg.AppConnectionString) { Username = "synvro_retention", Password = PostgresFixture.RetentionPassword, Pooling = false }.ConnectionString);
        Assert.True(await new AuditExportExpiry(retention).RunAsync(default) >= 1);
        await using var stored = pg.Migrator.CreateCommand("SELECT status || ' ' || (content IS NULL)::text FROM audit_export.jobs WHERE id = @id");
        stored.Parameters.AddWithValue("id", requested.Value.JobId);
        Assert.Equal("Expired true", await stored.ExecuteScalarAsync());
    }
}
