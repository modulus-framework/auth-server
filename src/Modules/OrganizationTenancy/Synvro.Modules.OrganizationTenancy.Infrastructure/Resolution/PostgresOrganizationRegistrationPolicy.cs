using Npgsql;
using Synvro.Modules.OrganizationTenancy.Contracts;

namespace Synvro.Modules.OrganizationTenancy.Infrastructure.Resolution;

/// <summary>
/// Reads <c>settings.registration.selfRegistration</c> as <c>synvro_platform</c> in a READ ONLY transaction, like the other policy readers. Closed unless the stored value is exactly true, the
/// organization is Active and it is not the Platform Organization, where the administrators live.
/// </summary>
public sealed class PostgresOrganizationRegistrationPolicy(NpgsqlDataSource dataSource) : IOrganizationRegistrationPolicy
{
    public Task<bool> SelfRegistrationAsync(Guid organizationId, CancellationToken cancellationToken) =>
        IsSetAsync(organizationId, "selfRegistration", cancellationToken);

    public Task<bool> RequiresApprovalAsync(Guid organizationId, CancellationToken cancellationToken) =>
        IsSetAsync(organizationId, "requireApproval", cancellationToken);

    private async Task<bool> IsSetAsync(Guid organizationId, string name, CancellationToken cancellationToken)
    {
        await using var connection = await dataSource.OpenConnectionAsync(cancellationToken);
        await using var transaction = await connection.BeginTransactionAsync(cancellationToken);
        foreach (var sql in new[] { "SET TRANSACTION READ ONLY", "SET LOCAL ROLE synvro_platform" })
        {
            await using var command = new NpgsqlCommand(sql, connection, transaction);
            await command.ExecuteNonQueryAsync(cancellationToken);
        }

        await using var query = new NpgsqlCommand(
            "SELECT 1 FROM organizations.organizations WHERE id = @id AND slug <> @platform AND status = 'Active' AND settings_jsonb -> 'registration' -> @name = 'true'::jsonb", connection, transaction);
        query.Parameters.AddWithValue("id", organizationId);
        query.Parameters.AddWithValue("name", name);
        query.Parameters.AddWithValue("platform", Application.Create.OrganizationCreator.PlatformSlug);
        return await query.ExecuteScalarAsync(cancellationToken) is not null;
    }
}
