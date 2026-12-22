using System.Text.Json;
using Npgsql;
using NpgsqlTypes;
using Synvro.BuildingBlocks.Application;
using Synvro.BuildingBlocks.Application.Events;
using Synvro.BuildingBlocks.Infrastructure.Persistence;
using Synvro.Modules.MfaTotp.Application;
using Synvro.Modules.MfaTotp.Contracts;

namespace Synvro.Modules.MfaTotp.Infrastructure;

/// <summary>Each call is its own transaction as <c>synvro_app</c> with <c>app.organization_id</c> set, so row-level security limits it to the organization. Step and failure updates are single statements: the row lock serialises concurrent attempts.</summary>
public sealed class PostgresTotpStore(NpgsqlDataSource dataSource, ICorrelationContext? correlation = null) : ITotpStore
{
    public async Task<TotpFactor?> FindAsync(Guid organizationId, Guid userId, CancellationToken cancellationToken)
    {
        await using var connection = await OpenAsync(organizationId, cancellationToken);
        await using var cmd = new NpgsqlCommand("SELECT id, user_id, secret_cipher, status, last_step, locked_until FROM mfa.totp_factors WHERE user_id = @user", connection.Connection, connection.Transaction);
        cmd.Parameters.AddWithValue("user", userId);
        await using var r = await cmd.ExecuteReaderAsync(cancellationToken);
        if (!await r.ReadAsync(cancellationToken))
        {
            return null;
        }

        return new TotpFactor(r.GetGuid(0), r.GetGuid(1), r.GetFieldValue<byte[]>(2), r.GetString(3) == "Active", r.IsDBNull(4) ? null : r.GetInt64(4), r.IsDBNull(5) ? null : r.GetFieldValue<DateTimeOffset>(5));
    }

    public async Task<bool> UpsertPendingAsync(Guid organizationId, Guid userId, byte[] secretCipher, CancellationToken cancellationToken)
    {
        await using var connection = await OpenAsync(organizationId, cancellationToken);
        await using var cmd = new NpgsqlCommand(
            """
            INSERT INTO mfa.totp_factors (id, organization_id, user_id, secret_cipher, status) VALUES (@id, @org, @user, @cipher, 'Pending')
            ON CONFLICT (organization_id, user_id) DO UPDATE
              SET secret_cipher = EXCLUDED.secret_cipher, last_step = NULL, failures = 0, locked_until = NULL, created_at = now()
              WHERE mfa.totp_factors.status = 'Pending'
            """,
            connection.Connection,
            connection.Transaction);
        cmd.Parameters.AddWithValue("id", Guid.CreateVersion7());
        cmd.Parameters.AddWithValue("org", organizationId);
        cmd.Parameters.AddWithValue("user", userId);
        cmd.Parameters.Add(new NpgsqlParameter("cipher", NpgsqlDbType.Bytea) { Value = secretCipher });
        var changed = await cmd.ExecuteNonQueryAsync(cancellationToken) == 1;
        await connection.Transaction.CommitAsync(cancellationToken);
        return changed;
    }

    public async Task<bool> AcceptStepAsync(Guid organizationId, Guid factorId, long step, bool activate, CancellationToken cancellationToken)
    {
        await using var connection = await OpenAsync(organizationId, cancellationToken);
        await using var cmd = new NpgsqlCommand(
            """
            UPDATE mfa.totp_factors
            SET last_step = @step, failures = 0,
                status = CASE WHEN @activate THEN 'Active' ELSE status END,
                confirmed_at = CASE WHEN @activate THEN now() ELSE confirmed_at END
            WHERE id = @id AND (last_step IS NULL OR last_step < @step)
            RETURNING user_id
            """,
            connection.Connection,
            connection.Transaction);
        cmd.Parameters.AddWithValue("id", factorId);
        cmd.Parameters.AddWithValue("step", step);
        cmd.Parameters.AddWithValue("activate", activate);
        var user = await cmd.ExecuteScalarAsync(cancellationToken) as Guid?;
        var accepted = user is not null;
        if (accepted && activate)
        {
            // FR-MFA-007: the user proved the code of the new authenticator; recorded with the activation, by the user.
            await OutboxAudit.AppendAsync(connection.Connection, connection.Transaction, organizationId, new AuditEntry("user.mfa.enroll", "user", user, "user", user), correlation?.Id, DateTimeOffset.UtcNow, cancellationToken);
        }

        await connection.Transaction.CommitAsync(cancellationToken);
        return accepted;
    }

