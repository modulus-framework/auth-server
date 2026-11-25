using Npgsql;
using Synvro.Modules.UsersCredentials.Contracts;

namespace Synvro.Modules.UsersCredentials.Infrastructure;

/// <summary>Committed user states of one organization, read in its own READ ONLY transaction as <c>synvro_app</c> with that organization set (RLS).</summary>
public sealed class PostgresActiveUserDirectory(NpgsqlDataSource dataSource) : IActiveUserDirectory
{
    public async Task<IReadOnlySet<Guid>> ActiveAmongAsync(Guid organizationId, IReadOnlyCollection<Guid> userIds, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(userIds);
        var active = new HashSet<Guid>();
        if (userIds.Count == 0)
        {
            return active;
        }

        await using var connection = await dataSource.OpenConnectionAsync(cancellationToken);
        await using var transaction = await connection.BeginTransactionAsync(cancellationToken);
        await using (var setup = new NpgsqlCommand("SET TRANSACTION READ ONLY; SELECT set_config('app.organization_id', @org, true)", connection, transaction))
        {
            setup.Parameters.AddWithValue("org", organizationId.ToString());
            await setup.ExecuteNonQueryAsync(cancellationToken);
        }

        await using var cmd = new NpgsqlCommand("SELECT id FROM users.users WHERE organization_id = @org AND status = 'Active' AND id = ANY(@ids)", connection, transaction);
        cmd.Parameters.AddWithValue("org", organizationId);
        cmd.Parameters.AddWithValue("ids", userIds.ToArray());
        await using var reader = await cmd.ExecuteReaderAsync(cancellationToken);
        while (await reader.ReadAsync(cancellationToken))
        {
            active.Add(reader.GetGuid(0));
        }

        return active;
    }
}
