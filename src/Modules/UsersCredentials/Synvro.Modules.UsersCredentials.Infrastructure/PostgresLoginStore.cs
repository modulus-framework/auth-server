using Npgsql;
using NpgsqlTypes;
using Synvro.BuildingBlocks.Application;
using Synvro.BuildingBlocks.Application.Events;
using Synvro.BuildingBlocks.Infrastructure.Persistence;
using Synvro.Modules.UsersCredentials.Application;
using Synvro.Modules.UsersCredentials.Contracts;
using Synvro.Modules.UsersCredentials.Domain;

namespace Synvro.Modules.UsersCredentials.Infrastructure;

/// <summary>
/// Login persistence. The login runs before any unit of work, so each call uses its own transaction as <c>synvro_app</c> with <c>app.organization_id</c> set: RLS limits every row to
/// the organization. The failure counter is incremented atomically in SQL, so parallel guesses cannot undercount.
/// </summary>
public sealed class PostgresLoginStore(NpgsqlDataSource dataSource, ICorrelationContext? correlation = null) : ILoginStore
{
    public async Task RecordRejectedAsync(Guid organizationId, Guid? userId, string reason, CancellationToken cancellationToken)
    {
        await using var scope = await Scope.OpenAsync(dataSource, organizationId, readOnly: false, cancellationToken);
        await AuditFailureAsync(scope, organizationId, userId, reason, cancellationToken);
        await scope.CommitAsync(cancellationToken);
    }

    /// <summary>A failed sign-in (AS-AUD-02). Nobody authenticated, so the actor is anonymous; the account, when the identifier matched one, is the target. What was typed is never recorded.</summary>
    private Task AuditFailureAsync(Scope scope, Guid organizationId, Guid? userId, string reason, CancellationToken cancellationToken) =>
        OutboxAudit.AppendAsync(
            scope.Connection,
            scope.Transaction,
            organizationId,
            new AuditEntry("user.sign_in", "anonymous", null, userId is null ? null : "user", userId) { Outcome = AuditEntry.Failed, Failure = reason },
            correlation?.Id,
            DateTimeOffset.UtcNow,
            cancellationToken);

    public async Task<LoginRecord?> FindAsync(Guid organizationId, string identifier, IReadOnlyList<byte[]> browsers, DateTimeOffset now, CancellationToken cancellationToken)
    {
        await using var scope = await Scope.OpenAsync(dataSource, organizationId, readOnly: true, cancellationToken);
        await using var cmd = scope.Command(
            """
            SELECT u.id, u.username, u.display_name, u.status, c.hash, COALESCE(c.failed_attempts, 0), u.locked_until, b.token_hash, b.failed_attempts, b.locked_until
            FROM users.users u LEFT JOIN users.password_credentials c ON c.user_id = u.id
            LEFT JOIN LATERAL (SELECT k.token_hash, k.failed_attempts, k.locked_until FROM users.known_browsers k
              WHERE k.user_id = u.id AND k.token_hash = ANY(@browsers) AND k.expires_at > @now ORDER BY k.token_hash LIMIT 1) b ON true
            WHERE lower(u.username) = @id
               OR EXISTS (SELECT 1 FROM users.user_emails e WHERE e.user_id = u.id AND e.email_normalized = @id AND e.verified_at IS NOT NULL)
            LIMIT 2
            """);
        cmd.Parameters.AddWithValue("id", identifier);
        // The same query with or without a cookie, so that its time says nothing about the account.
        cmd.Parameters.Add(new NpgsqlParameter("browsers", NpgsqlDbType.Array | NpgsqlDbType.Bytea) { Value = browsers.ToArray() });
        cmd.Parameters.AddWithValue("now", now);
        await using var reader = await cmd.ExecuteReaderAsync(cancellationToken);
        var rows = new List<LoginRecord>();
        while (await reader.ReadAsync(cancellationToken))
        {
            rows.Add(new LoginRecord(
                reader.GetGuid(0),
                reader.GetString(1),
                reader.IsDBNull(2) ? null : reader.GetString(2),
                Enum.Parse<UserStatus>(reader.GetString(3)),
                reader.IsDBNull(4) ? null : reader.GetString(4),
                reader.GetInt32(5),
                reader.IsDBNull(6) ? null : reader.GetFieldValue<DateTimeOffset>(6),
                reader.IsDBNull(7) ? null : new KnownBrowser(reader.GetFieldValue<byte[]>(7), reader.GetInt32(8), reader.IsDBNull(9) ? null : reader.GetFieldValue<DateTimeOffset>(9))));
        }

        // Two different users match (a username equal to another user's verified email): ambiguous, so nobody logs in with it.
        return rows.Count == 1 ? rows[0] : null;
    }

