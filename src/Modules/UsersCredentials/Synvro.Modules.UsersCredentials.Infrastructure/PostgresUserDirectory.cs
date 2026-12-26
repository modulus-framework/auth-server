using Npgsql;
using Synvro.Modules.UsersCredentials.Contracts;

namespace Synvro.Modules.UsersCredentials.Infrastructure;

/// <summary>Reads as <c>synvro_app</c> with <c>app.organization_id</c> set (RLS); the organization is also in the condition.</summary>
public sealed class PostgresUserDirectory(NpgsqlDataSource dataSource) : IUserDirectory, IUserRoster
{
    public async Task<RosterPage> ActiveExceptAsync(Guid organizationId, IReadOnlyCollection<Guid> except, int limit, CancellationToken cancellationToken)
    {
        await using var connection = await dataSource.OpenConnectionAsync(cancellationToken);
        await using var transaction = await connection.BeginTransactionAsync(cancellationToken);
        await using (var setup = new NpgsqlCommand("SET TRANSACTION READ ONLY; SELECT set_config('app.organization_id', @org, true)", connection, transaction))
        {
            setup.Parameters.AddWithValue("org", organizationId.ToString());
            await setup.ExecuteNonQueryAsync(cancellationToken);
        }

        await using var command = new NpgsqlCommand(
            """
            SELECT id, username, count(*) OVER () FROM users.users
            WHERE organization_id = @org AND status = 'Active' AND NOT (id = ANY(@except))
            ORDER BY username, id LIMIT @limit
            """,
            connection,
            transaction);
        command.Parameters.AddWithValue("org", organizationId);
        command.Parameters.AddWithValue("except", except.ToArray());
        command.Parameters.AddWithValue("limit", limit);
        var users = new List<RosterUser>();
        var total = 0;
        await using var reader = await command.ExecuteReaderAsync(cancellationToken);
        while (await reader.ReadAsync(cancellationToken))
        {
            users.Add(new RosterUser(reader.GetGuid(0), reader.GetString(1)));
            total = checked((int)reader.GetInt64(2));
        }

        return new RosterPage(users, total);
    }

    public async Task<bool> ExistsAsync(Guid organizationId, Guid userId, CancellationToken cancellationToken)
    {
        await using var connection = await dataSource.OpenConnectionAsync(cancellationToken);
        await using var transaction = await connection.BeginTransactionAsync(cancellationToken);
        await using (var setup = new NpgsqlCommand("SET TRANSACTION READ ONLY; SELECT set_config('app.organization_id', @org, true)", connection, transaction))
        {
            setup.Parameters.AddWithValue("org", organizationId.ToString());
            await setup.ExecuteNonQueryAsync(cancellationToken);
        }

        await using var cmd = new NpgsqlCommand("SELECT EXISTS (SELECT 1 FROM users.users WHERE id = @id AND organization_id = @org)", connection, transaction);
        cmd.Parameters.AddWithValue("id", userId);
        cmd.Parameters.AddWithValue("org", organizationId);
        return (bool)(await cmd.ExecuteScalarAsync(cancellationToken))!;
    }
}
