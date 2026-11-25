using Npgsql;
using Synvro.Modules.Authorization.Contracts;

namespace Synvro.Modules.Authorization.Infrastructure;

/// <summary>Committed owner assignments of one organization, read in its own READ ONLY transaction as <c>synvro_app</c> with that organization set (RLS).</summary>
public sealed class PostgresOrganizationOwnerDirectory(NpgsqlDataSource dataSource) : IOrganizationOwnerDirectory
{
    public async Task<IReadOnlyList<Guid>> UserOwnersAsync(Guid organizationId, CancellationToken cancellationToken)
    {
        await using var connection = await dataSource.OpenConnectionAsync(cancellationToken);
        await using var transaction = await connection.BeginTransactionAsync(cancellationToken);
        await using (var setup = new NpgsqlCommand("SET TRANSACTION READ ONLY; SELECT set_config('app.organization_id', @org, true)", connection, transaction))
        {
            setup.Parameters.AddWithValue("org", organizationId.ToString());
            await setup.ExecuteNonQueryAsync(cancellationToken);
        }

        await using var cmd = new NpgsqlCommand("SELECT subject_id FROM authz.role_assignments WHERE organization_id = @org AND role_ref = 'organization-owner' AND subject_type = 'user' AND scope_type = 'organization'", connection, transaction);
        cmd.Parameters.AddWithValue("org", organizationId);
        var owners = new List<Guid>();
        await using var reader = await cmd.ExecuteReaderAsync(cancellationToken);
        while (await reader.ReadAsync(cancellationToken))
        {
            owners.Add(reader.GetGuid(0));
        }

        return owners;
    }
}
