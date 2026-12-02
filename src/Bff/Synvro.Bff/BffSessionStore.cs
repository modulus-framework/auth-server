using Npgsql;
using Synvro.BuildingBlocks.Infrastructure.Migrations;

namespace Synvro.Bff;

public static class BffMigrations
{
    public static IMigrationSource Source { get; } = new EmbeddedMigrationSource("bff", typeof(BffMigrations).Assembly, "Synvro.Bff.Migrations.Sql");
}

/// <summary>Server-side BFF sessions, shared by every web instance. The store sees only a hash of the cookie and a sealed payload.</summary>
public interface IBffSessionStore
{
    Task AddAsync(string profile, Guid organizationId, byte[] idHash, byte[] payload, DateTimeOffset now, DateTimeOffset expiresAt, CancellationToken cancellationToken);

    /// <summary>The sealed payload of an unexpired session of this organization, or null.</summary>
    Task<byte[]?> FindAsync(string profile, Guid organizationId, byte[] idHash, DateTimeOffset now, CancellationToken cancellationToken);

    Task RemoveAsync(string profile, Guid organizationId, byte[] idHash, CancellationToken cancellationToken);
}

public sealed class PostgresBffSessionStore(NpgsqlDataSource dataSource) : IBffSessionStore
{
    public async Task AddAsync(string profile, Guid organizationId, byte[] idHash, byte[] payload, DateTimeOffset now, DateTimeOffset expiresAt, CancellationToken cancellationToken) =>
        await InOrganizationAsync(
            organizationId,
            async (connection, transaction) =>
            {
                // Expired sessions still hold sealed tokens: remove them whenever a new one is made.
                await using var purge = new NpgsqlCommand("DELETE FROM bff.sessions WHERE expires_at <= @now", connection, transaction);
                purge.Parameters.AddWithValue("now", now);
                await purge.ExecuteNonQueryAsync(cancellationToken);
                await using var add = new NpgsqlCommand("INSERT INTO bff.sessions (id_hash, organization_id, profile, payload, created_at, expires_at) VALUES (@id, @o, @profile, @p, @now, @exp)", connection, transaction);
                add.Parameters.AddWithValue("id", idHash);
                add.Parameters.AddWithValue("profile", profile);
                add.Parameters.AddWithValue("o", organizationId);
                add.Parameters.AddWithValue("p", payload);
                add.Parameters.AddWithValue("now", now);
                add.Parameters.AddWithValue("exp", expiresAt);
                return await add.ExecuteNonQueryAsync(cancellationToken);
            },
            cancellationToken);

    public Task<byte[]?> FindAsync(string profile, Guid organizationId, byte[] idHash, DateTimeOffset now, CancellationToken cancellationToken) =>
        InOrganizationAsync(
            organizationId,
            async (connection, transaction) =>
            {
                await using var find = new NpgsqlCommand("SELECT payload FROM bff.sessions WHERE id_hash = @id AND profile = @profile AND expires_at > @now", connection, transaction);
                find.Parameters.AddWithValue("id", idHash);
                find.Parameters.AddWithValue("profile", profile);
                find.Parameters.AddWithValue("now", now);
                return await find.ExecuteScalarAsync(cancellationToken) as byte[];
            },
            cancellationToken);

    public async Task RemoveAsync(string profile, Guid organizationId, byte[] idHash, CancellationToken cancellationToken) =>
        await InOrganizationAsync(
            organizationId,
            async (connection, transaction) =>
            {
                await using var remove = new NpgsqlCommand("DELETE FROM bff.sessions WHERE id_hash = @id AND profile = @profile", connection, transaction);
                remove.Parameters.AddWithValue("id", idHash);
                remove.Parameters.AddWithValue("profile", profile);
                return await remove.ExecuteNonQueryAsync(cancellationToken);
            },
            cancellationToken);

    private async Task<T> InOrganizationAsync<T>(Guid organizationId, Func<NpgsqlConnection, NpgsqlTransaction, Task<T>> work, CancellationToken cancellationToken)
    {
        await using var connection = await dataSource.OpenConnectionAsync(cancellationToken);
        await using var transaction = await connection.BeginTransactionAsync(cancellationToken);
        await using (var setup = new NpgsqlCommand("SELECT set_config('app.organization_id', @org, true)", connection, transaction))
        {
            setup.Parameters.AddWithValue("org", organizationId.ToString());
            await setup.ExecuteNonQueryAsync(cancellationToken);
        }

        var result = await work(connection, transaction);
        await transaction.CommitAsync(cancellationToken);
        return result;
    }
}
