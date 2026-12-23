using Npgsql;
using NpgsqlTypes;
using Synvro.BuildingBlocks.Infrastructure.Persistence;
using Synvro.Modules.UnitsGroups.Application;
using Synvro.Modules.UnitsGroups.Domain;

namespace Synvro.Modules.UnitsGroups.Infrastructure;

/// <summary>Groups inside the command's unit of work: <c>synvro_app</c> with <c>app.organization_id</c> set, so row-level security limits every read and write to the current organization.</summary>
public sealed class PostgresGroupStore(IDbSession session) : IGroupStore
{
    private const string Columns = "id, unit_id, parent_id, name, depth, path, row_version, created_at";

    public async Task<bool> AddAsync(Guid organizationId, Group group, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(group);
        await using var cmd = Command("INSERT INTO units.groups (id, organization_id, unit_id, parent_id, name, depth, path) VALUES (@id, @org, @unit, @parent, @name, @depth, @path) ON CONFLICT DO NOTHING");
        cmd.Parameters.AddWithValue("id", group.Id);
        cmd.Parameters.AddWithValue("org", organizationId);
        cmd.Parameters.Add(new NpgsqlParameter("unit", NpgsqlDbType.Uuid) { Value = (object?)group.UnitId ?? DBNull.Value });
        cmd.Parameters.Add(new NpgsqlParameter("parent", NpgsqlDbType.Uuid) { Value = (object?)group.ParentId ?? DBNull.Value });
        cmd.Parameters.AddWithValue("name", group.Name);
        cmd.Parameters.AddWithValue("depth", (short)group.Depth);
        cmd.Parameters.AddWithValue("path", group.Path);
        return await cmd.ExecuteNonQueryAsync(cancellationToken) == 1;
    }

    public async Task<StoredGroup?> FindAsync(Guid groupId, bool forUpdate, CancellationToken cancellationToken)
    {
        await using var cmd = Command($"SELECT {Columns} FROM units.groups WHERE id = @id" + (forUpdate ? " FOR UPDATE" : string.Empty));
        cmd.Parameters.AddWithValue("id", groupId);
        await using var r = await cmd.ExecuteReaderAsync(cancellationToken);
        return await r.ReadAsync(cancellationToken) ? Read(r) : null;
    }

    public async Task<IReadOnlyList<StoredGroup>> ListAsync(int limit, Guid? after, IReadOnlyList<Guid>? onlyUnits, CancellationToken cancellationToken)
    {
        await using var cmd = Command($"SELECT {Columns} FROM units.groups WHERE (@after::uuid IS NULL OR id > @after) AND (@only::uuid[] IS NULL OR unit_id = ANY(@only)) ORDER BY id LIMIT @limit");
        cmd.Parameters.Add(new NpgsqlParameter("after", NpgsqlDbType.Uuid) { Value = (object?)after ?? DBNull.Value });
        cmd.Parameters.Add(new NpgsqlParameter("only", NpgsqlTypes.NpgsqlDbType.Array | NpgsqlTypes.NpgsqlDbType.Uuid) { Value = (object?)onlyUnits?.ToArray() ?? DBNull.Value });
        cmd.Parameters.AddWithValue("limit", limit);
        var rows = new List<StoredGroup>();
        await using var r = await cmd.ExecuteReaderAsync(cancellationToken);
        while (await r.ReadAsync(cancellationToken))
        {
            rows.Add(Read(r));
        }

        return rows;
    }

    public async Task<int> SubtreeHeightAsync(Group group, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(group);
        // The path is made of ids and slashes only, so the pattern needs no escaping.
        await using var cmd = Command("SELECT COALESCE(max(depth), @depth) FROM units.groups WHERE path LIKE @prefix");
        cmd.Parameters.AddWithValue("depth", (short)group.Depth);
        cmd.Parameters.AddWithValue("prefix", group.Path + "%");
        return Convert.ToInt32(await cmd.ExecuteScalarAsync(cancellationToken), System.Globalization.CultureInfo.InvariantCulture) - group.Depth + 1;
    }

    public async Task<bool> HasChildrenAsync(Guid groupId, CancellationToken cancellationToken)
    {
        await using var cmd = Command("SELECT EXISTS (SELECT 1 FROM units.groups WHERE parent_id = @id)");
        cmd.Parameters.AddWithValue("id", groupId);
        return (bool)(await cmd.ExecuteScalarAsync(cancellationToken))!;
    }

    public async Task<bool> RenameAsync(Group group, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(group);
        await using var cmd = Command("UPDATE units.groups SET name = @name, updated_at = now(), row_version = row_version + 1 WHERE id = @id");
        cmd.Parameters.AddWithValue("id", group.Id);
        cmd.Parameters.AddWithValue("name", group.Name);
        return await TryAsync(cmd, 1, cancellationToken);
    }

