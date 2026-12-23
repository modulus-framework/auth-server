using Npgsql;
using Synvro.BuildingBlocks.Infrastructure.Persistence;
using Synvro.Modules.UnitsGroups.Application;
using Synvro.Modules.UnitsGroups.Domain;

namespace Synvro.Modules.UnitsGroups.Infrastructure;

/// <summary>Units inside the command's unit of work: <c>synvro_app</c> with <c>app.organization_id</c> set, so row-level security limits every read and write to the current organization.</summary>
public sealed class PostgresUnitStore(IDbSession session) : IUnitStore
{
    public async Task<bool> AddAsync(Guid organizationId, Unit unit, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(unit);
        await using var cmd = Command("INSERT INTO units.units (id, organization_id, parent_id, name, status, depth, path) VALUES (@id, @org, @parent, @name, @status, @depth, @path) ON CONFLICT DO NOTHING");
        cmd.Parameters.AddWithValue("id", unit.Id);
        cmd.Parameters.AddWithValue("org", organizationId);
        cmd.Parameters.AddWithValue("parent", (object?)unit.ParentId ?? DBNull.Value);
        cmd.Parameters.AddWithValue("name", unit.Name);
        cmd.Parameters.AddWithValue("status", unit.Status.ToString());
        cmd.Parameters.AddWithValue("depth", (short)unit.Depth);
        cmd.Parameters.AddWithValue("path", unit.Path);
        return await cmd.ExecuteNonQueryAsync(cancellationToken) == 1;
    }

    public async Task<StoredUnit?> FindAsync(Guid unitId, bool forUpdate, CancellationToken cancellationToken)
    {
        await using var cmd = Command("SELECT id, parent_id, name, status, depth, path, row_version, created_at FROM units.units WHERE id = @id" + (forUpdate ? " FOR UPDATE" : string.Empty));
        cmd.Parameters.AddWithValue("id", unitId);
        await using var r = await cmd.ExecuteReaderAsync(cancellationToken);
        return await r.ReadAsync(cancellationToken) ? Read(r) : null;
    }

    public async Task<IReadOnlyList<StoredUnit>> ListAsync(int limit, Guid? after, IReadOnlyList<Guid>? only, CancellationToken cancellationToken)
    {
        await using var cmd = Command("SELECT id, parent_id, name, status, depth, path, row_version, created_at FROM units.units WHERE (@after::uuid IS NULL OR id > @after) AND (@only::uuid[] IS NULL OR id = ANY(@only)) ORDER BY id LIMIT @limit");
        cmd.Parameters.Add(new NpgsqlParameter("after", NpgsqlTypes.NpgsqlDbType.Uuid) { Value = (object?)after ?? DBNull.Value });
        cmd.Parameters.Add(new NpgsqlParameter("only", NpgsqlTypes.NpgsqlDbType.Array | NpgsqlTypes.NpgsqlDbType.Uuid) { Value = (object?)only?.ToArray() ?? DBNull.Value });
        cmd.Parameters.AddWithValue("limit", limit);
        var rows = new List<StoredUnit>();
        await using var r = await cmd.ExecuteReaderAsync(cancellationToken);
        while (await r.ReadAsync(cancellationToken))
        {
            rows.Add(Read(r));
        }

        return rows;
    }

    private static StoredUnit Read(NpgsqlDataReader r) =>
        new(new Unit(r.GetGuid(0), r.IsDBNull(1) ? null : r.GetGuid(1), r.GetString(2), Enum.Parse<UnitStatus>(r.GetString(3)), r.GetInt16(4), r.GetString(5)), r.GetInt32(6), r.GetFieldValue<DateTimeOffset>(7));

    public async Task<bool> UpsertMemberAsync(Guid organizationId, Guid unitId, Guid userId, string role, CancellationToken cancellationToken)
    {
        // xmax is zero on a row this statement inserted and not zero on one it updated.
        await using var cmd = Command(
            "INSERT INTO units.unit_members (unit_id, organization_id, user_id, role) VALUES (@unit, @org, @user, @role) ON CONFLICT (unit_id, user_id) DO UPDATE SET role = EXCLUDED.role RETURNING (xmax = 0)");
        cmd.Parameters.AddWithValue("unit", unitId);
        cmd.Parameters.AddWithValue("org", organizationId);
        cmd.Parameters.AddWithValue("user", userId);
        cmd.Parameters.AddWithValue("role", role);
        return (bool)(await cmd.ExecuteScalarAsync(cancellationToken))!;
    }

    public async Task RemoveMemberAsync(Guid unitId, Guid userId, CancellationToken cancellationToken)
    {
        await using var cmd = Command("DELETE FROM units.unit_members WHERE unit_id = @unit AND user_id = @user");
        cmd.Parameters.AddWithValue("unit", unitId);
        cmd.Parameters.AddWithValue("user", userId);
        await cmd.ExecuteNonQueryAsync(cancellationToken);
    }

