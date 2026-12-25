using System.Text.Json;
using Npgsql;
using NpgsqlTypes;
using Synvro.BuildingBlocks.Infrastructure.Persistence;
using Synvro.Modules.Audit.Application;
using Synvro.Modules.Audit.Contracts;

namespace Synvro.Modules.Audit.Infrastructure;

/// <summary>Row-level security limits the events to the organization of the unit of work, and the query names that organization too, so that its index serves it.</summary>
public sealed class PostgresSecurityEventReader(IDbSession session) : ISecurityEventReader
{
    public async Task<IReadOnlyList<SecurityEventDto>> ListAsync(Guid organization, string? severity, SecurityEventPosition? after, int limit, CancellationToken cancellationToken)
    {
        await using var command = new NpgsqlCommand(
            """
            SELECT id, occurred_at, type, severity, subject_ref, data_jsonb::text FROM audit.security_events
            WHERE organization_id = @organization AND (@severity IS NULL OR severity = @severity) AND (@at IS NULL OR (occurred_at, id) < (@at, @id))
            ORDER BY occurred_at DESC, id DESC
            LIMIT @limit
            """,
            session.Connection,
            session.Transaction);
        command.Parameters.AddWithValue("organization", organization);
        command.Parameters.AddWithValue("severity", NpgsqlDbType.Text, (object?)severity ?? DBNull.Value);
        command.Parameters.AddWithValue("at", NpgsqlDbType.TimestampTz, (object?)after?.OccurredAt ?? DBNull.Value);
        command.Parameters.AddWithValue("id", NpgsqlDbType.Uuid, (object?)after?.Id ?? DBNull.Value);
        command.Parameters.AddWithValue("limit", limit);

        var rows = new List<SecurityEventDto>();
        await using var reader = await command.ExecuteReaderAsync(cancellationToken);
        while (await reader.ReadAsync(cancellationToken))
        {
            using var data = JsonDocument.Parse(reader.GetString(5));
            rows.Add(new SecurityEventDto(
                reader.GetGuid(0), reader.GetFieldValue<DateTimeOffset>(1), reader.GetString(2), reader.GetString(3), reader.IsDBNull(4) ? null : reader.GetString(4), data.RootElement.Clone()));
        }

        return rows;
    }
}