    public async Task<int> RecordFailureAsync(Guid organizationId, Guid factorId, CancellationToken cancellationToken)
    {
        await using var connection = await OpenAsync(organizationId, cancellationToken);
        int failures;
        Guid user;
        await using (var cmd = new NpgsqlCommand("UPDATE mfa.totp_factors SET failures = failures + 1 WHERE id = @id RETURNING failures, user_id", connection.Connection, connection.Transaction))
        {
            cmd.Parameters.AddWithValue("id", factorId);
            await using var r = await cmd.ExecuteReaderAsync(cancellationToken);
            if (!await r.ReadAsync(cancellationToken))
            {
                return 0;
            }

            (failures, user) = (r.GetInt32(0), r.GetGuid(1));
        }

        await AuditFailureAsync(connection, organizationId, user, cancellationToken);
        await connection.Transaction.CommitAsync(cancellationToken);
        return failures;
    }

    public async Task RecordRejectedAsync(Guid organizationId, Guid userId, CancellationToken cancellationToken)
    {
        await using var connection = await OpenAsync(organizationId, cancellationToken);
        await AuditFailureAsync(connection, organizationId, userId, cancellationToken);
        await connection.Transaction.CommitAsync(cancellationToken);
    }

    /// <summary>A refused second-step code (AS-AUD-02): the account is the target; the code is never recorded.</summary>
    private Task AuditFailureAsync(Scope connection, Guid organizationId, Guid userId, CancellationToken cancellationToken) =>
        OutboxAudit.AppendAsync(connection.Connection, connection.Transaction, organizationId, new AuditEntry("user.mfa.verify", "anonymous", null, "user", userId) { Outcome = AuditEntry.Failed }, correlation?.Id, DateTimeOffset.UtcNow, cancellationToken);

    public async Task LockAsync(Guid organizationId, Guid factorId, DateTimeOffset until, CancellationToken cancellationToken)
    {
        await using var connection = await OpenAsync(organizationId, cancellationToken);
        await using var cmd = new NpgsqlCommand("UPDATE mfa.totp_factors SET locked_until = GREATEST(locked_until, @until) WHERE id = @id RETURNING user_id", connection.Connection, connection.Transaction);
        cmd.Parameters.AddWithValue("id", factorId);
        cmd.Parameters.AddWithValue("until", until);
        if (await cmd.ExecuteScalarAsync(cancellationToken) is Guid user)
        {
            // AS-USR-27: published with the lock. A locked code is refused before it is counted, so each event is a lock that starts.
            await StoreEvents.AppendAsync(
                connection.Connection, connection.Transaction, MfaEventTypes.Locked, organizationId, new EventActor("anonymous", null), new MfaLocked(user), correlation?.Id, DateTimeOffset.UtcNow, cancellationToken);
        }

        await connection.Transaction.CommitAsync(cancellationToken);
    }

    public async Task RemoveFactorAsync(Guid organizationId, Guid userId, bool ownRemoval, CancellationToken cancellationToken)
    {
        await using var connection = await OpenAsync(organizationId, cancellationToken);
        foreach (var table in new[] { "mfa.recovery_codes", "mfa.login_challenges", "mfa.totp_factors" })
        {
            await using var cmd = new NpgsqlCommand($"DELETE FROM {table} WHERE user_id = @user", connection.Connection, connection.Transaction);
            cmd.Parameters.AddWithValue("user", userId);
            await cmd.ExecuteNonQueryAsync(cancellationToken);
        }

        if (ownRemoval)
        {
            await OutboxAudit.AppendAsync(connection.Connection, connection.Transaction, organizationId, new AuditEntry("user.mfa.remove", "user", userId, "user", userId), correlation?.Id, DateTimeOffset.UtcNow, cancellationToken);
        }

        await connection.Transaction.CommitAsync(cancellationToken);
    }

