using System.Text.Json;
using Npgsql;
using NpgsqlTypes;
using Synvro.BuildingBlocks.Application.Events;
using Synvro.BuildingBlocks.Infrastructure.Persistence;
using Synvro.Modules.UsersCredentials.Application;
using Synvro.Modules.UsersCredentials.Contracts;
using Synvro.Modules.UsersCredentials.Domain;

namespace Synvro.Modules.UsersCredentials.Infrastructure;

/// <summary>What a reset and a change do alike when they replace a password, inside the caller's transaction.</summary>
internal static class PasswordReplacement
{
    /// <summary>The replaced password joins the history, what the rule no longer needs is deleted, and the new one is stored as set now.</summary>
    public static async Task SetAsync(PostgresLoginStore.Scope scope, Guid organizationId, Guid userId, string hash, string algorithm, int historyCount, DateTimeOffset now, CancellationToken cancellationToken)
    {
        // FOR UPDATE: it must be the one the statement below replaces.
        await using (var keep = scope.Command("INSERT INTO users.password_history (id, organization_id, user_id, hash, replaced_at) SELECT @id, organization_id, user_id, hash, @now FROM users.password_credentials WHERE user_id = @u FOR UPDATE"))
        {
            keep.Parameters.AddWithValue("id", Guid.CreateVersion7());
            keep.Parameters.AddWithValue("u", userId);
            keep.Parameters.AddWithValue("now", now);
            await keep.ExecuteNonQueryAsync(cancellationToken);
        }

        await using (var trim = scope.Command("DELETE FROM users.password_history WHERE user_id = @u AND id NOT IN (SELECT id FROM users.password_history WHERE user_id = @u ORDER BY replaced_at DESC, id DESC LIMIT @earlier)"))
        {
            trim.Parameters.AddWithValue("u", userId);
            trim.Parameters.AddWithValue("earlier", Math.Max(0, historyCount - 1));
            await trim.ExecuteNonQueryAsync(cancellationToken);
        }

        await using var set = scope.Command("INSERT INTO users.password_credentials (user_id, organization_id, hash, algorithm, needs_rehash, changed_at) VALUES (@u, @o, @hash, @alg, false, @now) ON CONFLICT (user_id) DO UPDATE SET hash = @hash, algorithm = @alg, needs_rehash = false, must_change = false, changed_at = @now");
        set.Parameters.AddWithValue("u", userId);
        set.Parameters.AddWithValue("o", organizationId);
        set.Parameters.AddWithValue("hash", hash);
        set.Parameters.AddWithValue("alg", algorithm);
        set.Parameters.AddWithValue("now", now);
        await set.ExecuteNonQueryAsync(cancellationToken);
    }

    /// <summary>Known browsers and open reset links belong to the replaced password.</summary>
    public static async Task ForgetAsync(PostgresLoginStore.Scope scope, Guid userId, DateTimeOffset now, CancellationToken cancellationToken)
    {
        await using (var forget = scope.Command("DELETE FROM users.known_browsers WHERE user_id = @u"))
        {
            forget.Parameters.AddWithValue("u", userId);
            await forget.ExecuteNonQueryAsync(cancellationToken);
        }

        await using var links = scope.Command("UPDATE users.password_reset_tokens SET used_at = @now WHERE user_id = @u AND used_at IS NULL");
        links.Parameters.AddWithValue("now", now);
        links.Parameters.AddWithValue("u", userId);
        await links.ExecuteNonQueryAsync(cancellationToken);
    }
}