    public async Task RecordFailureAsync(Guid organizationId, Guid userId, byte[]? browser, int attempts, DateTimeOffset? lockedUntil, CancellationToken cancellationToken)
    {
        await using var scope = await Scope.OpenAsync(dataSource, organizationId, readOnly: false, cancellationToken);
        if (browser is not null)
        {
            if (await CountAgainstBrowserAsync(scope, userId, browser, attempts, lockedUntil, cancellationToken))
            {
                await LockStartedAsync(scope, organizationId, userId, UserLockTypes.KnownBrowserPassword, cancellationToken);
            }

            await AuditFailureAsync(scope, organizationId, userId, "wrong_password", cancellationToken);
            await scope.CommitAsync(cancellationToken);
            return;
        }

        int stored;
        await using (var cmd = scope.Command(
            "UPDATE users.password_credentials SET failed_attempts = GREATEST(failed_attempts + 1, @attempts), last_failed_at = now() WHERE user_id = @id RETURNING failed_attempts"))
        {
            cmd.Parameters.AddWithValue("attempts", attempts);
            cmd.Parameters.AddWithValue("id", userId);
            if (await cmd.ExecuteScalarAsync(cancellationToken) is not int value)
            {
                return;
            }

            stored = value;
        }

        // The caller computed the lock from what it read; if parallel failures raised the counter further, lock by the stored value.
        var until = stored == attempts ? lockedUntil : LockoutPolicy.LockedUntil(stored, DateTimeOffset.UtcNow);
        await using (var cmd = scope.Command("UPDATE users.users SET locked_until = @until, updated_at = now() WHERE id = @id"))
        {
            cmd.Parameters.Add(new NpgsqlParameter("until", NpgsqlDbType.TimestampTz) { Value = (object?)until ?? DBNull.Value });
            cmd.Parameters.AddWithValue("id", userId);
            await cmd.ExecuteNonQueryAsync(cancellationToken);
        }

        if (until is not null)
        {
            await LockStartedAsync(scope, organizationId, userId, UserLockTypes.AccountPassword, cancellationToken);
        }

        await AuditFailureAsync(scope, organizationId, userId, "wrong_password", cancellationToken);
        await scope.CommitAsync(cancellationToken);
    }

    /// <summary>AS-USR-27: published in the transaction that sets the lock. A locked sign-in is refused before it is counted, so each event is a lock that starts.</summary>
    private Task LockStartedAsync(Scope scope, Guid organizationId, Guid userId, string lockType, CancellationToken cancellationToken) =>
        StoreEvents.AppendAsync(
            scope.Connection, scope.Transaction, UserEventTypes.UserLocked, organizationId, new EventActor("anonymous", null), new UserLocked(userId, lockType), correlation?.Id, DateTimeOffset.UtcNow, cancellationToken);

    /// <summary>As for the account, below, on the browser's own row. True when this failure set a lock. A row that has gone meanwhile (a reset, a sign-in that replaced it) leaves nothing to count against.</summary>
    private static async Task<bool> CountAgainstBrowserAsync(Scope scope, Guid userId, byte[] browser, int attempts, DateTimeOffset? lockedUntil, CancellationToken cancellationToken)
    {
        int stored;
        await using (var cmd = scope.Command("UPDATE users.known_browsers SET failed_attempts = GREATEST(failed_attempts + 1, @attempts) WHERE user_id = @id AND token_hash = @browser RETURNING failed_attempts"))
        {
            cmd.Parameters.AddWithValue("attempts", attempts);
            cmd.Parameters.AddWithValue("id", userId);
            cmd.Parameters.AddWithValue("browser", browser);
            if (await cmd.ExecuteScalarAsync(cancellationToken) is not int value)
            {
                return false;
            }

            stored = value;
        }

        var until = stored == attempts ? lockedUntil : LockoutPolicy.LockedUntil(stored, DateTimeOffset.UtcNow);
        await using var set = scope.Command("UPDATE users.known_browsers SET locked_until = @until WHERE user_id = @id AND token_hash = @browser");
        set.Parameters.Add(new NpgsqlParameter("until", NpgsqlDbType.TimestampTz) { Value = (object?)until ?? DBNull.Value });
        set.Parameters.AddWithValue("id", userId);
        set.Parameters.AddWithValue("browser", browser);
        await set.ExecuteNonQueryAsync(cancellationToken);
        return until is not null;
    }

