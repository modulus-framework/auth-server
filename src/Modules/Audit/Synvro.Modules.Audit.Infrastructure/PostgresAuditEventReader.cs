using System.Text;
using System.Text.Json;
using Npgsql;
using Synvro.BuildingBlocks.Infrastructure.Persistence;
using Synvro.Modules.Audit.Application;
using Synvro.Modules.Audit.Contracts;

namespace Synvro.Modules.Audit.Infrastructure;

/// <summary>
/// The stored trail as the application role sees it: row-level security limits it to the organization of the unit of work, and the query names that organization too, so that its indexes
/// serve it. Only conditions that were asked for are in the statement. Values are parameters; the statement holds no text of the caller.
/// </summary>
internal sealed class PostgresAuditEventReader(IDbSession session) : IAuditEventReader
{
    public async Task<IReadOnlyList<AuditEventRow>> SearchAsync(Guid organization, AuditEventFilter filter, AuditPosition? after, int limit, CancellationToken cancellationToken)
    {
        await using var command = new NpgsqlCommand { Connection = session.Connection, Transaction = session.Transaction };
        var where = new StringBuilder("e.organization_id = @organization");
        command.Parameters.AddWithValue("organization", organization);
        command.Parameters.AddWithValue("limit", limit);

        void Only(string condition, string name, object? value)
        {
            if (value is not null)
            {
                where.Append(" AND ").Append(condition);
                command.Parameters.AddWithValue(name, value);
            }
        }

        Only("e.occurred_at >= @from", "from", filter.From?.ToUniversalTime());
        Only("e.occurred_at <= @to", "to", filter.To?.ToUniversalTime());
        Only("e.actor_id = @actor", "actor", filter.Actor);
        Only("e.target_id = @target", "target", filter.Target);
        Only("e.action = @action", "action", filter.Action);
        Only("e.outcome = @outcome", "outcome", filter.Outcome);
        Only("e.correlation_id = @correlation", "correlation", filter.CorrelationId);
        Only("e.action LIKE @prefix ESCAPE '\\'", "prefix", filter.ActionPrefix is null ? null : filter.ActionPrefix.Replace("\\", "\\\\", StringComparison.Ordinal).Replace("%", "\\%", StringComparison.Ordinal).Replace("_", "\\_", StringComparison.Ordinal) + "%");
        if (after is not null)
        {
            where.Append(" AND (e.occurred_at, e.seq) < (@at, @seq)");
            command.Parameters.AddWithValue("at", after.OccurredAt);
            command.Parameters.AddWithValue("seq", after.Seq);
        }

#pragma warning disable CA2100 // the statement is built from the constants above only
        command.CommandText =
            $"""
            SELECT e.id, e.occurred_at, e.actor_type, e.actor_id, e.action, e.target_type, e.target_id, e.outcome, e.correlation_id, host(a.ip), e.data_jsonb::text,
                   encode(e.hash, 'hex'), encode(e.prev_hash, 'hex'), e.seq
            FROM audit.audit_events e LEFT JOIN audit.event_addresses a ON a.event_id = e.id
            WHERE {where}
            ORDER BY e.occurred_at DESC, e.seq DESC
            LIMIT @limit
            """;
#pragma warning restore CA2100

        var rows = new List<AuditEventRow>();
        await using var reader = await command.ExecuteReaderAsync(cancellationToken);
        while (await reader.ReadAsync(cancellationToken))
        {
            string? Text(int column) => reader.IsDBNull(column) ? null : reader.GetString(column);
            using var data = JsonDocument.Parse(reader.GetString(10));
            rows.Add(new AuditEventRow(
                new AuditEventDto(
                    reader.GetGuid(0), reader.GetFieldValue<DateTimeOffset>(1), reader.GetString(2), reader.IsDBNull(3) ? null : reader.GetGuid(3), reader.GetString(4), Text(5), Text(6),
                    reader.GetString(7), reader.GetString(8), Text(9), data.RootElement.Clone(), reader.GetString(11), reader.GetString(12)),
                reader.GetInt64(13)));
        }

        return rows;
    }
}
