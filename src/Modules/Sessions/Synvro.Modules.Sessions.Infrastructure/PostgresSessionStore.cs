using Npgsql;
using NpgsqlTypes;
using Synvro.Modules.Sessions.Application;

namespace Synvro.Modules.Sessions.Infrastructure;

/// <summary>Sessions are used by the login pages and endpoints, outside any command's unit of work, so each call runs its own transaction as <c>synvro_app</c> with <c>app.organization_id</c> set (RLS).</summary>
public sealed class PostgresSessionStore(NpgsqlDataSource dataSource) : ISessionStore
{
    public Task AddAsync(Guid organizationId, SessionRecord record, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(record);
        return ExecuteAsync(
            organizationId,
            "INSERT INTO sessions.sessions (id, organization_id, user_id, token_hash, created_at, auth_time, last_seen_at, absolute_expires_at, amr) VALUES (@id, @org, @user, @hash, @created, @auth, @seen, @abs, @amr)",
            c =>
            {
                c.Parameters.AddWithValue("id", record.Id);
                c.Parameters.AddWithValue("org", organizationId);
                c.Parameters.AddWithValue("user", record.UserId);
                c.Parameters.Add(new NpgsqlParameter("hash", NpgsqlDbType.Bytea) { Value = record.TokenHash });
                c.Parameters.AddWithValue("created", record.CreatedAt);
                c.Parameters.AddWithValue("auth", record.AuthTime);
                c.Parameters.AddWithValue("seen", record.LastSeenAt);
                c.Parameters.AddWithValue("abs", record.AbsoluteExpiresAt);
                c.Parameters.Add(new NpgsqlParameter("amr", NpgsqlDbType.Array | NpgsqlDbType.Text) { Value = record.Amr.ToArray() });
            },
            cancellationToken);
    }

    public Task<SessionRecord?> FindByHashAsync(Guid organizationId, byte[] tokenHash, CancellationToken cancellationToken) =>
        FindAsync(organizationId, "token_hash = @key", new NpgsqlParameter("key", NpgsqlDbType.Bytea) { Value = tokenHash }, cancellationToken);

    public Task<SessionRecord?> FindByIdAsync(Guid organizationId, Guid sessionId, CancellationToken cancellationToken) =>
        FindAsync(organizationId, "id = @key", new NpgsqlParameter("key", NpgsqlDbType.Uuid) { Value = sessionId }, cancellationToken);

    /// <summary><paramref name="condition"/> is one of the two constants above, never input.</summary>
    private async Task<SessionRecord?> FindAsync(Guid organizationId, string condition, NpgsqlParameter key, CancellationToken cancellationToken)
    {
        await using var connection = await dataSource.OpenConnectionAsync(cancellationToken);
        await using var transaction = await connection.BeginTransactionAsync(cancellationToken);
        await SetOrganizationAsync(connection, transaction, organizationId, readOnly: true, cancellationToken);
        await using var cmd = new NpgsqlCommand(
            "SELECT id, user_id, token_hash, created_at, auth_time, last_seen_at, absolute_expires_at, amr, revoked_at FROM sessions.sessions WHERE " + condition,
            connection,
            transaction);
        cmd.Parameters.Add(key);
        await using var r = await cmd.ExecuteReaderAsync(cancellationToken);
        if (!await r.ReadAsync(cancellationToken))
        {
            return null;
        }

        return new SessionRecord(
            r.GetGuid(0),
            r.GetGuid(1),
            r.GetFieldValue<byte[]>(2),
            r.GetFieldValue<DateTimeOffset>(3),
            r.GetFieldValue<DateTimeOffset>(4),
            r.GetFieldValue<DateTimeOffset>(5),
            r.GetFieldValue<DateTimeOffset>(6),
            r.GetFieldValue<string[]>(7),
            r.IsDBNull(8) ? null : r.GetFieldValue<DateTimeOffset>(8));
    }

    public Task TouchAsync(Guid organizationId, Guid sessionId, DateTimeOffset now, CancellationToken cancellationToken) =>
        ExecuteAsync(
            organizationId,
            "UPDATE sessions.sessions SET last_seen_at = @now WHERE id = @id AND revoked_at IS NULL",
            c =>
            {
                c.Parameters.AddWithValue("now", now);
                c.Parameters.AddWithValue("id", sessionId);
            },
            cancellationToken);

    public async Task<bool> RevokeAsync(Guid organizationId, Guid sessionId, DateTimeOffset now, CancellationToken cancellationToken) =>
        await ExecuteAsync(
            organizationId,
            "UPDATE sessions.sessions SET revoked_at = @now WHERE id = @id AND revoked_at IS NULL",
            c =>
            {
                c.Parameters.AddWithValue("now", now);
                c.Parameters.AddWithValue("id", sessionId);
            },
            cancellationToken) == 1;

    public Task<int> RevokeAllForUserAsync(Guid organizationId, Guid userId, DateTimeOffset now, CancellationToken cancellationToken) =>
        ExecuteAsync(
            organizationId,
            "UPDATE sessions.sessions SET revoked_at = @now WHERE user_id = @user AND revoked_at IS NULL",
            c =>
            {
                c.Parameters.AddWithValue("now", now);
                c.Parameters.AddWithValue("user", userId);
            },
            cancellationToken);

    private async Task<int> ExecuteAsync(Guid organizationId, string sql, Action<NpgsqlCommand> bind, CancellationToken cancellationToken)
    {
        await using var connection = await dataSource.OpenConnectionAsync(cancellationToken);
        await using var transaction = await connection.BeginTransactionAsync(cancellationToken);
        await SetOrganizationAsync(connection, transaction, organizationId, readOnly: false, cancellationToken);
        await using var cmd = new NpgsqlCommand(sql, connection, transaction);
        bind(cmd);
        var rows = await cmd.ExecuteNonQueryAsync(cancellationToken);
        await transaction.CommitAsync(cancellationToken);
        return rows;
    }

    private static async Task SetOrganizationAsync(NpgsqlConnection connection, NpgsqlTransaction transaction, Guid organizationId, bool readOnly, CancellationToken cancellationToken)
    {
        await using var setup = new NpgsqlCommand((readOnly ? "SET TRANSACTION READ ONLY; " : string.Empty) + "SELECT set_config('app.organization_id', @org, true)", connection, transaction);
        setup.Parameters.AddWithValue("org", organizationId.ToString());
        await setup.ExecuteNonQueryAsync(cancellationToken);
    }
}
