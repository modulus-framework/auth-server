using Npgsql;
using NpgsqlTypes;
using Synvro.BuildingBlocks.Application;
using Synvro.BuildingBlocks.Infrastructure.Persistence;
using Synvro.Modules.Sessions.Application;

namespace Synvro.Modules.Sessions.Infrastructure;

/// <summary>Sessions are used by the login pages and endpoints, outside any command's unit of work, so each call runs its own transaction as <c>synvro_app</c> with <c>app.organization_id</c> set (RLS).</summary>
public sealed class PostgresSessionStore(NpgsqlDataSource dataSource, ICorrelationContext? correlation = null) : ISessionStore
{
    /// <summary>A new session is a successful sign-in, whichever way the person authenticated: it is audited in the same transaction (FR-AUD-001, AS-AUD-02).</summary>
    public async Task AddAsync(Guid organizationId, SessionRecord record, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(record);
        await using var connection = await dataSource.OpenConnectionAsync(cancellationToken);
        await using var transaction = await connection.BeginTransactionAsync(cancellationToken);
        await SetOrganizationAsync(connection, transaction, organizationId, readOnly: false, cancellationToken);
        await using (var c = new NpgsqlCommand("INSERT INTO sessions.sessions (id, organization_id, user_id, token_hash, created_at, auth_time, last_seen_at, absolute_expires_at, amr, device_id) VALUES (@id, @org, @user, @hash, @created, @auth, @seen, @abs, @amr, @device)", connection, transaction))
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
            c.Parameters.Add(new NpgsqlParameter("device", NpgsqlDbType.Uuid) { Value = (object?)record.DeviceId ?? DBNull.Value });
            await c.ExecuteNonQueryAsync(cancellationToken);
        }