    public async Task RecordSuccessAsync(Guid organizationId, Guid userId, byte[]? browser, PasswordRehash? rehash, DateTimeOffset now, CancellationToken cancellationToken)
    {
        await using var scope = await Scope.OpenAsync(dataSource, organizationId, readOnly: false, cancellationToken);
        await using (var cmd = scope.Command(
            """
            UPDATE users.password_credentials
            SET failed_attempts = CASE WHEN EXISTS (SELECT 1 FROM users.users u WHERE u.id = @id AND u.locked_until > @now) THEN failed_attempts ELSE 0 END,
                last_failed_at = CASE WHEN EXISTS (SELECT 1 FROM users.users u WHERE u.id = @id AND u.locked_until > @now) THEN last_failed_at END,
                hash = CASE WHEN hash = @previous THEN @hash ELSE hash END,
                algorithm = CASE WHEN hash = @previous THEN @algorithm ELSE algorithm END,
                needs_rehash = false,
                changed_at = CASE WHEN hash = @previous THEN @now ELSE changed_at END
            WHERE user_id = @id
            """))
        {
            // Without a rehash @previous is null, which equals nothing.
            cmd.Parameters.Add(new NpgsqlParameter("previous", NpgsqlDbType.Text) { Value = (object?)rehash?.PreviousHash ?? DBNull.Value });
            cmd.Parameters.Add(new NpgsqlParameter("hash", NpgsqlDbType.Text) { Value = (object?)rehash?.Hash ?? DBNull.Value });
            cmd.Parameters.Add(new NpgsqlParameter("algorithm", NpgsqlDbType.Text) { Value = (object?)rehash?.Algorithm ?? DBNull.Value });
            cmd.Parameters.AddWithValue("now", now);
            cmd.Parameters.AddWithValue("id", userId);
            await cmd.ExecuteNonQueryAsync(cancellationToken);
        }

        // A lock in force stays: a known browser signs in past it, and that must give nobody else their tries back.
        await using (var cmd = scope.Command("UPDATE users.users SET locked_until = CASE WHEN locked_until > @now THEN locked_until END, last_login_at = @now, updated_at = now() WHERE id = @id"))
        {
            cmd.Parameters.AddWithValue("now", now);
            cmd.Parameters.AddWithValue("id", userId);
            await cmd.ExecuteNonQueryAsync(cancellationToken);
        }

        if (browser is not null)
        {
            await using var cmd = scope.Command("UPDATE users.known_browsers SET failed_attempts = 0, locked_until = NULL WHERE user_id = @id AND token_hash = @browser");
            cmd.Parameters.AddWithValue("id", userId);
            cmd.Parameters.AddWithValue("browser", browser);
            await cmd.ExecuteNonQueryAsync(cancellationToken);
        }

        await scope.CommitAsync(cancellationToken);
    }

    internal sealed class Scope : IAsyncDisposable
    {
        private readonly NpgsqlConnection _connection;
        private readonly NpgsqlTransaction _transaction;

        private Scope(NpgsqlConnection connection, NpgsqlTransaction transaction)
        {
            _connection = connection;
            _transaction = transaction;
        }

        public static async Task<Scope> OpenAsync(NpgsqlDataSource dataSource, Guid organizationId, bool readOnly, CancellationToken cancellationToken)
        {
            var connection = await dataSource.OpenConnectionAsync(cancellationToken);
            var transaction = await connection.BeginTransactionAsync(cancellationToken);
            await using var setup = new NpgsqlCommand((readOnly ? "SET TRANSACTION READ ONLY; " : string.Empty) + "SELECT set_config('app.organization_id', @org, true)", connection, transaction);
            setup.Parameters.AddWithValue("org", organizationId.ToString());
            await setup.ExecuteNonQueryAsync(cancellationToken);
            return new Scope(connection, transaction);
        }

        public NpgsqlCommand Command(string sql) => new(sql, _connection, _transaction);

        public NpgsqlConnection Connection => _connection;

        /// <summary>For another module's contract that has to take part in this transaction (owner invitation acceptance).</summary>
        public NpgsqlTransaction Transaction => _transaction;

        public Task CommitAsync(CancellationToken cancellationToken) => _transaction.CommitAsync(cancellationToken);

        public async ValueTask DisposeAsync()
        {
            await _transaction.DisposeAsync();
            await _connection.DisposeAsync();
        }
    }
}
