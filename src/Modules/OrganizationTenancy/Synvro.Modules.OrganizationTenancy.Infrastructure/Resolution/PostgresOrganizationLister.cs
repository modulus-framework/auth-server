using Npgsql;
using Synvro.Modules.OrganizationTenancy.Contracts;

namespace Synvro.Modules.OrganizationTenancy.Infrastructure.Resolution;

/// <summary>
/// Lists organization ids as <c>synvro_platform</c> in a READ ONLY transaction, like host resolution. One whose erasure has started is left out, so that the jobs that go over every
/// organization create nothing for it and send nothing of it (FR-RLM-010).
/// </summary>
public sealed class PostgresOrganizationLister(NpgsqlDataSource dataSource) : IOrganizationLister, IOrganizationExistence
{
    public async Task<IReadOnlyList<Guid>> ListIdsAsync(CancellationToken cancellationToken)
    {
        await using var connection = await dataSource.OpenConnectionAsync(cancellationToken);
        await using var transaction = await connection.BeginTransactionAsync(cancellationToken);
        foreach (var sql in new[] { "SET TRANSACTION READ ONLY", "SET LOCAL ROLE synvro_platform" })
        {
            await using var command = new NpgsqlCommand(sql, connection, transaction);
            await command.ExecuteNonQueryAsync(cancellationToken);
        }

        await using var query = new NpgsqlCommand("SELECT id FROM organizations.organizations WHERE erasure_started_at IS NULL ORDER BY id", connection, transaction);
        await using var reader = await query.ExecuteReaderAsync(cancellationToken);
        var ids = new List<Guid>();
        while (await reader.ReadAsync(cancellationToken))
        {
            ids.Add(reader.GetGuid(0));
        }

        return ids;
    }

    public async Task<bool> ExistsAsync(Guid organizationId, CancellationToken cancellationToken)
    {
        await using var connection = await dataSource.OpenConnectionAsync(cancellationToken);
        await using var transaction = await connection.BeginTransactionAsync(cancellationToken);
        foreach (var sql in new[] { "SET TRANSACTION READ ONLY", "SET LOCAL ROLE synvro_platform" })
        {
            await using var command = new NpgsqlCommand(sql, connection, transaction);
            await command.ExecuteNonQueryAsync(cancellationToken);
        }

        await using var query = new NpgsqlCommand("SELECT EXISTS (SELECT 1 FROM organizations.organizations WHERE id = @id AND erasure_started_at IS NULL)", connection, transaction);
        query.Parameters.AddWithValue("id", organizationId);
        return (bool)(await query.ExecuteScalarAsync(cancellationToken))!;
    }
}