    public async Task AddChallengeAsync(Guid organizationId, Guid userId, byte[] tokenHash, DateTimeOffset expiresAt, CancellationToken cancellationToken)
    {
        await using var connection = await OpenAsync(organizationId, cancellationToken);
        await using var cmd = new NpgsqlCommand("INSERT INTO mfa.login_challenges (id, organization_id, user_id, token_hash, expires_at) VALUES (@id, @org, @user, @hash, @exp)", connection.Connection, connection.Transaction);
        cmd.Parameters.AddWithValue("id", Guid.CreateVersion7());
        cmd.Parameters.AddWithValue("org", organizationId);
        cmd.Parameters.AddWithValue("user", userId);
        cmd.Parameters.Add(new NpgsqlParameter("hash", NpgsqlDbType.Bytea) { Value = tokenHash });
        cmd.Parameters.AddWithValue("exp", expiresAt);
        await cmd.ExecuteNonQueryAsync(cancellationToken);
        await connection.Transaction.CommitAsync(cancellationToken);
    }

    public async Task<Guid?> FindChallengeAsync(Guid organizationId, byte[] tokenHash, DateTimeOffset now, CancellationToken cancellationToken)
    {
        await using var connection = await OpenAsync(organizationId, cancellationToken);
        await using var cmd = new NpgsqlCommand("SELECT user_id FROM mfa.login_challenges WHERE token_hash = @hash AND consumed_at IS NULL AND expires_at > @now", connection.Connection, connection.Transaction);
        cmd.Parameters.Add(new NpgsqlParameter("hash", NpgsqlDbType.Bytea) { Value = tokenHash });
        cmd.Parameters.AddWithValue("now", now);
        return await cmd.ExecuteScalarAsync(cancellationToken) as Guid?;
    }

    public async Task<bool> ConsumeChallengeAsync(Guid organizationId, byte[] tokenHash, DateTimeOffset now, CancellationToken cancellationToken)
    {
        await using var connection = await OpenAsync(organizationId, cancellationToken);
        await using var cmd = new NpgsqlCommand("UPDATE mfa.login_challenges SET consumed_at = @now WHERE token_hash = @hash AND consumed_at IS NULL AND expires_at > @now", connection.Connection, connection.Transaction);
        cmd.Parameters.Add(new NpgsqlParameter("hash", NpgsqlDbType.Bytea) { Value = tokenHash });
        cmd.Parameters.AddWithValue("now", now);
        var consumed = await cmd.ExecuteNonQueryAsync(cancellationToken) == 1;
        await connection.Transaction.CommitAsync(cancellationToken);
        return consumed;
    }

    public async Task ResetFailuresAsync(Guid organizationId, Guid factorId, CancellationToken cancellationToken)
    {
        await using var connection = await OpenAsync(organizationId, cancellationToken);
        await using var cmd = new NpgsqlCommand("UPDATE mfa.totp_factors SET failures = 0 WHERE id = @id", connection.Connection, connection.Transaction);
        cmd.Parameters.AddWithValue("id", factorId);
        await cmd.ExecuteNonQueryAsync(cancellationToken);
        await connection.Transaction.CommitAsync(cancellationToken);
    }

    public async Task ReplaceRecoveryCodesAsync(Guid organizationId, Guid userId, IReadOnlyList<byte[]> hashes, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(hashes);
        await using var connection = await OpenAsync(organizationId, cancellationToken);
        await using (var delete = new NpgsqlCommand("DELETE FROM mfa.recovery_codes WHERE user_id = @user", connection.Connection, connection.Transaction))
        {
            delete.Parameters.AddWithValue("user", userId);
            await delete.ExecuteNonQueryAsync(cancellationToken);
        }

        foreach (var hash in hashes)
        {
            await using var insert = new NpgsqlCommand("INSERT INTO mfa.recovery_codes (id, organization_id, user_id, code_hash) VALUES (@id, @org, @user, @hash)", connection.Connection, connection.Transaction);
            insert.Parameters.AddWithValue("id", Guid.CreateVersion7());
            insert.Parameters.AddWithValue("org", organizationId);
            insert.Parameters.AddWithValue("user", userId);
            insert.Parameters.Add(new NpgsqlParameter("hash", NpgsqlDbType.Bytea) { Value = hash });
            await insert.ExecuteNonQueryAsync(cancellationToken);
        }

        // FR-MFA-007: the old codes stopped working and new ones exist; by the user, no code in the record.
        await OutboxAudit.AppendAsync(connection.Connection, connection.Transaction, organizationId, new AuditEntry("user.mfa.recovery_codes.regenerate", "user", userId, "user", userId), correlation?.Id, DateTimeOffset.UtcNow, cancellationToken);
        await connection.Transaction.CommitAsync(cancellationToken);
    }

