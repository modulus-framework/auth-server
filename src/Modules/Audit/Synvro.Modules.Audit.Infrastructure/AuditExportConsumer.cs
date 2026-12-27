using System.Globalization;
using System.Text;
using System.Text.Json;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging;
using Npgsql;
using Synvro.BuildingBlocks.Application.Commands;
using Synvro.BuildingBlocks.Application.Events;
using Synvro.BuildingBlocks.Infrastructure.Persistence;
using Synvro.BuildingBlocks.Organizations;
using Synvro.Modules.Audit.Application;
using Synvro.Modules.Audit.Contracts;

namespace Synvro.Modules.Audit.Infrastructure;

/// <summary>
/// FR-AUD-003: builds a requested export (in the web host, which dispatches the outbox), as the application role inside the organization, and stores it with the job. A range with more records than <c>limit</c> fails the job
/// rather than giving part of it. Repeating a delivery changes nothing once the job has left Queued.
/// </summary>
public sealed class AuditExportConsumer(NpgsqlDataSource dataSource, TimeProvider time, int limit = 100_000) : IIntegrationEventConsumer
{
    private const int PageSize = 1000;

    private static readonly string[] Columns =
        ["id", "occurredAt", "actorType", "actorId", "action", "targetType", "targetId", "outcome", "correlationId", "ip", "data", "hash", "prevHash"];

    private sealed record Ctx(OrganizationId OrganizationId, string Slug, Uri Issuer) : IOrganizationContext;

    private sealed record Accessor(Guid Organization) : IOrganizationContextAccessor
    {
        public IOrganizationContext? Current => new Ctx(new OrganizationId(Organization), "export", new Uri("https://export.invalid/"));
    }

    public string Consumer => "audit.export-builder";

    public string EventType => AuditEventTypes.ExportRequested;

    public async Task HandleAsync(EventMessage message, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(message);
        var organization = message.OrganizationId ?? throw new InvalidOperationException(message.Type + " without an organization");
        var job = (message.Data.Deserialize<AuditExportRequested>(JsonSerializerOptions.Web) ?? throw new InvalidOperationException(message.Type + " without data")).JobId;

        await using var session = new NpgsqlUnitOfWork(dataSource, new Accessor(organization));
        await session.BeginAsync(cancellationToken);
        string format;
        AuditEventFilter filter;
        await using (var find = new NpgsqlCommand(
            "SELECT format, range_from, range_to, actor, target, action, outcome, correlation_id FROM audit_export.jobs WHERE organization_id = @organization AND id = @id AND status = 'Queued' FOR UPDATE",
            session.Connection, session.Transaction))
        {
            find.Parameters.AddWithValue("organization", organization);
            find.Parameters.AddWithValue("id", job);
            await using var reader = await find.ExecuteReaderAsync(cancellationToken);
            if (!await reader.ReadAsync(cancellationToken))
            {
                return;
            }

            string? Text(int column) => reader.IsDBNull(column) ? null : reader.GetString(column);
            format = reader.GetString(0);
            filter = new AuditEventFilter(
                reader.GetFieldValue<DateTimeOffset>(1), reader.GetFieldValue<DateTimeOffset>(2), reader.IsDBNull(3) ? null : reader.GetGuid(3), Text(4), Text(5), Text(6), Text(7));
        }

        var events = new List<AuditEventDto>();
        var records = new PostgresAuditEventReader(session);
        AuditPosition? after = null;
        while (events.Count <= limit)
        {
            var page = await records.SearchAsync(organization, filter, after, PageSize, cancellationToken);
            events.AddRange(page.Select(r => r.Event));
            if (page.Count < PageSize)
            {
                break;
            }

            after = new AuditPosition(page[^1].Event.OccurredAt, page[^1].Seq);
        }

        var content = events.Count > limit ? null : format == "csv" ? Csv(events) : JsonSerializer.SerializeToUtf8Bytes(events, JsonSerializerOptions.Web);
        await using (var store = new NpgsqlCommand(
            "UPDATE audit_export.jobs SET status = @status, content = @content, records = @records, completed_at = @at WHERE organization_id = @organization AND id = @id",
            session.Connection, session.Transaction))
        {
            store.Parameters.AddWithValue("status", content is null ? "Failed" : "Completed");
            store.Parameters.AddWithValue("content", NpgsqlTypes.NpgsqlDbType.Bytea, (object?)content ?? DBNull.Value);
            store.Parameters.AddWithValue("records", NpgsqlTypes.NpgsqlDbType.Integer, content is null ? DBNull.Value : (object)events.Count);
            store.Parameters.AddWithValue("at", time.GetUtcNow());
            store.Parameters.AddWithValue("organization", organization);
            store.Parameters.AddWithValue("id", job);
            await store.ExecuteNonQueryAsync(cancellationToken);
        }

        await session.CommitAsync(cancellationToken);
    }

    private static byte[] Csv(IEnumerable<AuditEventDto> events)
    {
        var text = new StringBuilder();
        void Line(IEnumerable<string?> cells) => text.AppendJoin(',', cells.Select(Cell)).Append("\r\n");

        Line(Columns);
        foreach (var e in events)
        {
            Line([e.Id.ToString(), e.OccurredAt.ToUniversalTime().ToString("O", CultureInfo.InvariantCulture), e.ActorType, e.ActorId?.ToString(), e.Action, e.TargetType, e.TargetId,
                e.Outcome, e.CorrelationId, e.Ip, e.Data.GetRawText(), e.Hash, e.PrevHash]);
        }

        return Encoding.UTF8.GetBytes(text.ToString());
    }

    /// <summary>Quoted, and never starting with a character a spreadsheet reads as the start of a formula.</summary>
    private static string Cell(string? value)
    {
        var text = value ?? string.Empty;
        if (text.Length > 0 && text[0] is '=' or '+' or '-' or '@' or '\t' or '\r')
        {
            text = "'" + text;
        }

        return "\"" + text.Replace("\"", "\"\"", StringComparison.Ordinal) + "\"";
    }
}

/// <summary>Removes the file of every export past its period. Signs in as <c>synvro_retention</c>, which may change nothing but these two columns of expired jobs.</summary>
public sealed class AuditExportExpiry(NpgsqlDataSource retention)
{
    public async Task<int> RunAsync(CancellationToken cancellationToken)
    {
        await using var command = retention.CreateCommand("UPDATE audit_export.jobs SET status = 'Expired', content = NULL WHERE expires_at < now() AND status <> 'Expired'");
        return await command.ExecuteNonQueryAsync(cancellationToken);
    }
}

public sealed class AuditExportExpiryService(AuditExportExpiry expiry, ILogger<AuditExportExpiryService> logger) : BackgroundService
{
    protected override async Task ExecuteAsync(CancellationToken stoppingToken)
    {
        using var timer = new PeriodicTimer(TimeSpan.FromHours(1));
        do
        {
            try
            {
                await expiry.RunAsync(stoppingToken);
            }
            catch (NpgsqlException exception)
            {
#pragma warning disable CA1848 // rare: only when the database is unreachable
                logger.LogError(exception, "Expired audit exports could not be removed; trying again in an hour.");
#pragma warning restore CA1848
            }
        }
        while (await timer.WaitForNextTickAsync(stoppingToken));
    }
}
