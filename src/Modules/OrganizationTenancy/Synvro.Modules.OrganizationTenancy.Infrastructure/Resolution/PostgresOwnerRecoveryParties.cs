using Npgsql;
using Synvro.Modules.OrganizationTenancy.Application.Create;
using Synvro.Modules.OrganizationTenancy.Application.Ownership;

namespace Synvro.Modules.OrganizationTenancy.Infrastructure;

/// <summary>Two lookups for the audit trails of owner recoveries, as <c>synvro_platform</c> in a READ ONLY transaction, like host resolution. Ids only.</summary>
public sealed class PostgresOwnerRecoveryParties(NpgsqlDataSource dataSource) : IOwnerRecoveryParties
{
    public async Task<Guid?> PlatformOrganizationIdAsync(CancellationToken cancellationToken) =>
        await ScalarAsync("SELECT id FROM organizations.organizations WHERE slug = @value", OrganizationCreator.PlatformSlug, cancellationToken) as Guid?;

    public async Task<bool> OrganizationExistsAsync(Guid organizationId, CancellationToken cancellationToken) =>
        await ScalarAsync("SELECT id FROM organizations.organizations WHERE id = @value", organizationId, cancellationToken) is not null;

    private async Task<object?> ScalarAsync(string sql, object value, CancellationToken cancellationToken)
    {
        await using var connection = await dataSource.OpenConnectionAsync(cancellationToken);
        await using var transaction = await connection.BeginTransactionAsync(cancellationToken);
        foreach (var setup in new[] { "SET TRANSACTION READ ONLY", "SET LOCAL ROLE synvro_platform" })
        {
            await using var command = new NpgsqlCommand(setup, connection, transaction);
            await command.ExecuteNonQueryAsync(cancellationToken);
        }

        await using var query = new NpgsqlCommand(sql, connection, transaction);
        query.Parameters.AddWithValue("value", value);
        return await query.ExecuteScalarAsync(cancellationToken);
    }
}
