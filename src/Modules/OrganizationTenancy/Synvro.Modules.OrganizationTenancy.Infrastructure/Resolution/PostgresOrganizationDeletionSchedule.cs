using Npgsql;
using Synvro.Modules.OrganizationTenancy.Contracts;

namespace Synvro.Modules.OrganizationTenancy.Infrastructure.Resolution;

/// <inheritdoc cref="IOrganizationDeletionSchedule"/>
public sealed class PostgresOrganizationDeletionSchedule(NpgsqlDataSource dataSource) : IOrganizationDeletionSchedule
{
    public async Task<ScheduledOrganizationDeletion?> FindAsync(Guid organizationId, CancellationToken cancellationToken)
    {
        // Like the other readers of the tenant root: platform role in a READ ONLY transaction.
        await using var connection = await dataSource.OpenConnectionAsync(cancellationToken);
        await using var transaction = await connection.BeginTransactionAsync(cancellationToken);
        foreach (var sql in new[] { "SET TRANSACTION READ ONLY", "SET LOCAL ROLE synvro_platform" })
        {
            await using var command = new NpgsqlCommand(sql, connection, transaction);
            await command.ExecuteNonQueryAsync(cancellationToken);
        }

        await using var query = new NpgsqlCommand(
            "SELECT name, delete_after FROM organizations.organizations WHERE id = @id AND status = 'PendingDeletion' AND erasure_started_at IS NULL AND delete_after IS NOT NULL", connection, transaction);
        query.Parameters.AddWithValue("id", organizationId);
        await using var reader = await query.ExecuteReaderAsync(cancellationToken);
        return await reader.ReadAsync(cancellationToken) ? new ScheduledOrganizationDeletion(reader.GetString(0), reader.GetFieldValue<DateTimeOffset>(1)) : null;
    }
}