    public async Task<bool> ConsumeRecoveryCodeAsync(Guid organizationId, Guid userId, byte[] hash, CancellationToken cancellationToken)
    {
        await using var connection = await OpenAsync(organizationId, cancellationToken);
        await using var cmd = new NpgsqlCommand("UPDATE mfa.recovery_codes SET used_at = now() WHERE user_id = @user AND code_hash = @hash AND used_at IS NULL", connection.Connection, connection.Transaction);
        cmd.Parameters.AddWithValue("user", userId);
        cmd.Parameters.Add(new NpgsqlParameter("hash", NpgsqlDbType.Bytea) { Value = hash });
        var consumed = await cmd.ExecuteNonQueryAsync(cancellationToken) == 1;
        if (consumed)
        {
            await RecordUseAsync(connection, organizationId, userId, cancellationToken);
        }

        await connection.Transaction.CommitAsync(cancellationToken);
        return consumed;
    }

    private async Task RecordUseAsync(Scope connection, Guid organizationId, Guid userId, CancellationToken cancellationToken)
    {
        // The code is presented by the user themself, after the password (or from their signed-in account page).
        var actor = new EventActor("user", userId);
        var correlationId = correlation?.Id ?? Guid.CreateVersion7().ToString("N");
        var now = DateTimeOffset.UtcNow;
        await AuditOutbox.InsertAsync(connection.Connection, connection.Transaction, AuditOutbox.Recorded, organizationId,
            JsonSerializer.Serialize(new { action = "user.mfa.recovery_code.use", actor, target = new { Type = "user", Id = userId } }), correlationId, now, cancellationToken);

        await using var insert = new NpgsqlCommand(
            "INSERT INTO core.outbox_messages (id, organization_id, type, payload, correlation_id, created_at) VALUES (@id, @org, @type, @payload::jsonb, @cid, @at)",
            connection.Connection,
            connection.Transaction);
        insert.Parameters.AddWithValue("id", Guid.CreateVersion7());
        insert.Parameters.AddWithValue("org", organizationId);
        insert.Parameters.AddWithValue("type", MfaEventTypes.RecoveryCodeUsed);
        insert.Parameters.AddWithValue("payload", JsonSerializer.Serialize(new { actor, data = new MfaRecoveryCodeUsed(userId) }));
        insert.Parameters.AddWithValue("cid", correlationId);
        insert.Parameters.AddWithValue("at", now);
        await insert.ExecuteNonQueryAsync(cancellationToken);
    }

    public async Task<int> CountRecoveryCodesAsync(Guid organizationId, Guid userId, CancellationToken cancellationToken)
    {
        await using var connection = await OpenAsync(organizationId, cancellationToken);
        await using var cmd = new NpgsqlCommand("SELECT count(*) FROM mfa.recovery_codes WHERE user_id = @user AND used_at IS NULL", connection.Connection, connection.Transaction);
        cmd.Parameters.AddWithValue("user", userId);
        return (int)(long)(await cmd.ExecuteScalarAsync(cancellationToken))!;
    }

    private async Task<Scope> OpenAsync(Guid organizationId, CancellationToken cancellationToken)
    {
        var connection = await dataSource.OpenConnectionAsync(cancellationToken);
        var transaction = await connection.BeginTransactionAsync(cancellationToken);
        await using var set = new NpgsqlCommand("SELECT set_config('app.organization_id', @org, true)", connection, transaction);
        set.Parameters.AddWithValue("org", organizationId.ToString());
        await set.ExecuteNonQueryAsync(cancellationToken);
        return new Scope(connection, transaction);
    }

    private sealed class Scope(NpgsqlConnection connection, NpgsqlTransaction transaction) : IAsyncDisposable
    {
        public NpgsqlConnection Connection { get; } = connection;

        public NpgsqlTransaction Transaction { get; } = transaction;

        public async ValueTask DisposeAsync()
        {
            await Transaction.DisposeAsync();
            await Connection.DisposeAsync();
        }
    }
}
