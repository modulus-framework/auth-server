using Npgsql;
using Synvro.Modules.OrganizationTenancy.Contracts;

namespace Synvro.Modules.OrganizationTenancy.Infrastructure.Resolution;

/// <summary>Reads <c>settings.mfa.required</c> as <c>synvro_platform</c> in a READ ONLY transaction, like host resolution. Missing setting = not required; an unknown organization or a non-boolean value throws (fails closed).</summary>
public sealed class PostgresOrganizationAuthPolicy(NpgsqlDataSource dataSource) : IOrganizationAuthPolicy
{
    public async Task<bool> IsMfaRequiredAsync(Guid organizationId, CancellationToken cancellationToken)
    {
        await using var connection = await dataSource.OpenConnectionAsync(cancellationToken);
        await using var transaction = await connection.BeginTransactionAsync(cancellationToken);
        foreach (var sql in new[] { "SET TRANSACTION READ ONLY", "SET LOCAL ROLE synvro_platform" })
        {
            await using var command = new NpgsqlCommand(sql, connection, transaction);
            await command.ExecuteNonQueryAsync(cancellationToken);
        }

        await using var query = new NpgsqlCommand("SELECT settings_jsonb #>> '{mfa,required}' FROM organizations.organizations WHERE id = @id", connection, transaction);
        query.Parameters.AddWithValue("id", organizationId);
        var value = await query.ExecuteScalarAsync(cancellationToken);
        return value switch
        {
            "true" => true,
            "false" or DBNull => false, // an organization that never chose is not required (the platform default)
            _ => throw new InvalidOperationException("The organization or its MFA setting could not be read."), // no such organization (null) or a value that is not a boolean
        };
    }
}