        await OutboxAudit.AppendAsync(connection, transaction, organizationId, new AuditEntry("user.sign_in", "user", record.UserId, "session", record.Id) { Methods = record.Amr }, correlation?.Id, record.CreatedAt, cancellationToken);
        await transaction.CommitAsync(cancellationToken);
    }

    public Task<SessionRecord?> FindByHashAsync(Guid organizationId, byte[] tokenHash, CancellationToken cancellationToken) =>
        FindAsync(organizationId, "token_hash = @key", new NpgsqlParameter("key", NpgsqlDbType.Bytea) { Value = tokenHash }, cancellationToken);

    public Task<SessionRecord?> FindByIdAsync(Guid organizationId, Guid sessionId, CancellationToken cancellationToken) =>
        FindAsync(organizationId, "id = @key", new NpgsqlParameter("key", NpgsqlDbType.Uuid) { Value = sessionId }, cancellationToken);

    // A device that is not Approved blocks the sessions bound to it; under `enforce` so does having no device. Read with the session, so it cannot be skipped or answered from a cache.
    private const string DeviceBlocked =
        "CASE WHEN s.device_id IS NULL THEN EXISTS (SELECT 1 FROM sessions.device_policies p WHERE p.organization_id = s.organization_id AND p.scope_type = 'organization' AND p.mode = 'enforce') " +
        "ELSE NOT EXISTS (SELECT 1 FROM sessions.device_registrations d WHERE d.organization_id = s.organization_id AND d.id = s.device_id AND d.user_id = s.user_id AND d.state = 'Approved') END";

    /// <summary><paramref name="condition"/> is one of the two constants above, never input.</summary>
    private async Task<SessionRecord?> FindAsync(Guid organizationId, string condition, NpgsqlParameter key, CancellationToken cancellationToken)
    {
        await using var connection = await dataSource.OpenConnectionAsync(cancellationToken);
        await using var transaction = await connection.BeginTransactionAsync(cancellationToken);
        await SetOrganizationAsync(connection, transaction, organizationId, readOnly: true, cancellationToken);
        await using var cmd = new NpgsqlCommand(
            "SELECT id, user_id, token_hash, created_at, auth_time, last_seen_at, absolute_expires_at, amr, revoked_at, (SELECT valid_from FROM sessions.organization_sign_outs o WHERE o.organization_id = s.organization_id), " + DeviceBlocked + " FROM sessions.sessions s WHERE " + condition,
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
            r.IsDBNull(8) ? null : r.GetFieldValue<DateTimeOffset>(8),
            r.IsDBNull(9) ? null : r.GetFieldValue<DateTimeOffset>(9)) { DeviceBlocked = r.GetBoolean(10) };
    }

    public async Task<int> SignOutAllAsync(Guid organizationId, DateTimeOffset now, CancellationToken cancellationToken)
    {
        await using var connection = await dataSource.OpenConnectionAsync(cancellationToken);
        await using var transaction = await connection.BeginTransactionAsync(cancellationToken);
        await SetOrganizationAsync(connection, transaction, organizationId, readOnly: false, cancellationToken);
        await using (var gate = new NpgsqlCommand("INSERT INTO sessions.organization_sign_outs (organization_id, valid_from) VALUES (@org, @now) ON CONFLICT (organization_id) DO UPDATE SET valid_from = GREATEST(sessions.organization_sign_outs.valid_from, EXCLUDED.valid_from)", connection, transaction))
        {
            gate.Parameters.AddWithValue("org", organizationId);
            gate.Parameters.AddWithValue("now", now);
            await gate.ExecuteNonQueryAsync(cancellationToken);
        }

        await using var update = new NpgsqlCommand("UPDATE sessions.sessions SET revoked_at = @now WHERE revoked_at IS NULL", connection, transaction);
        update.Parameters.AddWithValue("now", now);
        var ended = await update.ExecuteNonQueryAsync(cancellationToken);
        await transaction.CommitAsync(cancellationToken);
        return ended;
    }

    public async Task<DateTimeOffset?> SignedOutBeforeAsync(Guid organizationId, CancellationToken cancellationToken)
    {
        await using var connection = await dataSource.OpenConnectionAsync(cancellationToken);
        await using var transaction = await connection.BeginTransactionAsync(cancellationToken);
        await SetOrganizationAsync(connection, transaction, organizationId, readOnly: true, cancellationToken);
        await using var cmd = new NpgsqlCommand("SELECT valid_from FROM sessions.organization_sign_outs WHERE organization_id = @org", connection, transaction);
        cmd.Parameters.AddWithValue("org", organizationId);
        await using var reader = await cmd.ExecuteReaderAsync(cancellationToken);
        return await reader.ReadAsync(cancellationToken) ? reader.GetFieldValue<DateTimeOffset>(0) : null;
    }

    public async Task<IReadOnlyList<SessionRecord>> ListOpenForUserAsync(Guid organizationId, Guid userId, DateTimeOffset now, CancellationToken cancellationToken)
    {
        await using var connection = await dataSource.OpenConnectionAsync(cancellationToken);
        await using var transaction = await connection.BeginTransactionAsync(cancellationToken);
        await SetOrganizationAsync(connection, transaction, organizationId, readOnly: true, cancellationToken);
        await using var cmd = new NpgsqlCommand(
            "SELECT id, user_id, token_hash, created_at, auth_time, last_seen_at, absolute_expires_at, amr, revoked_at FROM sessions.sessions WHERE user_id = @user AND revoked_at IS NULL AND absolute_expires_at > @now ORDER BY created_at DESC, id DESC LIMIT 100",
            connection,
            transaction);
        cmd.Parameters.AddWithValue("user", userId);
        cmd.Parameters.AddWithValue("now", now);
        var rows = new List<SessionRecord>();
        await using var r = await cmd.ExecuteReaderAsync(cancellationToken);
        while (await r.ReadAsync(cancellationToken))
        {
            rows.Add(new SessionRecord(r.GetGuid(0), r.GetGuid(1), r.GetFieldValue<byte[]>(2), r.GetFieldValue<DateTimeOffset>(3), r.GetFieldValue<DateTimeOffset>(4), r.GetFieldValue<DateTimeOffset>(5), r.GetFieldValue<DateTimeOffset>(6), r.GetFieldValue<string[]>(7), r.IsDBNull(8) ? null : r.GetFieldValue<DateTimeOffset>(8)));
        }

        return rows;
    }

    public async Task<IReadOnlyList<SessionRecord>> ListLivePageAsync(Guid organizationId, Guid userId, DateTimeOffset now, DateTimeOffset seenAfter, DateTimeOffset createdAfter, Guid? beforeId, int limit, CancellationToken cancellationToken)
    {
        await using var connection = await dataSource.OpenConnectionAsync(cancellationToken);
        await using var transaction = await connection.BeginTransactionAsync(cancellationToken);
        await SetOrganizationAsync(connection, transaction, organizationId, readOnly: true, cancellationToken);
        await using var cmd = new NpgsqlCommand(
            "SELECT id, user_id, token_hash, created_at, auth_time, last_seen_at, absolute_expires_at, amr, revoked_at, unusual FROM sessions.sessions WHERE user_id = @user AND revoked_at IS NULL AND absolute_expires_at > @now AND last_seen_at > @seen AND created_at > @created AND (@before IS NULL OR id < @before) ORDER BY id DESC LIMIT @limit",
            connection,
            transaction);
        cmd.Parameters.AddWithValue("user", userId);
        cmd.Parameters.AddWithValue("now", now);
        cmd.Parameters.AddWithValue("seen", seenAfter);
        cmd.Parameters.AddWithValue("created", createdAfter);
        cmd.Parameters.Add(new NpgsqlParameter("before", NpgsqlDbType.Uuid) { Value = (object?)beforeId ?? DBNull.Value });
        cmd.Parameters.AddWithValue("limit", limit);
        var rows = new List<SessionRecord>();
        await using var r = await cmd.ExecuteReaderAsync(cancellationToken);
        while (await r.ReadAsync(cancellationToken))
        {
            rows.Add(new SessionRecord(r.GetGuid(0), r.GetGuid(1), r.GetFieldValue<byte[]>(2), r.GetFieldValue<DateTimeOffset>(3), r.GetFieldValue<DateTimeOffset>(4), r.GetFieldValue<DateTimeOffset>(5), r.GetFieldValue<DateTimeOffset>(6), r.GetFieldValue<string[]>(7), r.IsDBNull(8) ? null : r.GetFieldValue<DateTimeOffset>(8)) { Unusual = r.GetBoolean(9) });
        }

        return rows;
    }

    public Task MarkUnusualAsync(Guid organizationId, Guid sessionId, CancellationToken cancellationToken) =>
        ExecuteAsync(organizationId, "UPDATE sessions.sessions SET unusual = true WHERE id = @id", c => c.Parameters.AddWithValue("id", sessionId), cancellationToken);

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

    public async Task<bool> RevokeAsync(Guid organizationId, Guid sessionId, SessionEnd how, DateTimeOffset now, CancellationToken cancellationToken) =>
        await EndAsync(organizationId, "id = @key", sessionId, how, now, cancellationToken) == 1;

    public Task<int> RevokeAllForUserAsync(Guid organizationId, Guid userId, DateTimeOffset now, CancellationToken cancellationToken) =>
        EndAsync(organizationId, "user_id = @key", userId, SessionEnd.BySystem, now, cancellationToken);

    public Task<int> RevokeOthersForUserAsync(Guid organizationId, Guid userId, Guid keepSessionId, DateTimeOffset now, CancellationToken cancellationToken) =>
        EndAsync(organizationId, "user_id = @key AND id <> @keep", userId, SessionEnd.BySystem, now, cancellationToken, keepSessionId);

    public async Task<bool> ReplaceTokenHashAsync(Guid organizationId, Guid sessionId, byte[] tokenHash, CancellationToken cancellationToken) =>
        await ExecuteAsync(
            organizationId,
            "UPDATE sessions.sessions SET token_hash = @hash WHERE id = @id AND revoked_at IS NULL",
            c =>
            {
                c.Parameters.Add(new NpgsqlParameter("hash", NpgsqlDbType.Bytea) { Value = tokenHash });
                c.Parameters.AddWithValue("id", sessionId);
            },
            cancellationToken) == 1;

    /// <summary>
    /// Ends the sessions and audits each one in the same transaction. Whoever presented the session's token ended it (logout, or a new sign-in replacing it), so the actor is its user.
    /// Otherwise the actor is the system: the command that caused it (suspension, password reset, token reuse) is audited with its own actor under the same correlation id.
    /// <paramref name="condition"/> is one of the constants above, never input.
    /// </summary>
    private async Task<int> EndAsync(Guid organizationId, string condition, Guid key, SessionEnd how, DateTimeOffset now, CancellationToken cancellationToken, Guid? keep = null)
    {
        await using var connection = await dataSource.OpenConnectionAsync(cancellationToken);
        await using var transaction = await connection.BeginTransactionAsync(cancellationToken);
        await SetOrganizationAsync(connection, transaction, organizationId, readOnly: false, cancellationToken);
        var ended = new List<(Guid Session, Guid User)>();
        await using (var update = new NpgsqlCommand($"UPDATE sessions.sessions SET revoked_at = @now WHERE {condition} AND revoked_at IS NULL RETURNING id, user_id", connection, transaction))
        {
            update.Parameters.AddWithValue("now", now);
            update.Parameters.AddWithValue("key", key);
            if (keep is { } kept)
            {
                update.Parameters.AddWithValue("keep", kept);
            }

            await using var r = await update.ExecuteReaderAsync(cancellationToken);
            while (await r.ReadAsync(cancellationToken))
            {
                ended.Add((r.GetGuid(0), r.GetGuid(1)));
            }
        }

        foreach (var (session, user) in ended)
        {
            var entry = how switch
            {
                SessionEnd.ByHolder => new AuditEntry("session.end", "user", user, "session", session),
                SessionEnd.ByConcurrentLimit => new AuditEntry("session.evict_concurrent", "system", null, "session", session),
                _ => new AuditEntry("session.revoke", "system", null, "session", session),
            };
            await OutboxAudit.AppendAsync(connection, transaction, organizationId, entry, correlation?.Id, now, cancellationToken);
        }

        await transaction.CommitAsync(cancellationToken);
        return ended.Count;
    }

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