    public async Task LockTreeAsync(CancellationToken cancellationToken)
    {
        await using var cmd = Command("SELECT pg_advisory_xact_lock(hashtextextended('units.groups/' || current_setting('app.organization_id'), 0))");
        await cmd.ExecuteNonQueryAsync(cancellationToken);
    }

    public async Task<bool> MoveAsync(Group before, Group after, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(before);
        ArgumentNullException.ThrowIfNull(after);
        await using var cmd = Command(
            "UPDATE units.groups SET parent_id = CASE WHEN id = @id THEN @parent ELSE parent_id END, depth = depth + @shift, path = @newPath || substr(path, length(@oldPath) + 1), updated_at = now(), row_version = row_version + 1 WHERE path LIKE @prefix");
        cmd.Parameters.AddWithValue("id", before.Id);
        cmd.Parameters.Add(new NpgsqlParameter("parent", NpgsqlDbType.Uuid) { Value = (object?)after.ParentId ?? DBNull.Value });
        cmd.Parameters.AddWithValue("shift", (short)(after.Depth - before.Depth));
        cmd.Parameters.AddWithValue("newPath", after.Path);
        cmd.Parameters.AddWithValue("oldPath", before.Path);
        cmd.Parameters.AddWithValue("prefix", before.Path + "%");
        return await TryAsync(cmd, 1, cancellationToken);
    }

    public async Task<IReadOnlyList<string>> RolesAsync(Guid groupId, CancellationToken cancellationToken)
    {
        await using var cmd = Command("SELECT role_ref FROM units.group_role_links WHERE group_id = @id ORDER BY role_ref COLLATE \"C\"");
        cmd.Parameters.AddWithValue("id", groupId);
        return await StringsAsync(cmd, cancellationToken);
    }

    public async Task<IReadOnlyList<string>> EffectiveRolesAsync(Group group, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(group);
        // A group holds its own roles and those of every group it is inside: the groups whose path begins its own.
        await using var cmd = Command("SELECT DISTINCT l.role_ref FROM units.groups g JOIN units.group_role_links l ON l.group_id = g.id WHERE starts_with(@path, g.path)");
        cmd.Parameters.AddWithValue("path", group.Path);
        return await StringsAsync(cmd, cancellationToken);
    }

    public async Task<bool> IsMemberAsync(Guid groupId, Guid userId, CancellationToken cancellationToken)
    {
        await using var cmd = Command("SELECT EXISTS (SELECT 1 FROM units.group_members WHERE group_id = @group AND user_id = @user)");
        cmd.Parameters.AddWithValue("group", groupId);
        cmd.Parameters.AddWithValue("user", userId);
        return (bool)(await cmd.ExecuteScalarAsync(cancellationToken))!;
    }

    public async Task SetRolesAsync(Guid organizationId, Guid groupId, IReadOnlyCollection<string> roleRefs, Guid assignedBy, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(roleRefs);
        await using (var delete = Command("DELETE FROM units.group_role_links WHERE group_id = @id AND NOT (role_ref = ANY(@roles))"))
        {
            delete.Parameters.AddWithValue("id", groupId);
            delete.Parameters.AddWithValue("roles", roleRefs.ToArray());
            await delete.ExecuteNonQueryAsync(cancellationToken);
        }

        await using var insert = Command("INSERT INTO units.group_role_links (group_id, organization_id, role_ref, assigned_by) SELECT @id, @org, r, @by FROM unnest(@roles) AS r ON CONFLICT DO NOTHING");
        insert.Parameters.AddWithValue("id", groupId);
        insert.Parameters.AddWithValue("org", organizationId);
        insert.Parameters.AddWithValue("by", assignedBy);
        insert.Parameters.AddWithValue("roles", roleRefs.ToArray());
        await insert.ExecuteNonQueryAsync(cancellationToken);
    }

    private static async Task<IReadOnlyList<string>> StringsAsync(NpgsqlCommand cmd, CancellationToken cancellationToken)
    {
        var rows = new List<string>();
        await using var r = await cmd.ExecuteReaderAsync(cancellationToken);
        while (await r.ReadAsync(cancellationToken))
        {
            rows.Add(r.GetString(0));
        }

        return rows;
    }

    public async Task DeleteAsync(Guid groupId, CancellationToken cancellationToken)
    {
        await using var applications = Command("DELETE FROM units.group_application_links WHERE group_id = @id");
        applications.Parameters.AddWithValue("id", groupId);
        await applications.ExecuteNonQueryAsync(cancellationToken);
        await using var links = Command("DELETE FROM units.group_role_links WHERE group_id = @id");
        links.Parameters.AddWithValue("id", groupId);
        await links.ExecuteNonQueryAsync(cancellationToken);
        await using var members = Command("DELETE FROM units.group_members WHERE group_id = @id");
        members.Parameters.AddWithValue("id", groupId);
        await members.ExecuteNonQueryAsync(cancellationToken);
        await using var cmd = Command("DELETE FROM units.groups WHERE id = @id");
        cmd.Parameters.AddWithValue("id", groupId);
        await cmd.ExecuteNonQueryAsync(cancellationToken);
    }

