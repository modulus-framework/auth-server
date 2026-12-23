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
