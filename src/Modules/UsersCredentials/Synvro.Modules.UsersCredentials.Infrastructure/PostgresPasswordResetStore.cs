using Synvro.BuildingBlocks.Infrastructure.Persistence;
using Npgsql;
using Synvro.Modules.UsersCredentials.Application;

namespace Synvro.Modules.UsersCredentials.Infrastructure;

/// <summary>Reset tokens and the password change. Runs as <c>synvro_app</c> with <c>app.organization_id</c> set per transaction (RLS).</summary>
public sealed class PostgresPasswordResetStore(NpgsqlDataSource dataSource) : IPasswordResetStore
{
    private const string TargetColumns = "u.id, e.email, e.email_normalized, u.locale";

    public async Task<ResetTarget?> FindUserAsync(Guid organizationId, string emailNormalized, CancellationToken cancellationToken)
    {
        await using var scope = await PostgresLoginStore.Scope.OpenAsync(dataSource, organizationId, readOnly: true, cancellationToken);
        await using var cmd = scope.Command($"SELECT {TargetColumns} FROM users.users u JOIN users.user_emails e ON e.user_id = u.id AND e.verified_at IS NOT NULL WHERE e.email_normalized = @e AND u.status = 'Active' LIMIT 2");
        cmd.Parameters.AddWithValue("e", emailNormalized);
        return await ReadSingleAsync(cmd, cancellationToken);
    }

    public async Task<int> CountIssuedSinceAsync(Guid organizationId, Guid userId, DateTimeOffset since, CancellationToken cancellationToken)
    {
        await using var scope = await PostgresLoginStore.Scope.OpenAsync(dataSource, organizationId, readOnly: true, cancellationToken);
        await using var count = scope.Command("SELECT count(*) FROM users.password_reset_tokens WHERE user_id = @u AND created_at >= @since");
        count.Parameters.AddWithValue("u", userId);
        count.Parameters.AddWithValue("since", since);
        return Convert.ToInt32(await count.ExecuteScalarAsync(cancellationToken), System.Globalization.CultureInfo.InvariantCulture);
    }

    public async Task<Guid> StoreTokenAsync(Guid organizationId, Guid userId, byte[] tokenHash, DateTimeOffset now, DateTimeOffset expiresAt, CancellationToken cancellationToken)
    {
        await using var scope = await PostgresLoginStore.Scope.OpenAsync(dataSource, organizationId, readOnly: false, cancellationToken);
        await using (var end = scope.Command("UPDATE users.password_reset_tokens SET used_at = @now WHERE user_id = @u AND used_at IS NULL"))
        {
            end.Parameters.AddWithValue("now", now);
            end.Parameters.AddWithValue("u", userId);
            await end.ExecuteNonQueryAsync(cancellationToken);
        }

        var id = Guid.CreateVersion7();
        await using (var insert = scope.Command("INSERT INTO users.password_reset_tokens (id, organization_id, user_id, token_hash, created_at, expires_at) VALUES (@id, @o, @u, @h, @now, @exp)"))
        {
            insert.Parameters.AddWithValue("id", id);
            insert.Parameters.AddWithValue("o", organizationId);
            insert.Parameters.AddWithValue("u", userId);
            insert.Parameters.AddWithValue("h", tokenHash);
            insert.Parameters.AddWithValue("now", now);
            insert.Parameters.AddWithValue("exp", expiresAt);
            await insert.ExecuteNonQueryAsync(cancellationToken);
        }

        await scope.CommitAsync(cancellationToken);
        return id;
    }

    public async Task<ResetTarget?> PeekAsync(Guid organizationId, byte[] tokenHash, DateTimeOffset now, CancellationToken cancellationToken)
    {
        await using var scope = await PostgresLoginStore.Scope.OpenAsync(dataSource, organizationId, readOnly: true, cancellationToken);
        await using var cmd = scope.Command($"SELECT {TargetColumns} FROM users.password_reset_tokens t JOIN users.users u ON u.id = t.user_id JOIN users.user_emails e ON e.user_id = u.id AND e.verified_at IS NOT NULL WHERE t.token_hash = @h AND t.used_at IS NULL AND t.expires_at > @now AND u.status = 'Active' ORDER BY e.is_primary DESC LIMIT 1");
        cmd.Parameters.AddWithValue("h", tokenHash);
        cmd.Parameters.AddWithValue("now", now);
        return await ReadSingleAsync(cmd, cancellationToken);
    }

