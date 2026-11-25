using Npgsql;
using Synvro.BuildingBlocks.Infrastructure.Persistence;
using Synvro.Modules.Authorization.Application.Roles;
using Synvro.Modules.Authorization.Contracts;

namespace Synvro.Modules.Authorization.Infrastructure;

/// <summary>Reads custom roles and assignments inside the query's unit of work (<c>synvro_app</c>, RLS on the current organization).</summary>
public sealed class PostgresRoleQueryReader(IDbSession session) : IRoleReader
{
    public async Task<IReadOnlyList<RoleDto>> ListCustomAsync(Guid? after, int limit, CancellationToken cancellationToken) => await QueryAsync(after, null, limit, cancellationToken);

    public async Task<RoleDto?> GetCustomAsync(Guid roleId, CancellationToken cancellationToken)
    {
        var rows = await QueryAsync(null, roleId, 1, cancellationToken);
        return rows.Count > 0 ? rows[0] : null;
    }

    public async Task<IReadOnlyList<string>> RolesOfAsync(string subjectType, Guid subjectId, CancellationToken cancellationToken)
    {
        await using var cmd = new NpgsqlCommand(
            "SELECT DISTINCT role_ref FROM authz.role_assignments WHERE subject_type = @type AND subject_id = @subject AND scope_type = 'organization'", session.Connection, session.Transaction);
        cmd.Parameters.AddWithValue("type", subjectType);
        cmd.Parameters.AddWithValue("subject", subjectId);
        await using var r = await cmd.ExecuteReaderAsync(cancellationToken);
        var list = new List<string>();
        while (await r.ReadAsync(cancellationToken))
        {
            list.Add(r.GetString(0));
        }

        return list;
    }

    private async Task<IReadOnlyList<RoleDto>> QueryAsync(Guid? after, Guid? id, int limit, CancellationToken cancellationToken)
    {
        var roles = new List<(Guid Id, string Name, Guid? Parent, int Version)>();
        await using (var cmd = new NpgsqlCommand(
            "SELECT id, name, parent_role_id, row_version FROM authz.roles WHERE built_in = false AND (@id::uuid IS NULL OR id = @id::uuid) AND (@after::uuid IS NULL OR id > @after::uuid) ORDER BY id LIMIT @limit",
            session.Connection, session.Transaction))
        {
            cmd.Parameters.Add(new NpgsqlParameter("id", NpgsqlTypes.NpgsqlDbType.Uuid) { Value = (object?)id ?? DBNull.Value });
            cmd.Parameters.Add(new NpgsqlParameter("after", NpgsqlTypes.NpgsqlDbType.Uuid) { Value = (object?)after ?? DBNull.Value });
            cmd.Parameters.AddWithValue("limit", limit);
            await using var r = await cmd.ExecuteReaderAsync(cancellationToken);
            while (await r.ReadAsync(cancellationToken))
            {
                roles.Add((r.GetGuid(0), r.GetString(1), r.IsDBNull(2) ? null : r.GetGuid(2), r.GetInt32(3)));
            }
        }

        var permissions = new Dictionary<Guid, List<string>>();
        if (roles.Count > 0)
        {
            await using var cmd = new NpgsqlCommand("SELECT role_id, permission_key FROM authz.role_permissions WHERE role_id = ANY(@ids) ORDER BY permission_key", session.Connection, session.Transaction);
            cmd.Parameters.AddWithValue("ids", roles.Select(x => x.Id).ToArray());
            await using var r = await cmd.ExecuteReaderAsync(cancellationToken);
            while (await r.ReadAsync(cancellationToken))
            {
                (permissions.TryGetValue(r.GetGuid(0), out var list) ? list : permissions[r.GetGuid(0)] = []).Add(r.GetString(1));
            }
        }

        return [.. roles.Select(x => new RoleDto(x.Id.ToString(), x.Name, x.Parent?.ToString(), permissions.TryGetValue(x.Id, out var p) ? p : [], false, x.Version))];
    }
}
