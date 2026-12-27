using System.Data.Common;
using System.Globalization;
using Npgsql;
using NpgsqlTypes;
using Synvro.BuildingBlocks.Application.Reports;

namespace Synvro.Modules.Applications.Infrastructure;

/// <summary>FR-API-007: the organization's applications. No secret, redirect address or setting is in it.</summary>
public sealed class ApplicationListReport : IReportGenerator
{
    private static readonly string[] Columns = ["id", "clientId", "name", "type", "status", "createdAt"];

    public ReportDefinition Definition { get; } = new("application-list", "app.read", new Dictionary<string, IReadOnlyList<string>>
    {
        ["type"] = ["web", "spa", "native", "mobile", "m2m", "service", "api"],
        ["status"] = ["Active", "Disabled"],
    });

    public async Task<ReportTable> GenerateAsync(DbTransaction transaction, Guid organization, IReadOnlyDictionary<string, string> filters, int limit, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(transaction);
        ArgumentNullException.ThrowIfNull(filters);
        await using var command = new NpgsqlCommand(
            "SELECT id, client_id, name, type, status, created_at FROM apps.applications "
            + "WHERE organization_id = @organization AND (@type::text IS NULL OR type = @type) AND (@status::text IS NULL OR status = @status) ORDER BY id LIMIT @limit",
            (NpgsqlConnection)transaction.Connection!, (NpgsqlTransaction)transaction);
        command.Parameters.AddWithValue("organization", organization);
        command.Parameters.Add(new NpgsqlParameter("type", NpgsqlDbType.Text) { Value = (object?)filters.GetValueOrDefault("type") ?? DBNull.Value });
        command.Parameters.Add(new NpgsqlParameter("status", NpgsqlDbType.Text) { Value = (object?)filters.GetValueOrDefault("status") ?? DBNull.Value });
        command.Parameters.AddWithValue("limit", limit + 1);
        await using var reader = await command.ExecuteReaderAsync(cancellationToken);
        var rows = new List<IReadOnlyList<string?>>();
        while (await reader.ReadAsync(cancellationToken))
        {
            rows.Add([reader.GetGuid(0).ToString(), reader.GetString(1), reader.GetString(2), reader.GetString(3), reader.GetString(4),
                reader.GetFieldValue<DateTimeOffset>(5).ToUniversalTime().ToString("O", CultureInfo.InvariantCulture)]);
        }

        return new ReportTable(Columns, rows);
    }
}
