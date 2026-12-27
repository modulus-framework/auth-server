using System.Data.Common;
using System.Globalization;
using Npgsql;
using NpgsqlTypes;
using Synvro.BuildingBlocks.Application.Reports;

namespace Synvro.Modules.UsersCredentials.Infrastructure;

/// <summary>FR-API-007: the organization's users, deleted ones left out.</summary>
public sealed class UserListReport : IReportGenerator
{
    private static readonly string[] Columns = ["id", "username", "displayName", "status", "createdAt", "lastLoginAt"];

    public ReportDefinition Definition { get; } = new("user-list", "user.read", new Dictionary<string, IReadOnlyList<string>>
    {
        ["status"] = ["Pending", "Active", "Inactive", "Locked", "Suspended", "Archived"],
    });

    public async Task<ReportTable> GenerateAsync(DbTransaction transaction, Guid organization, IReadOnlyDictionary<string, string> filters, int limit, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(transaction);
        ArgumentNullException.ThrowIfNull(filters);
        await using var command = new NpgsqlCommand(
            "SELECT id, username, display_name, status, created_at, last_login_at FROM users.users "
            + "WHERE organization_id = @organization AND status <> 'Deleted' AND (@status::text IS NULL OR status = @status) ORDER BY id LIMIT @limit",
            (NpgsqlConnection)transaction.Connection!, (NpgsqlTransaction)transaction);
        command.Parameters.AddWithValue("organization", organization);
        command.Parameters.Add(new NpgsqlParameter("status", NpgsqlDbType.Text) { Value = (object?)filters.GetValueOrDefault("status") ?? DBNull.Value });
        command.Parameters.AddWithValue("limit", limit + 1);
        await using var reader = await command.ExecuteReaderAsync(cancellationToken);
        var rows = new List<IReadOnlyList<string?>>();
        while (await reader.ReadAsync(cancellationToken))
        {
            string? Text(int column) => reader.IsDBNull(column) ? null : reader.GetString(column);
            string? Time(int column) => reader.IsDBNull(column) ? null : reader.GetFieldValue<DateTimeOffset>(column).ToUniversalTime().ToString("O", CultureInfo.InvariantCulture);
            rows.Add([reader.GetGuid(0).ToString(), Text(1), Text(2), Text(3), Time(4), Time(5)]);
        }

        return new ReportTable(Columns, rows);
    }
}
