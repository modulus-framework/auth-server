using Npgsql;
using Synvro.Modules.OrganizationTenancy.Contracts;

namespace Synvro.Modules.OrganizationTenancy.Infrastructure.Resolution;

/// <inheritdoc cref="IOrganizationIssuers"/>
public sealed class PostgresOrganizationIssuers(NpgsqlDataSource dataSource) : IOrganizationIssuers
{
    public async Task<Uri?> FindActiveAsync(Guid organizationId, CancellationToken cancellationToken)
    {
        // Like the other readers of the tenant root: platform role in a READ ONLY transaction.
        await using var connection = await dataSource.OpenConnectionAsync(cancellationToken);
        await using var transaction = await connection.BeginTransactionAsync(cancellationToken);
        foreach (var sql in new[] { "SET TRANSACTION READ ONLY", "SET LOCAL ROLE synvro_platform" })
        {
            await using var command = new NpgsqlCommand(sql, connection, transaction);
            await command.ExecuteNonQueryAsync(cancellationToken);
        }

        await using var query = new NpgsqlCommand("SELECT issuer FROM organizations.organizations WHERE id = @id AND status = 'Active'", connection, transaction);
        query.Parameters.AddWithValue("id", organizationId);
        return await query.ExecuteScalarAsync(cancellationToken) is string issuer ? new Uri(issuer) : null;
    }
}
