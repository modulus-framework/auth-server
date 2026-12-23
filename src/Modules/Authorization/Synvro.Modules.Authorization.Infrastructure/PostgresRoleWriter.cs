using Npgsql;
using NpgsqlTypes;
using Synvro.BuildingBlocks.Infrastructure.Persistence;
using Synvro.Modules.Authorization.Application.Roles;
using Synvro.Modules.UnitsGroups.Contracts;

namespace Synvro.Modules.Authorization.Infrastructure;

/// <summary>Writes custom roles and assignments inside the command's unit of work: <c>synvro_app</c> with <c>app.organization_id</c> set, so RLS (WITH CHECK) rejects any other organization.</summary>
public sealed class PostgresRoleWriter(IDbSession session, IEnumerable<IGroupRoleUsage> groups) : IRoleWriter
{
    public async Task HoldRolesAsync(IReadOnlyCollection<Guid> roleIds, CancellationToken cancellationToken)
    {
        await using var cmd = Command("SELECT id FROM authz.roles WHERE id = ANY(@ids) FOR SHARE");
        cmd.Parameters.AddWithValue("ids", roleIds.ToArray());
        await cmd.ExecuteNonQueryAsync(cancellationToken);
    }

    public async Task<bool> AddRoleAsync(Guid organizationId, Guid roleId, string name, string? parentId, IReadOnlyCollection<string> permissions, CancellationToken cancellationToken)
    {
        await using (var cmd = Command("INSERT INTO authz.roles (id, organization_id, name, parent_role_id) VALUES (@id, @org, @name, @parent) ON CONFLICT DO NOTHING"))
        {
            cmd.Parameters.AddWithValue("id", roleId);
            cmd.Parameters.AddWithValue("org", organizationId);
            cmd.Parameters.AddWithValue("name", name);
            cmd.Parameters.Add(new NpgsqlParameter("parent", NpgsqlDbType.Uuid) { Value = parentId is null ? DBNull.Value : Guid.Parse(parentId) });
            if (await cmd.ExecuteNonQueryAsync(cancellationToken) == 0)
            {
                return false;
            }
        }

        foreach (var permission in permissions)
        {
            await using var cmd = Command("INSERT INTO authz.role_permissions (role_id, organization_id, permission_key) VALUES (@role, @org, @key)");
            cmd.Parameters.AddWithValue("role", roleId);
            cmd.Parameters.AddWithValue("org", organizationId);
            cmd.Parameters.AddWithValue("key", permission);
            await cmd.ExecuteNonQueryAsync(cancellationToken);
        }

        return true;
    }

    public async Task<RoleChange> UpdateRoleAsync(Guid organizationId, Guid roleId, string? name, IReadOnlyCollection<string>? permissions, bool setParent, Guid? parentId, int expectedVersion, CancellationToken cancellationToken)
    {
        try
        {
            await using var cmd = Command("UPDATE authz.roles SET name = COALESCE(@name, name), parent_role_id = CASE WHEN @setParent THEN @parent::uuid ELSE parent_role_id END, updated_at = now(), row_version = row_version + 1 WHERE id = @id AND organization_id = @org AND built_in = false AND row_version = @version");
            cmd.Parameters.AddWithValue("setParent", setParent);
            cmd.Parameters.Add(new NpgsqlParameter("parent", NpgsqlDbType.Uuid) { Value = (object?)parentId ?? DBNull.Value });
            cmd.Parameters.AddWithValue("version", expectedVersion);
            cmd.Parameters.Add(new NpgsqlParameter("name", NpgsqlDbType.Text) { Value = (object?)name ?? DBNull.Value });
            cmd.Parameters.AddWithValue("id", roleId);
            cmd.Parameters.AddWithValue("org", organizationId);
            if (await cmd.ExecuteNonQueryAsync(cancellationToken) == 0)
            {
                // Either the role is not this organization's, or somebody changed it since the caller read it.
                await using var exists = Command("SELECT 1 FROM authz.roles WHERE id = @id AND organization_id = @org AND built_in = false");
                exists.Parameters.AddWithValue("id", roleId);
                exists.Parameters.AddWithValue("org", organizationId);
                return await exists.ExecuteScalarAsync(cancellationToken) is null ? RoleChange.NotFound : RoleChange.Stale;
            }
        }
        catch (PostgresException e) when (e.SqlState == PostgresErrorCodes.UniqueViolation)
        {
            return RoleChange.NameTaken;
        }

        if (permissions is not null)
        {
            await using (var delete = Command("DELETE FROM authz.role_permissions WHERE role_id = @role AND organization_id = @org"))
            {
                delete.Parameters.AddWithValue("role", roleId);
                delete.Parameters.AddWithValue("org", organizationId);
                await delete.ExecuteNonQueryAsync(cancellationToken);
            }

            foreach (var permission in permissions)
            {
                await using var insert = Command("INSERT INTO authz.role_permissions (role_id, organization_id, permission_key) VALUES (@role, @org, @key)");
                insert.Parameters.AddWithValue("role", roleId);
                insert.Parameters.AddWithValue("org", organizationId);
                insert.Parameters.AddWithValue("key", permission);
                await insert.ExecuteNonQueryAsync(cancellationToken);
            }
        }

        return RoleChange.Done;
    }

