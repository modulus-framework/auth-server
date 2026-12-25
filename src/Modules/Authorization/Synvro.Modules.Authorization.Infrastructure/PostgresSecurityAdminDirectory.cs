using Npgsql;
using Synvro.Modules.Authorization.Contracts;

namespace Synvro.Modules.Authorization.Infrastructure;

/// <summary>Committed assignments of one organization, read in its own READ ONLY transaction as <c>synvro_app</c> with that organization set (RLS).</summary>
public sealed class PostgresSecurityAdminDirectory(NpgsqlDataSource dataSource) : ISecurityAdminDirectory
{
    public async Task<IReadOnlyList<Guid>> UsersToAlertAsync(Guid organizationId, CancellationToken cancellationToken)
    {
        await using var connection = await dataSource.OpenConnectionAsync(cancellationToken);
        await using var transaction = await connection.BeginTransactionAsync(cancellationToken);
        await using (var setup = new NpgsqlCommand("SET TRANSACTION READ ONLY; SELECT set_config('app.organization_id', @org, true)", connection, transaction))
        {
            setup.Parameters.AddWithValue("org", organizationId.ToString());
            await setup.ExecuteNonQueryAsync(cancellationToken);
        }

        await using var command = new NpgsqlCommand(
            """
            WITH holders AS (SELECT subject_id, role_ref FROM authz.role_assignments
              WHERE organization_id = @org AND subject_type = 'user' AND scope_type = 'organization' AND role_ref IN ('security-admin', 'organization-owner'))
            SELECT DISTINCT subject_id FROM holders
            WHERE role_ref = CASE WHEN EXISTS (SELECT 1 FROM holders WHERE role_ref = 'security-admin') THEN 'security-admin' ELSE 'organization-owner' END
            """,
            connection,
            transaction);
        command.Parameters.AddWithValue("org", organizationId);
        var users = new List<Guid>();
        await using var reader = await command.ExecuteReaderAsync(cancellationToken);
        while (await reader.ReadAsync(cancellationToken))
        {
            users.Add(reader.GetGuid(0));
        }

        return users;
    }
}
