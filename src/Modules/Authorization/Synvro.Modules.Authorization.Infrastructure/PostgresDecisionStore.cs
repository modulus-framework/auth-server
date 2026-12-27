using Npgsql;
using NpgsqlTypes;
using Synvro.BuildingBlocks.Infrastructure.Persistence;
using Synvro.Modules.Authorization.Application.Decisions;

namespace Synvro.Modules.Authorization.Infrastructure;

/// <summary>The decision log inside the unit of work (<c>synvro_app</c>, organization set, so row-level security keeps to the current organization; FR-AZ-004).</summary>
public sealed class PostgresDecisionStore(IDbSession session) : IDecisionStore
{
    public async Task AddAsync(DecisionRecord record, CancellationToken cancellationToken)
    {
        await using var command = Command(
            "INSERT INTO authz.decisions (id, organization_id, at, subject, action, decision, reasons, policy_versions, caller_type, caller_id) " +
            "VALUES (@id, @org, @at, @subject, @action, @decision, @reasons, @versions, @caller_type, @caller_id)");
        command.Parameters.AddWithValue("id", record.Id);
        command.Parameters.AddWithValue("org", record.Organization);
        command.Parameters.AddWithValue("at", record.At);
        command.Parameters.AddWithValue("subject", record.Subject);
        command.Parameters.AddWithValue("action", record.Action);
        command.Parameters.AddWithValue("decision", record.Decision);
        command.Parameters.Add(new NpgsqlParameter<string[]>("reasons", NpgsqlDbType.Array | NpgsqlDbType.Text) { TypedValue = [.. record.Reasons] });
        command.Parameters.Add(new NpgsqlParameter<string[]>("versions", NpgsqlDbType.Array | NpgsqlDbType.Text) { TypedValue = [.. record.PolicyVersions] });
        command.Parameters.AddWithValue("caller_type", record.CallerType);
        command.Parameters.Add(new NpgsqlParameter<Guid?>("caller_id", NpgsqlDbType.Uuid) { TypedValue = record.CallerId });
        await command.ExecuteNonQueryAsync(cancellationToken);
    }

    public async Task<IReadOnlyList<DecisionLogItemDto>> ListAsync(Guid? after, int limit, CancellationToken cancellationToken)
    {
        await using var command = Command(
            "SELECT id, at, subject, action, decision, policy_versions FROM authz.decisions WHERE (@after::uuid IS NULL OR id < @after) ORDER BY id DESC LIMIT @limit");
        command.Parameters.Add(new NpgsqlParameter<Guid?>("after", NpgsqlDbType.Uuid) { TypedValue = after });
        command.Parameters.AddWithValue("limit", limit);
        await using var reader = await command.ExecuteReaderAsync(cancellationToken);
        var rows = new List<DecisionLogItemDto>();
        while (await reader.ReadAsync(cancellationToken))
        {
            rows.Add(new DecisionLogItemDto(reader.GetGuid(0), reader.GetFieldValue<DateTimeOffset>(1), reader.GetGuid(2), reader.GetString(3), reader.GetString(4), reader.GetFieldValue<string[]>(5)));
        }

        return rows;
    }

    private NpgsqlCommand Command(string sql) => new(sql, session.Connection, session.Transaction);
}