    public async Task<bool> AddMemberAsync(Guid organizationId, Guid groupId, Guid userId, CancellationToken cancellationToken)
    {
        await using var cmd = Command("INSERT INTO units.group_members (group_id, organization_id, user_id) VALUES (@group, @org, @user) ON CONFLICT DO NOTHING");
        cmd.Parameters.AddWithValue("group", groupId);
        cmd.Parameters.AddWithValue("org", organizationId);
        cmd.Parameters.AddWithValue("user", userId);
        return await cmd.ExecuteNonQueryAsync(cancellationToken) == 1;
    }

    public async Task RemoveMemberAsync(Guid groupId, Guid userId, CancellationToken cancellationToken)
    {
        await using var cmd = Command("DELETE FROM units.group_members WHERE group_id = @group AND user_id = @user");
        cmd.Parameters.AddWithValue("group", groupId);
        cmd.Parameters.AddWithValue("user", userId);
        await cmd.ExecuteNonQueryAsync(cancellationToken);
    }

    public async Task<IReadOnlyList<GroupMemberDto>> ListMembersAsync(Guid groupId, int limit, Guid? after, CancellationToken cancellationToken)
    {
        await using var cmd = Command("SELECT user_id FROM units.group_members WHERE group_id = @group AND (@after::uuid IS NULL OR user_id > @after) ORDER BY user_id LIMIT @limit");
        cmd.Parameters.AddWithValue("group", groupId);
        cmd.Parameters.Add(new NpgsqlParameter("after", NpgsqlDbType.Uuid) { Value = (object?)after ?? DBNull.Value });
        cmd.Parameters.AddWithValue("limit", limit);
        var rows = new List<GroupMemberDto>();
        await using var r = await cmd.ExecuteReaderAsync(cancellationToken);
        while (await r.ReadAsync(cancellationToken))
        {
            rows.Add(new GroupMemberDto(r.GetGuid(0)));
        }

        return rows;
    }

    private static StoredGroup Read(NpgsqlDataReader r) =>
        new(new Group(r.GetGuid(0), r.IsDBNull(1) ? null : r.GetGuid(1), r.IsDBNull(2) ? null : r.GetGuid(2), r.GetString(3), r.GetInt16(4), r.GetString(5)), r.GetInt32(6), r.GetFieldValue<DateTimeOffset>(7));

    /// <summary>Runs an update that may break the sibling-name rule: a unique violation is "false", not an error.</summary>
    private static async Task<bool> TryAsync(NpgsqlCommand cmd, int atLeast, CancellationToken cancellationToken)
    {
        try
        {
            return await cmd.ExecuteNonQueryAsync(cancellationToken) >= atLeast;
        }
        catch (PostgresException ex) when (ex.SqlState == PostgresErrorCodes.UniqueViolation)
        {
            return false;
        }
    }

    private NpgsqlCommand Command(string sql) => new(sql, session.Connection, session.Transaction);
    public async Task<IReadOnlyList<Guid>> ApplicationsAsync(Guid groupId, CancellationToken cancellationToken)
    {
        await using var cmd = Command("SELECT application_id FROM units.group_application_links WHERE group_id = @id ORDER BY application_id");
        cmd.Parameters.AddWithValue("id", groupId);
        var ids = new List<Guid>();
        await using var r = await cmd.ExecuteReaderAsync(cancellationToken);
        while (await r.ReadAsync(cancellationToken))
        {
            ids.Add(r.GetGuid(0));
        }

        return ids;
    }

    public async Task SetApplicationsAsync(Guid organizationId, Guid groupId, IReadOnlyList<Guid> applicationIds, Guid assignedBy, CancellationToken cancellationToken)
    {
        await using (var delete = Command("DELETE FROM units.group_application_links WHERE group_id = @id AND NOT (application_id = ANY(@keep))"))
        {
            delete.Parameters.AddWithValue("id", groupId);
            delete.Parameters.AddWithValue("keep", applicationIds.ToArray());
            await delete.ExecuteNonQueryAsync(cancellationToken);
        }

        await using var insert = Command("INSERT INTO units.group_application_links (group_id, organization_id, application_id, assigned_by) SELECT @id, @org, a, @by FROM unnest(@apps) a ON CONFLICT DO NOTHING");
        insert.Parameters.AddWithValue("id", groupId);
        insert.Parameters.AddWithValue("org", organizationId);
        insert.Parameters.AddWithValue("by", assignedBy);
        insert.Parameters.AddWithValue("apps", applicationIds.ToArray());
        await insert.ExecuteNonQueryAsync(cancellationToken);
    }

}
