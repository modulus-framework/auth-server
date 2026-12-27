using Npgsql;
using Synvro.BuildingBlocks.Infrastructure.Persistence;
using Synvro.Modules.Authorization.Application.ApplicationPermissions;
using Synvro.Modules.Authorization.Domain;

namespace Synvro.Modules.Authorization.Infrastructure;

/// <summary>Application permissions inside the unit of work: <c>synvro_app</c> with <c>app.organization_id</c> set, so row-level security keeps to the current organization (FR-AZ-006).</summary>
public sealed class PostgresApplicationPermissionStore(IDbSession session) : IApplicationPermissionStore
{
    public async Task<IReadOnlyList<PermissionRegistration>> ListAsync(CancellationToken cancellationToken)
    {
        await using var command = Command("SELECT key, description, application_id FROM authz.application_permissions ORDER BY key COLLATE \"C\"");
        await using var reader = await command.ExecuteReaderAsync(cancellationToken);
        var rows = new List<PermissionRegistration>();
        while (await reader.ReadAsync(cancellationToken))
        {
            rows.Add(new PermissionRegistration(reader.GetString(0), reader.IsDBNull(1) ? null : reader.GetString(1), reader.IsDBNull(2) ? null : reader.GetGuid(2)));
        }

        return rows;
    }

    public async Task<bool> AddAsync(Guid organization, PermissionRegistration permission, CancellationToken cancellationToken)
    {
        await using var command = Command(
            "INSERT INTO authz.application_permissions (organization_id, key, description, application_id) VALUES (@org, @key, @description, @application) ON CONFLICT (organization_id, key) DO NOTHING");
        command.Parameters.AddWithValue("org", organization);
        command.Parameters.AddWithValue("key", permission.Key);
        command.Parameters.Add(new NpgsqlParameter<string?>("description", NpgsqlTypes.NpgsqlDbType.Text) { TypedValue = permission.Description });
        command.Parameters.Add(new NpgsqlParameter<Guid?>("application", NpgsqlTypes.NpgsqlDbType.Uuid) { TypedValue = permission.ApplicationId });
        return await command.ExecuteNonQueryAsync(cancellationToken) == 1;
    }

    public async Task<bool> DeleteAsync(string key, CancellationToken cancellationToken)
    {
        await using var command = Command("DELETE FROM authz.application_permissions WHERE key = @key");
        command.Parameters.AddWithValue("key", key);
        return await command.ExecuteNonQueryAsync(cancellationToken) == 1;
    }

    private NpgsqlCommand Command(string sql) => new(sql, session.Connection, session.Transaction);
}
