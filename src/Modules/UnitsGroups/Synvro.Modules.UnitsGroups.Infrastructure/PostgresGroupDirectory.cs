using Npgsql;
using Synvro.BuildingBlocks.Infrastructure.Persistence;
using Synvro.Modules.UnitsGroups.Contracts;

namespace Synvro.Modules.UnitsGroups.Infrastructure;

/// <summary>Group roles for module 013: a read-only transaction as <c>synvro_app</c> with <c>app.organization_id</c> set, so row-level security keeps it to the organization.</summary>
public sealed class PostgresGroupDirectory(NpgsqlDataSource dataSource) : IGroupDirectory
{
    public async Task<IReadOnlyList<string>> RoleRefsOfMemberAsync(Guid organizationId, Guid userId, CancellationToken cancellationToken)
    {
        await using var connection = await dataSource.OpenConnectionAsync(cancellationToken);
        await using var transaction = await connection.BeginTransactionAsync(cancellationToken);
        await using (var setup = new NpgsqlCommand("SET TRANSACTION READ ONLY; SELECT set_config('app.organization_id', @org, true)", connection, transaction))
        {
            setup.Parameters.AddWithValue("org", organizationId.ToString());
            await setup.ExecuteNonQueryAsync(cancellationToken);
        }

        await using var cmd = new NpgsqlCommand(
            """
            SELECT DISTINCT l.role_ref
            FROM units.group_members m
            JOIN units.groups g ON g.id = m.group_id
            JOIN units.groups above ON starts_with(g.path, above.path)
            JOIN units.group_role_links l ON l.group_id = above.id
            WHERE m.user_id = @user
            """, connection, transaction);
        cmd.Parameters.AddWithValue("user", userId);
        var roles = new List<string>();
        await using var r = await cmd.ExecuteReaderAsync(cancellationToken);
        while (await r.ReadAsync(cancellationToken))
        {
            roles.Add(r.GetString(0));
        }

        return roles;
    }

    public async Task<IReadOnlyList<string>> GroupNamesOfMemberAsync(Guid organizationId, Guid userId, CancellationToken cancellationToken)
    {
        await using var connection = await dataSource.OpenConnectionAsync(cancellationToken);
        await using var transaction = await connection.BeginTransactionAsync(cancellationToken);
        await using (var setup = new NpgsqlCommand("SET TRANSACTION READ ONLY; SELECT set_config('app.organization_id', @org, true)", connection, transaction))
        {
            setup.Parameters.AddWithValue("org", organizationId.ToString());
            await setup.ExecuteNonQueryAsync(cancellationToken);
        }

        await using var cmd = new NpgsqlCommand(
            """
            SELECT DISTINCT above.name
            FROM units.group_members m
            JOIN units.groups g ON g.id = m.group_id
            JOIN units.groups above ON starts_with(g.path, above.path)
            WHERE m.user_id = @user
            """, connection, transaction);
        cmd.Parameters.AddWithValue("user", userId);
        var names = new List<string>();
        await using var r = await cmd.ExecuteReaderAsync(cancellationToken);
        while (await r.ReadAsync(cancellationToken))
        {
            names.Add(r.GetString(0));
        }

        return names;
    }

    public async Task<bool> IsAssignedToApplicationAsync(Guid organizationId, Guid userId, Guid applicationId, CancellationToken cancellationToken)
    {
        await using var connection = await dataSource.OpenConnectionAsync(cancellationToken);
        await using var transaction = await connection.BeginTransactionAsync(cancellationToken);
        await using (var setup = new NpgsqlCommand("SET TRANSACTION READ ONLY; SELECT set_config('app.organization_id', @org, true)", connection, transaction))
        {
            setup.Parameters.AddWithValue("org", organizationId.ToString());
            await setup.ExecuteNonQueryAsync(cancellationToken);
        }

        await using var cmd = new NpgsqlCommand(
            """
            SELECT EXISTS (
              SELECT 1
              FROM units.group_members m
              JOIN units.groups g ON g.id = m.group_id
              JOIN units.groups above ON starts_with(g.path, above.path)
              JOIN units.group_application_links l ON l.group_id = above.id
              WHERE m.user_id = @user AND l.application_id = @application)
            """, connection, transaction);
        cmd.Parameters.AddWithValue("user", userId);
        cmd.Parameters.AddWithValue("application", applicationId);
        return (bool)(await cmd.ExecuteScalarAsync(cancellationToken))!;
    }
}

public sealed class PostgresGroupRoleUsage(IDbSession session) : IGroupRoleUsage
{
    public async Task<bool> IsLinkedAsync(string roleRef, CancellationToken cancellationToken)
    {
        await using var cmd = new NpgsqlCommand("SELECT EXISTS (SELECT 1 FROM units.group_role_links WHERE role_ref = @role)", session.Connection, session.Transaction);
        cmd.Parameters.AddWithValue("role", roleRef);
        return (bool)(await cmd.ExecuteScalarAsync(cancellationToken))!;
    }
}

/// <summary>Unit administrators for module 013, read as <c>synvro_app</c> under row-level security.</summary>
public sealed class PostgresUnitAdminDirectory(NpgsqlDataSource dataSource) : IUnitAdminDirectory
{
    public async Task<IReadOnlyList<Guid>> AdministeredUnitsAsync(Guid organizationId, Guid userId, CancellationToken cancellationToken) =>
        await ReadAsync(organizationId, "SELECT m.unit_id FROM units.unit_members m JOIN units.units u ON u.id = m.unit_id WHERE m.user_id = @id AND m.role = 'unit-admin' AND u.status = 'Active'", userId, cancellationToken);

    public async Task<Guid?> UnitOfGroupAsync(Guid organizationId, Guid groupId, CancellationToken cancellationToken)
    {
        var rows = await ReadAsync(organizationId, "SELECT unit_id FROM units.groups WHERE id = @id AND unit_id IS NOT NULL", groupId, cancellationToken);
        return rows.Count == 0 ? null : rows[0];
    }

    private async Task<List<Guid>> ReadAsync(Guid organizationId, string sql, Guid id, CancellationToken cancellationToken)
    {
        await using var connection = await dataSource.OpenConnectionAsync(cancellationToken);
        await using var transaction = await connection.BeginTransactionAsync(cancellationToken);
        await using (var setup = new NpgsqlCommand("SET TRANSACTION READ ONLY; SELECT set_config('app.organization_id', @org, true)", connection, transaction))
        {
            setup.Parameters.AddWithValue("org", organizationId.ToString());
            await setup.ExecuteNonQueryAsync(cancellationToken);
        }

        await using var cmd = new NpgsqlCommand(sql, connection, transaction);
        cmd.Parameters.AddWithValue("id", id);
        var ids = new List<Guid>();
        await using var r = await cmd.ExecuteReaderAsync(cancellationToken);
        while (await r.ReadAsync(cancellationToken))
        {
            ids.Add(r.GetGuid(0));
        }

        return ids;
    }
}