    public async Task<IReadOnlyList<UnitMemberDto>> ListMembersAsync(Guid unitId, int limit, Guid? after, CancellationToken cancellationToken)
    {
        await using var cmd = Command("SELECT user_id, role FROM units.unit_members WHERE unit_id = @unit AND (@after::uuid IS NULL OR user_id > @after) ORDER BY user_id LIMIT @limit");
        cmd.Parameters.AddWithValue("unit", unitId);
        cmd.Parameters.Add(new NpgsqlParameter("after", NpgsqlTypes.NpgsqlDbType.Uuid) { Value = (object?)after ?? DBNull.Value });
        cmd.Parameters.AddWithValue("limit", limit);
        var rows = new List<UnitMemberDto>();
        await using var r = await cmd.ExecuteReaderAsync(cancellationToken);
        while (await r.ReadAsync(cancellationToken))
        {
            rows.Add(new UnitMemberDto(r.GetGuid(0), r.GetString(1)));
        }

        return rows;
    }

    public async Task<bool> HasChildrenAsync(Guid unitId, CancellationToken cancellationToken)
    {
        await using var cmd = Command("SELECT EXISTS (SELECT 1 FROM units.units WHERE parent_id = @id)");
        cmd.Parameters.AddWithValue("id", unitId);
        return (bool)(await cmd.ExecuteScalarAsync(cancellationToken))!;
    }

    public async Task<bool> HasGroupsAsync(Guid unitId, CancellationToken cancellationToken)
    {
        await using var cmd = Command("SELECT EXISTS (SELECT 1 FROM units.groups WHERE unit_id = @id)");
        cmd.Parameters.AddWithValue("id", unitId);
        return (bool)(await cmd.ExecuteScalarAsync(cancellationToken))!;
    }

    public async Task<int> CountMembersAsync(Guid unitId, CancellationToken cancellationToken)
    {
        await using var cmd = Command("SELECT count(*) FROM units.unit_members WHERE unit_id = @id");
        cmd.Parameters.AddWithValue("id", unitId);
        return Convert.ToInt32(await cmd.ExecuteScalarAsync(cancellationToken), System.Globalization.CultureInfo.InvariantCulture);
    }

    public async Task<int> MoveMembersAsync(Guid organizationId, Guid fromUnitId, Guid toUnitId, CancellationToken cancellationToken)
    {
        // A person in both units keeps the higher role: 'unit-admin' is above 'member'.
        await using var insert = Command(
            "INSERT INTO units.unit_members (unit_id, organization_id, user_id, role) SELECT @to, organization_id, user_id, role FROM units.unit_members WHERE unit_id = @from ON CONFLICT (unit_id, user_id) DO UPDATE SET role = CASE WHEN EXCLUDED.role = 'unit-admin' OR units.unit_members.role = 'unit-admin' THEN 'unit-admin' ELSE 'member' END");
        insert.Parameters.AddWithValue("to", toUnitId);
        insert.Parameters.AddWithValue("from", fromUnitId);
        await insert.ExecuteNonQueryAsync(cancellationToken);
        await using var delete = Command("DELETE FROM units.unit_members WHERE unit_id = @from");
        delete.Parameters.AddWithValue("from", fromUnitId);
        return await delete.ExecuteNonQueryAsync(cancellationToken);
    }

    public async Task DeleteAsync(Guid unitId, CancellationToken cancellationToken)
    {
        await using var invitations = Command("DELETE FROM units.unit_invitations WHERE unit_id = @id");
        invitations.Parameters.AddWithValue("id", unitId);
        await invitations.ExecuteNonQueryAsync(cancellationToken);
        await using var members = Command("DELETE FROM units.unit_members WHERE unit_id = @id");
        members.Parameters.AddWithValue("id", unitId);
        await members.ExecuteNonQueryAsync(cancellationToken);
        await using var cmd = Command("DELETE FROM units.units WHERE id = @id");
        cmd.Parameters.AddWithValue("id", unitId);
        await cmd.ExecuteNonQueryAsync(cancellationToken);
    }

    public async Task<int> SubtreeHeightAsync(Unit unit, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(unit);
        // The path is made of ids and slashes only, so the pattern needs no escaping; the id of a unit is its own.
        await using var cmd = Command("SELECT COALESCE(max(depth), @depth) FROM units.units WHERE path LIKE @prefix");
        cmd.Parameters.AddWithValue("depth", (short)unit.Depth);
        cmd.Parameters.AddWithValue("prefix", unit.Path + "%");
        return Convert.ToInt32(await cmd.ExecuteScalarAsync(cancellationToken), System.Globalization.CultureInfo.InvariantCulture) - unit.Depth + 1;
    }

