using Npgsql;
using Synvro.Modules.Authorization.Application.ApplicationPermissions;

namespace Synvro.Modules.Authorization.Infrastructure;

/// <summary>
/// The keys an organization registered (FR-AZ-006), for the authorizer and the grant ceiling, which run before a unit of work exists: a READ ONLY transaction as <c>synvro_app</c> with
/// <c>app.organization_id</c> set, so row-level security limits the rows to the organization, as <see cref="PostgresRoleReader"/> does.
/// </summary>
public sealed class PostgresRegisteredPermissionReader(NpgsqlDataSource dataSource) : IRegisteredPermissionReader
{
    public async Task<IReadOnlySet<string>> KeysAsync(Guid organizationId, CancellationToken cancellationToken)
    {
        await using var connection = await dataSource.OpenConnectionAsync(cancellationToken);
        await using var transaction = await connection.BeginTransactionAsync(cancellationToken);
        await using (var setup = new NpgsqlCommand("SET TRANSACTION READ ONLY; SELECT set_config('app.organization_id', @org, true)", connection, transaction))
        {
            setup.Parameters.AddWithValue("org", organizationId.ToString());
            await setup.ExecuteNonQueryAsync(cancellationToken);
        }

        await using var command = new NpgsqlCommand("SELECT key FROM authz.application_permissions", connection, transaction);
        await using var reader = await command.ExecuteReaderAsync(cancellationToken);
        var keys = new HashSet<string>(StringComparer.Ordinal);
        while (await reader.ReadAsync(cancellationToken))
        {
            keys.Add(reader.GetString(0));
        }

        return keys;
    }
}