    public async Task<RoleChange> DeleteRoleAsync(Guid organizationId, Guid roleId, CancellationToken cancellationToken)
    {
        await using (var exists = Command("SELECT 1 FROM authz.roles WHERE id = @id AND organization_id = @org AND built_in = false FOR UPDATE"))
        {
            exists.Parameters.AddWithValue("id", roleId);
            exists.Parameters.AddWithValue("org", organizationId);
            if (await exists.ExecuteScalarAsync(cancellationToken) is null)
            {
                return RoleChange.NotFound;
            }
        }

        await using (var used = Command(
            "SELECT EXISTS (SELECT 1 FROM authz.role_assignments WHERE organization_id = @org AND role_ref = @ref) OR EXISTS (SELECT 1 FROM authz.roles WHERE parent_role_id = @id)"))
        {
            used.Parameters.AddWithValue("org", organizationId);
            used.Parameters.AddWithValue("ref", roleId.ToString());
            used.Parameters.AddWithValue("id", roleId);
            if ((bool)(await used.ExecuteScalarAsync(cancellationToken))!)
            {
                return RoleChange.InUse;
            }
        }

        foreach (var usage in groups)
        {
            if (await usage.IsLinkedAsync(roleId.ToString(), cancellationToken))
            {
                return RoleChange.InUse;
            }
        }

        await using var delete = Command("DELETE FROM authz.roles WHERE id = @id AND organization_id = @org");
        delete.Parameters.AddWithValue("id", roleId);
        delete.Parameters.AddWithValue("org", organizationId);
        await delete.ExecuteNonQueryAsync(cancellationToken);
        return RoleChange.Done;
    }

    public async Task LockSubjectAsync(Guid organizationId, string subjectType, Guid subjectId, CancellationToken cancellationToken)
    {
        await using var cmd = Command("SELECT pg_advisory_xact_lock(hashtextextended(@key, 0))");
        cmd.Parameters.AddWithValue("key", $"authz.role_assignments/{organizationId}/{subjectType}/{subjectId}");
        await cmd.ExecuteNonQueryAsync(cancellationToken);
    }

    public async Task<bool> AssignAsync(Guid organizationId, string subjectType, Guid subjectId, string roleRef, Guid assignedBy, CancellationToken cancellationToken)
    {
        await using var cmd = Command(
            "INSERT INTO authz.role_assignments (id, organization_id, subject_type, subject_id, role_ref, assigned_by) VALUES (@id, @org, @type, @subject, @role, @by) ON CONFLICT DO NOTHING");
        cmd.Parameters.AddWithValue("id", Guid.CreateVersion7());
        cmd.Parameters.AddWithValue("org", organizationId);
        cmd.Parameters.AddWithValue("type", subjectType);
        cmd.Parameters.AddWithValue("subject", subjectId);
        cmd.Parameters.AddWithValue("role", roleRef);
        cmd.Parameters.AddWithValue("by", assignedBy);
        return await cmd.ExecuteNonQueryAsync(cancellationToken) == 1;
    }

    public async Task<bool> UnassignAsync(Guid organizationId, string subjectType, Guid subjectId, string roleRef, CancellationToken cancellationToken)
    {
        await using var cmd = Command(
            "DELETE FROM authz.role_assignments WHERE organization_id = @org AND subject_type = @type AND subject_id = @subject AND role_ref = @role AND scope_type = 'organization'");
        cmd.Parameters.AddWithValue("org", organizationId);
        cmd.Parameters.AddWithValue("type", subjectType);
        cmd.Parameters.AddWithValue("subject", subjectId);
        cmd.Parameters.AddWithValue("role", roleRef);
        return await cmd.ExecuteNonQueryAsync(cancellationToken) > 0;
    }

    public async Task<IReadOnlyList<Guid>> PersonHoldersAsync(Guid organizationId, string roleRef, CancellationToken cancellationToken)
    {
        await using var cmd = Command("SELECT subject_id FROM authz.role_assignments WHERE organization_id = @org AND role_ref = @role AND scope_type = 'organization' AND subject_type <> 'client' FOR UPDATE");
        cmd.Parameters.AddWithValue("org", organizationId);
        cmd.Parameters.AddWithValue("role", roleRef);
        var holders = new List<Guid>();
        await using var reader = await cmd.ExecuteReaderAsync(cancellationToken);
        while (await reader.ReadAsync(cancellationToken))
        {
            holders.Add(reader.GetGuid(0));
        }

        return holders;
    }

    private NpgsqlCommand Command(string sql) => new(sql, session.Connection, session.Transaction);
}