/// <summary>A user's change of their own password (FR-USR-003). Runs as <c>synvro_app</c> with <c>app.organization_id</c> set per transaction (RLS).</summary>
public sealed class PostgresPasswordChangeStore(NpgsqlDataSource dataSource) : IPasswordChangeStore
{
    public async Task<ChangeTarget?> FindAsync(Guid organizationId, Guid userId, IReadOnlyList<byte[]> browsers, DateTimeOffset now, CancellationToken cancellationToken)
    {
        await using var scope = await PostgresLoginStore.Scope.OpenAsync(dataSource, organizationId, readOnly: true, cancellationToken);
        await using var cmd = scope.Command("""
            SELECT u.status, c.hash, COALESCE((SELECT e.email_normalized FROM users.user_emails e WHERE e.user_id = u.id AND e.is_primary), u.username),
                   COALESCE(c.failed_attempts, 0), u.locked_until, b.token_hash, b.failed_attempts, b.locked_until
            FROM users.users u LEFT JOIN users.password_credentials c ON c.user_id = u.id
            LEFT JOIN LATERAL (SELECT k.token_hash, k.failed_attempts, k.locked_until FROM users.known_browsers k
              WHERE k.user_id = u.id AND k.token_hash = ANY(@browsers) AND k.expires_at > @now ORDER BY k.token_hash LIMIT 1) b ON true
            WHERE u.id = @id
            """);
        cmd.Parameters.AddWithValue("id", userId);
        cmd.Parameters.Add(new NpgsqlParameter("browsers", NpgsqlDbType.Array | NpgsqlDbType.Bytea) { Value = browsers.ToArray() });
        cmd.Parameters.AddWithValue("now", now);
        await using var r = await cmd.ExecuteReaderAsync(cancellationToken);
        if (!await r.ReadAsync(cancellationToken))
        {
            return null;
        }

        return new ChangeTarget(
            Enum.Parse<UserStatus>(r.GetString(0)),
            r.IsDBNull(1) ? null : r.GetString(1),
            r.GetString(2),
            r.GetInt32(3),
            r.IsDBNull(4) ? null : r.GetFieldValue<DateTimeOffset>(4),
            r.IsDBNull(5) ? null : new KnownBrowser(r.GetFieldValue<byte[]>(5), r.GetInt32(6), r.IsDBNull(7) ? null : r.GetFieldValue<DateTimeOffset>(7)));
    }

    public async Task<bool> ReplaceAsync(Guid organizationId, Guid userId, string previousHash, string newPasswordHash, string algorithm, int historyCount, DateTimeOffset now, string correlationId, CancellationToken cancellationToken)
    {
        await using var scope = await PostgresLoginStore.Scope.OpenAsync(dataSource, organizationId, readOnly: false, cancellationToken);
        // A reset or another change that came first has replaced the hash: this one then changes nothing.
        await using (var still = scope.Command("SELECT c.hash FROM users.password_credentials c JOIN users.users u ON u.id = c.user_id WHERE c.user_id = @u AND u.status = 'Active' FOR UPDATE OF c"))
        {
            still.Parameters.AddWithValue("u", userId);
            if (await still.ExecuteScalarAsync(cancellationToken) is not string stored || !string.Equals(stored, previousHash, StringComparison.Ordinal))
            {
                return false;
            }
        }

        await PasswordReplacement.SetAsync(scope, organizationId, userId, newPasswordHash, algorithm, historyCount, now, cancellationToken);
        await PasswordReplacement.ForgetAsync(scope, userId, now, cancellationToken);
        // As at a sign-in: an account lock in force (the change came from a known browser) keeps its count, so that others get no tries back.
        await using (var counter = scope.Command("UPDATE users.password_credentials c SET failed_attempts = 0, last_failed_at = NULL FROM users.users u WHERE c.user_id = @u AND u.id = c.user_id AND (u.locked_until IS NULL OR u.locked_until <= @now)"))
        {
            counter.Parameters.AddWithValue("u", userId);
            counter.Parameters.AddWithValue("now", now);
            await counter.ExecuteNonQueryAsync(cancellationToken);
        }

        await AuditOutbox.InsertAsync(scope.Connection, scope.Transaction, AuditOutbox.Recorded, organizationId,
            JsonSerializer.Serialize(new { action = "user.password.change", actor = new { Type = "user", Id = userId }, target = new { Type = "user", Id = userId } }), correlationId, now, cancellationToken);
        await StoreEvents.AppendAsync(
            scope.Connection, scope.Transaction, UserEventTypes.PasswordChanged, organizationId, new EventActor("user", userId), new UserPasswordChanged(userId), correlationId, now, cancellationToken);
        await scope.CommitAsync(cancellationToken);
        return true;
    }
}
