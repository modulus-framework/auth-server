using Npgsql;
using Synvro.Modules.UsersCredentials.Contracts;

namespace Synvro.Modules.UsersCredentials.Infrastructure;

/// <summary>Profile read for tokens and userinfo. Own read-only transaction as <c>synvro_app</c> with the organization set, so RLS limits the row to the organization (fails closed).</summary>
public sealed class PostgresUserProfileReader(NpgsqlDataSource dataSource) : IUserProfileReader, IUserAttributeReader
{
    public async Task<IReadOnlyDictionary<string, System.Text.Json.JsonElement>> ReadAsync(Guid organizationId, Guid userId, CancellationToken cancellationToken)
    {
        await using var connection = await dataSource.OpenConnectionAsync(cancellationToken);
        await using var transaction = await connection.BeginTransactionAsync(cancellationToken);
        await using (var setup = new NpgsqlCommand("SET TRANSACTION READ ONLY; SELECT set_config('app.organization_id', @org, true)", connection, transaction))
        {
            setup.Parameters.AddWithValue("org", organizationId.ToString());
            await setup.ExecuteNonQueryAsync(cancellationToken);
        }

        await using var cmd = new NpgsqlCommand("SELECT attributes_jsonb::text FROM users.users WHERE id = @id AND organization_id = @org AND status = 'Active'", connection, transaction);
        cmd.Parameters.AddWithValue("id", userId);
        cmd.Parameters.AddWithValue("org", organizationId);
        return await cmd.ExecuteScalarAsync(cancellationToken) is string json
            ? System.Text.Json.JsonSerializer.Deserialize<Dictionary<string, System.Text.Json.JsonElement>>(json) ?? []
            : new Dictionary<string, System.Text.Json.JsonElement>();
    }

    public async Task<UserProfile?> FindAsync(Guid organizationId, Guid userId, CancellationToken cancellationToken)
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
            SELECT u.id, u.username, u.display_name, u.locale, u.timezone, e.email, (e.verified_at IS NOT NULL)
            FROM users.users u
            LEFT JOIN users.user_emails e ON e.user_id = u.id AND e.is_primary
            WHERE u.id = @id AND u.organization_id = @org AND u.status = 'Active'
            """,
            connection,
            transaction);
        cmd.Parameters.AddWithValue("id", userId);
        cmd.Parameters.AddWithValue("org", organizationId);
        await using var reader = await cmd.ExecuteReaderAsync(cancellationToken);
        if (!await reader.ReadAsync(cancellationToken))
        {
            return null;
        }

        return new UserProfile(
            reader.GetGuid(0),
            reader.GetString(1),
            reader.IsDBNull(2) ? null : reader.GetString(2),
            reader.IsDBNull(3) ? null : reader.GetString(3),
            reader.IsDBNull(4) ? null : reader.GetString(4),
            reader.IsDBNull(5) ? null : reader.GetString(5),
            !reader.IsDBNull(6) && reader.GetBoolean(6));
    }
}
