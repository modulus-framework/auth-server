using System.Text;
using System.Text.Json;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging;
using Npgsql;
using NpgsqlTypes;
using Synvro.BuildingBlocks.Application.Commands;
using Synvro.BuildingBlocks.Application.Events;
using Synvro.BuildingBlocks.Application.Reports;
using Synvro.BuildingBlocks.Infrastructure.Persistence;
using Synvro.BuildingBlocks.Organizations;
using Synvro.Modules.ManagementApi.Contracts;

namespace Synvro.Modules.ManagementApi.Infrastructure;

/// <summary>
/// FR-API-007: builds a requested report, as the application role inside the organization. It is an outbox consumer, so it runs in the host that dispatches the outbox. More rows than
/// <c>limit</c> fail the job rather than give part of the report. Repeating a delivery changes nothing once the job has left Queued.
/// </summary>
public sealed class ReportBuilder(NpgsqlDataSource dataSource, IEnumerable<IReportGenerator> generators, TimeProvider time, int limit = 100_000) : IIntegrationEventConsumer
{
    private sealed record Ctx(OrganizationId OrganizationId, string Slug, Uri Issuer) : IOrganizationContext;

    private sealed record Accessor(Guid Organization) : IOrganizationContextAccessor
    {
        public IOrganizationContext? Current => new Ctx(new OrganizationId(Organization), "report", new Uri("https://report.invalid/"));
    }

    public string Consumer => "api.report-builder";

    public string EventType => ManagementApiEventTypes.ReportRequested;

    public async Task HandleAsync(EventMessage message, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(message);
        var organization = message.OrganizationId ?? throw new InvalidOperationException(message.Type + " without an organization");
        var job = (message.Data.Deserialize<ReportRequested>(JsonSerializerOptions.Web) ?? throw new InvalidOperationException(message.Type + " without data")).ReportId;

        await using var session = new NpgsqlUnitOfWork(dataSource, new Accessor(organization));
        await session.BeginAsync(cancellationToken);
        string type, format;
        Dictionary<string, string> filters;
        await using (var find = new NpgsqlCommand(
            "SELECT report_type, format, filters_jsonb::text FROM api.report_jobs WHERE organization_id = @organization AND id = @id AND status = 'Queued' FOR UPDATE",
            session.Connection, session.Transaction))
        {
            find.Parameters.AddWithValue("organization", organization);
            find.Parameters.AddWithValue("id", job);
            await using var reader = await find.ExecuteReaderAsync(cancellationToken);
            if (!await reader.ReadAsync(cancellationToken))
            {
                return;
            }

            type = reader.GetString(0);
            format = reader.GetString(1);
            filters = JsonSerializer.Deserialize<Dictionary<string, string>>(reader.GetString(2)) ?? [];
        }

        byte[]? content = null;
        if (generators.FirstOrDefault(g => g.Definition.Type == type) is { } generator)
        {
            var table = await generator.GenerateAsync(session.Transaction!, organization, filters, limit, cancellationToken);
            content = table.Rows.Count > limit ? null : format == "csv" ? Csv(table) : Json(table);
        }

        await using (var store = new NpgsqlCommand(
            "UPDATE api.report_jobs SET status = @status, content = @content, completed_at = @at WHERE organization_id = @organization AND id = @id",
            session.Connection, session.Transaction))
        {
            store.Parameters.AddWithValue("status", content is null ? "Failed" : "Completed");
            store.Parameters.AddWithValue("content", NpgsqlDbType.Bytea, (object?)content ?? DBNull.Value);
            store.Parameters.AddWithValue("at", time.GetUtcNow());
            store.Parameters.AddWithValue("organization", organization);
            store.Parameters.AddWithValue("id", job);
            await store.ExecuteNonQueryAsync(cancellationToken);
        }

        await session.CommitAsync(cancellationToken);
    }

    private static byte[] Json(ReportTable table) =>
        JsonSerializer.SerializeToUtf8Bytes(table.Rows.Select(row => table.Columns.Zip(row).ToDictionary(cell => cell.First, cell => cell.Second)));

    private static byte[] Csv(ReportTable table)
    {
        var text = new StringBuilder();
        void Line(IEnumerable<string?> cells) => text.AppendJoin(',', cells.Select(Cell)).Append("\r\n");

        Line(table.Columns);
        foreach (var row in table.Rows)
        {
            Line(row);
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

/// <summary>Removes the file of every report past its period. Signs in as <c>synvro_retention</c>, which may change nothing but these two columns of expired jobs.</summary>
public sealed class ReportExpiry(NpgsqlDataSource retention)
{
    public async Task<int> RunAsync(CancellationToken cancellationToken)
    {
        await using var command = retention.CreateCommand("UPDATE api.report_jobs SET status = 'Expired', content = NULL WHERE expires_at < now() AND status <> 'Expired'");
        return await command.ExecuteNonQueryAsync(cancellationToken);
    }
}

internal sealed partial class ReportExpiryService(ReportExpiry expiry, ILogger<ReportExpiryService> logger) : BackgroundService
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
                LogFailed(logger, exception.GetType().Name);
            }
        }
        while (await timer.WaitForNextTickAsync(stoppingToken));
    }

    [LoggerMessage(Level = LogLevel.Error, Message = "Expired reports could not be removed ({ErrorType}); trying again in an hour.")]
    private static partial void LogFailed(ILogger logger, string errorType);
}
