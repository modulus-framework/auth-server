using Npgsql;
using Synvro.Modules.UnitsGroups.Contracts;

namespace Synvro.Modules.UnitsGroups.Infrastructure;

/// <summary>FR-ORG-005 for the sign-in and token endpoints: read as <c>synvro_app</c> under row-level security. A disabled unit still asks (fail closed).</summary>
public sealed class PostgresUnitSignInPolicy(NpgsqlDataSource dataSource) : IUnitSignInPolicy
{
    public async Task<bool> IsMfaRequiredAsync(Guid organizationId, Guid userId, CancellationToken cancellationToken)
    {
        await using var connection = await dataSource.OpenConnectionAsync(cancellationToken);
        await using var transaction = await connection.BeginTransactionAsync(cancellationToken);
        await using (var setup = new NpgsqlCommand("SET TRANSACTION READ ONLY; SELECT set_config('app.organization_id', @org, true)", connection, transaction))
        {
            setup.Parameters.AddWithValue("org", organizationId.ToString());
            await setup.ExecuteNonQueryAsync(cancellationToken);
        }

        await using var cmd = new NpgsqlCommand(
            """
            SELECT EXISTS (
              SELECT 1
              FROM units.unit_members m
              JOIN units.units u ON u.id = m.unit_id
              JOIN units.units above ON starts_with(u.path, above.path)
              WHERE m.user_id = @user AND above.policy_jsonb @> '{"mfaRequired": true}')
            """, connection, transaction);
        cmd.Parameters.AddWithValue("user", userId);
        return (bool)(await cmd.ExecuteScalarAsync(cancellationToken))!;
    }
}
