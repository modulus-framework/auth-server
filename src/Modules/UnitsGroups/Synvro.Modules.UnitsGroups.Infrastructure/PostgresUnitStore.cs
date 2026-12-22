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

    public async Task<Unit?> FindAsync(Guid unitId, CancellationToken cancellationToken)
    {
        await using var cmd = Command("SELECT id, parent_id, name, status, depth, path FROM units.units WHERE id = @id");
        cmd.Parameters.AddWithValue("id", unitId);
        await using var r = await cmd.ExecuteReaderAsync(cancellationToken);
        return await r.ReadAsync(cancellationToken)
            ? new Unit(r.GetGuid(0), r.IsDBNull(1) ? null : r.GetGuid(1), r.GetString(2), Enum.Parse<UnitStatus>(r.GetString(3)), r.GetInt16(4), r.GetString(5))
            : null;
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
}