    public async Task<bool> UpdateAsync(Unit unit, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(unit);
        await using var cmd = Command("UPDATE units.units SET name = @name, status = @status, updated_at = now(), row_version = row_version + 1 WHERE id = @id");
        cmd.Parameters.AddWithValue("id", unit.Id);
        cmd.Parameters.AddWithValue("name", unit.Name);
        cmd.Parameters.AddWithValue("status", unit.Status.ToString());
        try
        {
            return await cmd.ExecuteNonQueryAsync(cancellationToken) == 1;
        }
        catch (PostgresException ex) when (ex.SqlState == PostgresErrorCodes.UniqueViolation)
        {
            return false;
        }
    }

    public async Task LockTreeAsync(CancellationToken cancellationToken)
    {
        await using var cmd = Command("SELECT pg_advisory_xact_lock(hashtextextended('units.units/' || current_setting('app.organization_id'), 0))");
        await cmd.ExecuteNonQueryAsync(cancellationToken);
    }

    public async Task<bool> MoveAsync(Unit before, Unit after, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(before);
        ArgumentNullException.ThrowIfNull(after);
        // Everything below moves along: its path loses the old prefix and takes the new one, its depth shifts by the same number of levels.
        await using var cmd = Command(
            "UPDATE units.units SET parent_id = CASE WHEN id = @id THEN @parent ELSE parent_id END, depth = depth + @shift, path = @newPath || substr(path, length(@oldPath) + 1), updated_at = now(), row_version = row_version + 1 WHERE path LIKE @prefix");
        cmd.Parameters.AddWithValue("id", before.Id);
        cmd.Parameters.AddWithValue("parent", (object?)after.ParentId ?? DBNull.Value);
        cmd.Parameters.AddWithValue("shift", (short)(after.Depth - before.Depth));
        cmd.Parameters.AddWithValue("newPath", after.Path);
        cmd.Parameters.AddWithValue("oldPath", before.Path);
        cmd.Parameters.AddWithValue("prefix", before.Path + "%");
        try
        {
            return await cmd.ExecuteNonQueryAsync(cancellationToken) >= 1;
        }
        catch (PostgresException ex) when (ex.SqlState == PostgresErrorCodes.UniqueViolation)
        {
            return false;
        }
    }

    private NpgsqlCommand Command(string sql) => new(sql, session.Connection, session.Transaction);
    public async Task<bool> IsMemberAsync(Guid unitId, Guid userId, CancellationToken cancellationToken)
    {
        await using var cmd = Command("SELECT EXISTS (SELECT 1 FROM units.unit_members WHERE unit_id = @unit AND user_id = @user)");
        cmd.Parameters.AddWithValue("unit", unitId);
        cmd.Parameters.AddWithValue("user", userId);
        return (bool)(await cmd.ExecuteScalarAsync(cancellationToken))!;
    }

    public async Task<bool> HasAdminsAsync(Guid unitId, CancellationToken cancellationToken)
    {
        await using var cmd = Command("SELECT EXISTS (SELECT 1 FROM units.unit_members WHERE unit_id = @unit AND role = 'unit-admin')");
        cmd.Parameters.AddWithValue("unit", unitId);
        return (bool)(await cmd.ExecuteScalarAsync(cancellationToken))!;
    }

    public async Task<bool> IsAdminAsync(Guid unitId, Guid userId, CancellationToken cancellationToken)
    {
        await using var cmd = Command("SELECT EXISTS (SELECT 1 FROM units.unit_members WHERE unit_id = @unit AND user_id = @user AND role = 'unit-admin')");
        cmd.Parameters.AddWithValue("unit", unitId);
        cmd.Parameters.AddWithValue("user", userId);
        return (bool)(await cmd.ExecuteScalarAsync(cancellationToken))!;
    }

    public async Task<bool> GetMfaRequiredAsync(Guid unitId, CancellationToken cancellationToken)
    {
        await using var cmd = Command("""SELECT EXISTS (SELECT 1 FROM units.units WHERE id = @id AND policy_jsonb @> '{"mfaRequired": true}')""");
        cmd.Parameters.AddWithValue("id", unitId);
        return (bool)(await cmd.ExecuteScalarAsync(cancellationToken))!;
    }

    public async Task SetPolicyAsync(Guid unitId, bool mfaRequired, CancellationToken cancellationToken)
    {
        await using var cmd = Command("UPDATE units.units SET policy_jsonb = jsonb_build_object('mfaRequired', @mfa), updated_at = now() WHERE id = @id");
        cmd.Parameters.AddWithValue("id", unitId);
        cmd.Parameters.AddWithValue("mfa", mfaRequired);
        await cmd.ExecuteNonQueryAsync(cancellationToken);
    }

}
