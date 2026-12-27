using System.Text.Json;
using Npgsql;
using NpgsqlTypes;
using Synvro.BuildingBlocks.Infrastructure.Persistence;
using Synvro.Modules.Authorization.Application.Policies;

namespace Synvro.Modules.Authorization.Infrastructure;

/// <summary>Policies inside the unit of work: <c>synvro_app</c> with <c>app.organization_id</c> set, so row-level security keeps to the current organization.</summary>
public sealed class PostgresPolicyStore(IDbSession session) : IPolicyStore
{
    private const string Select = "SELECT id, key, description, active_version, row_version FROM authz.policies";

    public async Task<bool> AddAsync(Guid organization, Guid id, string key, string? description, CancellationToken cancellationToken)
    {
        await using var command = Command(
            "INSERT INTO authz.policies (id, organization_id, key, description) VALUES (@id, @org, @key, @description) ON CONFLICT (organization_id, key) DO NOTHING");
        command.Parameters.AddWithValue("id", id);
        command.Parameters.AddWithValue("org", organization);
        command.Parameters.AddWithValue("key", key);
        command.Parameters.Add(Text("description", description));
        return await command.ExecuteNonQueryAsync(cancellationToken) == 1;
    }

    public async Task<PolicyDto?> FindAsync(Guid id, bool forUpdate, CancellationToken cancellationToken)
    {
        await using var command = Command(Select + " WHERE id = @id" + (forUpdate ? " FOR UPDATE" : string.Empty));
        command.Parameters.AddWithValue("id", id);
        var found = await ReadAsync(command, cancellationToken);
        return found.Count == 0 ? null : found[0];
    }

    public async Task<IReadOnlyList<PolicyDto>> ListAsync(string? after, int limit, CancellationToken cancellationToken)
    {
        await using var command = Command(Select + " WHERE @after::text IS NULL OR key COLLATE \"C\" > @after ORDER BY key COLLATE \"C\" LIMIT @limit");
        command.Parameters.Add(Text("after", after));
        command.Parameters.AddWithValue("limit", limit);
        return await ReadAsync(command, cancellationToken);
    }

    public async Task<bool> UpdateAsync(Guid id, string? description, int expectedVersion, CancellationToken cancellationToken)
    {
        await using var command = Command("UPDATE authz.policies SET description = @description, updated_at = now(), row_version = row_version + 1 WHERE id = @id AND row_version = @version");
        command.Parameters.AddWithValue("id", id);
        command.Parameters.AddWithValue("version", expectedVersion);
        command.Parameters.Add(Text("description", description));
        return await command.ExecuteNonQueryAsync(cancellationToken) == 1;
    }

    public async Task DeleteAsync(Guid id, CancellationToken cancellationToken)
    {
        await using var command = Command("DELETE FROM authz.policies WHERE id = @id");
        command.Parameters.AddWithValue("id", id);
        await command.ExecuteNonQueryAsync(cancellationToken);
    }

    public async Task<int> AddVersionAsync(Guid organization, Guid policy, string state, string definition, string hash, Guid createdBy, DateTimeOffset at, CancellationToken cancellationToken)
    {
        await using var command = Command(
            """
            INSERT INTO authz.policy_versions (policy_id, organization_id, version, state, definition_jsonb, hash, created_by, created_at)
            SELECT @policy, @org, COALESCE(max(version), 0) + 1, @state, @definition, @hash, @by, @at FROM authz.policy_versions WHERE policy_id = @policy
            RETURNING version
            """);
        command.Parameters.AddWithValue("policy", policy);
        command.Parameters.AddWithValue("org", organization);
        command.Parameters.AddWithValue("state", state);
        command.Parameters.Add(new NpgsqlParameter("definition", NpgsqlDbType.Jsonb) { Value = definition });
        command.Parameters.AddWithValue("hash", hash);
        command.Parameters.AddWithValue("by", createdBy);
        command.Parameters.AddWithValue("at", at);
        return (int)(await command.ExecuteScalarAsync(cancellationToken))!;
    }

    public async Task<IReadOnlyList<PublishedPolicy>> PublishedAsync(CancellationToken cancellationToken)
    {
        await using var command = Command("SELECT p.key, pv.version, pv.definition_jsonb::text FROM authz.policies p JOIN authz.policy_versions pv ON pv.policy_id = p.id WHERE pv.state = 'Published' ORDER BY p.key COLLATE \"C\"");
        await using var reader = await command.ExecuteReaderAsync(cancellationToken);
        var rows = new List<PublishedPolicy>();
        while (await reader.ReadAsync(cancellationToken))
        {
            rows.Add(new PublishedPolicy(reader.GetString(0), reader.GetInt32(1), reader.GetString(2)));
        }

        return rows;
    }

    public async Task<PolicyVersionDto?> VersionAsync(Guid policy, int version, CancellationToken cancellationToken)
    {
        await using var command = Command("SELECT version, state, definition_jsonb::text, hash, created_at FROM authz.policy_versions WHERE policy_id = @policy AND version = @version");
        command.Parameters.AddWithValue("policy", policy);
        command.Parameters.AddWithValue("version", version);
        await using var reader = await command.ExecuteReaderAsync(cancellationToken);
        return await reader.ReadAsync(cancellationToken)
            ? new PolicyVersionDto(reader.GetInt32(0), reader.GetString(1), JsonSerializer.Deserialize<JsonElement>(reader.GetString(2)), reader.GetString(3), reader.GetFieldValue<DateTimeOffset>(4))
            : null;
    }

    public async Task SetStateAsync(Guid policy, int version, string state, CancellationToken cancellationToken)
    {
        await using var command = Command("UPDATE authz.policy_versions SET state = @state WHERE policy_id = @policy AND version = @version");
        command.Parameters.AddWithValue("policy", policy);
        command.Parameters.AddWithValue("version", version);
        command.Parameters.AddWithValue("state", state);
        await command.ExecuteNonQueryAsync(cancellationToken);
    }

    public async Task PublishAsync(Guid policy, int version, CancellationToken cancellationToken)
    {
        // Two statements: the unique index on the published version is checked row by row.
        await using (var supersede = Command("UPDATE authz.policy_versions SET state = 'Superseded' WHERE policy_id = @policy AND state = 'Published'"))
        {
            supersede.Parameters.AddWithValue("policy", policy);
            await supersede.ExecuteNonQueryAsync(cancellationToken);
        }

        await SetStateAsync(policy, version, PolicyStates.Published, cancellationToken);
        await using var command = Command("UPDATE authz.policies SET active_version = @version, updated_at = now(), row_version = row_version + 1 WHERE id = @policy");
        command.Parameters.AddWithValue("policy", policy);
        command.Parameters.AddWithValue("version", version);
        await command.ExecuteNonQueryAsync(cancellationToken);
    }

    private static async Task<List<PolicyDto>> ReadAsync(NpgsqlCommand command, CancellationToken cancellationToken)
    {
        var found = new List<PolicyDto>();
        await using var reader = await command.ExecuteReaderAsync(cancellationToken);
        while (await reader.ReadAsync(cancellationToken))
        {
            found.Add(new PolicyDto(reader.GetGuid(0), reader.GetString(1), reader.IsDBNull(2) ? null : reader.GetString(2), reader.IsDBNull(3) ? null : reader.GetInt32(3), reader.GetInt32(4)));
        }

        return found;
    }

    private static NpgsqlParameter Text(string name, string? value) => new(name, NpgsqlDbType.Text) { Value = (object?)value ?? DBNull.Value };

    private NpgsqlCommand Command(string sql) => new(sql, session.Connection, session.Transaction);
}