    public async Task<IReadOnlyList<string>> RecentPasswordHashesAsync(Guid organizationId, Guid userId, int count, CancellationToken cancellationToken)
    {
        await using var scope = await PostgresLoginStore.Scope.OpenAsync(dataSource, organizationId, readOnly: true, cancellationToken);
        // The current one first; of the earlier ones, those replaced latest.
        await using var cmd = scope.Command("""
            SELECT hash FROM users.password_credentials WHERE user_id = @u
            UNION ALL
            (SELECT hash FROM users.password_history WHERE user_id = @u ORDER BY replaced_at DESC, id DESC LIMIT @earlier)
            """);
        cmd.Parameters.AddWithValue("u", userId);
        cmd.Parameters.AddWithValue("earlier", Math.Max(0, count - 1));
        await using var reader = await cmd.ExecuteReaderAsync(cancellationToken);
        var hashes = new List<string>();
        while (await reader.ReadAsync(cancellationToken))
        {
            hashes.Add(reader.GetString(0));
        }

        return hashes;
    }

    public async Task<bool> CompleteAsync(Guid organizationId, byte[] tokenHash, string newPasswordHash, string algorithm, int historyCount, DateTimeOffset now, string correlationId, CancellationToken cancellationToken)
    {
        await using var scope = await PostgresLoginStore.Scope.OpenAsync(dataSource, organizationId, readOnly: false, cancellationToken);
        Guid userId;
        await using (var use = scope.Command("UPDATE users.password_reset_tokens t SET used_at = @now FROM users.users u WHERE t.token_hash = @h AND t.used_at IS NULL AND t.expires_at > @now AND u.id = t.user_id AND u.status = 'Active' RETURNING t.user_id"))
        {
            use.Parameters.AddWithValue("h", tokenHash);
            use.Parameters.AddWithValue("now", now);
            if (await use.ExecuteScalarAsync(cancellationToken) is not Guid found)
            {
                return false;
            }

            userId = found;
        }

        // The password being replaced joins the history; what the rule no longer needs is deleted. FOR UPDATE: it must be the one the statement below replaces.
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

        await using (var set = scope.Command("INSERT INTO users.password_credentials (user_id, organization_id, hash, algorithm, needs_rehash, changed_at, failed_attempts) VALUES (@u, @o, @hash, @alg, false, @now, 0) ON CONFLICT (user_id) DO UPDATE SET hash = @hash, algorithm = @alg, needs_rehash = false, changed_at = @now, failed_attempts = 0, last_failed_at = NULL"))
        {
            set.Parameters.AddWithValue("u", userId);
            set.Parameters.AddWithValue("o", organizationId);
            set.Parameters.AddWithValue("hash", newPasswordHash);
            set.Parameters.AddWithValue("alg", algorithm);
            set.Parameters.AddWithValue("now", now);
            await set.ExecuteNonQueryAsync(cancellationToken);
        }

        // The reset proves control of the verified mailbox, so it ends a current password lockout (AS-USR-20). A second factor and its own lockout are untouched.
        await using (var unlock = scope.Command("UPDATE users.users SET locked_until = NULL, updated_at = @now, row_version = row_version + 1 WHERE id = @u AND locked_until IS NOT NULL"))
        {
            unlock.Parameters.AddWithValue("now", now);
            unlock.Parameters.AddWithValue("u", userId);
            await unlock.ExecuteNonQueryAsync(cancellationToken);
        }

        // Whoever held the old password may have made a browser known with it: after a reset every browser is a stranger again (AS-USR-26).
        await using (var forget = scope.Command("DELETE FROM users.known_browsers WHERE user_id = @u"))
        {
            forget.Parameters.AddWithValue("u", userId);
            await forget.ExecuteNonQueryAsync(cancellationToken);
        }

        await using (var others = scope.Command("UPDATE users.password_reset_tokens SET used_at = @now WHERE user_id = @u AND used_at IS NULL"))
        {
            others.Parameters.AddWithValue("now", now);
            others.Parameters.AddWithValue("u", userId);
            await others.ExecuteNonQueryAsync(cancellationToken);
        }

        // Audit in the same transaction (Constitution V): action, actor and ids only. The user acts on their own account.
        await AuditOutbox.InsertAsync(scope.Connection, scope.Transaction, AuditOutbox.Recorded, organizationId,
            System.Text.Json.JsonSerializer.Serialize(new { action = "user.password.reset", actor = new { Type = "user", Id = userId }, target = new { Type = "user", Id = userId } }), correlationId, now, cancellationToken);

        await scope.CommitAsync(cancellationToken);
        return true;
    }

    private static async Task<ResetTarget?> ReadSingleAsync(NpgsqlCommand cmd, CancellationToken cancellationToken)
    {
        await using var r = await cmd.ExecuteReaderAsync(cancellationToken);
        if (!await r.ReadAsync(cancellationToken))
        {
            return null;
        }

        var target = new ResetTarget(r.GetGuid(0), r.GetString(1), r.GetString(2), r.IsDBNull(3) ? null : r.GetString(3));
        // Two users sharing one verified address cannot both own it (unique index), but never act on an ambiguous answer.
        return await r.ReadAsync(cancellationToken) ? null : target;
    }
}
