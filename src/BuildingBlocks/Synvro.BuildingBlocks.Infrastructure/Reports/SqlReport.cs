using System.Data.Common;
using System.Globalization;
using Npgsql;
using NpgsqlTypes;
using Synvro.BuildingBlocks.Application.Reports;

namespace Synvro.BuildingBlocks.Infrastructure.Reports;

/// <summary>
/// A report that is one query over its module's own tables (FR-API-007). The query names its organization (<c>@organization</c>), one nullable text parameter for each filter of the
/// definition, and ends in <c>LIMIT @limit</c>. It selects what may leave the product, one column for each name, so a secret is in a report only if the query asks for it.
/// </summary>
public sealed class SqlReport(ReportDefinition definition, IReadOnlyList<string> columns, string sql) : IReportGenerator
{
    public ReportDefinition Definition { get; } = definition;

    public async Task<ReportTable> GenerateAsync(DbTransaction transaction, Guid organization, IReadOnlyDictionary<string, string> filters, int limit, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(transaction);
        ArgumentNullException.ThrowIfNull(filters);
#pragma warning disable CA2100 // the text is a constant of the module that declares the report; everything from a request is a parameter
        await using var command = new NpgsqlCommand(sql, (NpgsqlConnection)transaction.Connection!, (NpgsqlTransaction)transaction);
#pragma warning restore CA2100
        command.Parameters.AddWithValue("organization", organization);
        foreach (var filter in Definition.Filters.Keys)
        {
            command.Parameters.Add(new NpgsqlParameter(filter, NpgsqlDbType.Text) { Value = (object?)filters.GetValueOrDefault(filter) ?? DBNull.Value });
        }

        command.Parameters.AddWithValue("limit", limit + 1);
        await using var reader = await command.ExecuteReaderAsync(cancellationToken);
        var rows = new List<IReadOnlyList<string?>>();
        while (await reader.ReadAsync(cancellationToken))
        {
            var row = new string?[columns.Count];
            for (var i = 0; i < row.Length; i++)
            {
                row[i] = reader.IsDBNull(i) ? null : Text(reader.GetValue(i));
            }

            rows.Add(row);
        }

        return new ReportTable(columns, rows);
    }

    private static string? Text(object value) => value switch
    {
        DateTime time => time.ToUniversalTime().ToString("O", CultureInfo.InvariantCulture),
        DateTimeOffset time => time.ToUniversalTime().ToString("O", CultureInfo.InvariantCulture),
        bool flag => flag ? "true" : "false",
        string[] list => string.Join(' ', list),
        _ => Convert.ToString(value, CultureInfo.InvariantCulture),
    };
}
