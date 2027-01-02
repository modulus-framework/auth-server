using Synvro.BuildingBlocks.Application.Events;
using Synvro.BuildingBlocks.Infrastructure.Persistence;
using Npgsql;
using Synvro.Modules.UsersCredentials.Application;
using Synvro.Modules.UsersCredentials.Contracts;
using Synvro.Modules.UsersCredentials.Domain;

namespace Synvro.Modules.UsersCredentials.Infrastructure;

/// <summary>Self-registration persistence. It runs before any unit of work, as <c>synvro_app</c> with <c>app.organization_id</c> set, so row-level security limits every row to the organization.</summary>
public sealed class PostgresRegistrationStore(NpgsqlDataSource dataSource) : IRegistrationStore
{
    // A token that can be used: unused, unexpired, its user still waiting and still holding the address the link was sent to.
    private const string Usable = """
        FROM users.registration_tokens t
        JOIN users.users u ON u.id = t.user_id AND u.status = 'Pending'
        JOIN users.user_emails e ON e.user_id = u.id AND e.is_primary AND e.email_normalized = t.email_normalized
        WHERE t.token_hash = @h AND t.used_at IS NULL AND t.expires_at > @now
        """;

    public async Task<Guid?> PrepareAsync(Guid organizationId, EmailAddress email, string? displayName, byte[] tokenHash, DateTimeOffset now, DateTimeOffset expiresAt, DateTimeOffset since, int maxSince, string correlationId, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(email);
        await using var scope = await PostgresLoginStore.Scope.OpenAsync(dataSource, organizationId, readOnly: false, cancellationToken);

        // One request at a time per address, so two submissions cannot both create the user or pass the limit.
        await using (var serialise = scope.Command("SELECT pg_advisory_xact_lock(hashtextextended(@k, 0))"))
        {
            serialise.Parameters.AddWithValue("k", $"registration:{organizationId:N}:{email.Normalized}");
            await serialise.ExecuteNonQueryAsync(cancellationToken);
        }

        // Everyone who holds the address, by username or email; whether each is an unfinished self-registration of exactly this address.
        var holders = new List<(Guid Id, bool Own)>();
        await using (var find = scope.Command(
            """
            SELECT u.id, u.status = 'Pending' AND lower(u.username) = @m
                     AND EXISTS (SELECT 1 FROM users.registration_tokens t WHERE t.user_id = u.id AND t.email_normalized = @m)
                     AND NOT EXISTS (SELECT 1 FROM users.user_emails v WHERE v.user_id = u.id AND v.verified_at IS NOT NULL)
            FROM users.users u
            WHERE lower(u.username) = @m OR EXISTS (SELECT 1 FROM users.user_emails e WHERE e.user_id = u.id AND e.email_normalized = @m)
            """))
        {
            find.Parameters.AddWithValue("m", email.Normalized);
            await using var reader = await find.ExecuteReaderAsync(cancellationToken);
            while (await reader.ReadAsync(cancellationToken))
            {
                holders.Add((reader.GetGuid(0), reader.GetBoolean(1)));
            }
        }

        Guid userId;
        if (holders.Count == 0)
        {
            userId = Guid.CreateVersion7();
            await using var user = scope.Command("INSERT INTO users.users (id, organization_id, username, status, display_name, created_at, updated_at) VALUES (@id, @o, @m, 'Pending', @n, @now, @now)");
            user.Parameters.AddWithValue("id", userId);
            user.Parameters.AddWithValue("o", organizationId);
            user.Parameters.AddWithValue("m", email.Normalized);
            user.Parameters.Add(new NpgsqlParameter("n", NpgsqlTypes.NpgsqlDbType.Text) { Value = (object?)displayName ?? DBNull.Value });
            user.Parameters.AddWithValue("now", now);
            await user.ExecuteNonQueryAsync(cancellationToken);
            await using var address = scope.Command("INSERT INTO users.user_emails (id, organization_id, user_id, email, email_normalized, is_primary) VALUES (@id, @o, @u, @e, @m, true)");
            address.Parameters.AddWithValue("id", Guid.CreateVersion7());
            address.Parameters.AddWithValue("o", organizationId);
            address.Parameters.AddWithValue("u", userId);
            address.Parameters.AddWithValue("e", email.Value);
            address.Parameters.AddWithValue("m", email.Normalized);
            await address.ExecuteNonQueryAsync(cancellationToken);
        }
        else if (holders is [{ Own: true } own])
        {
            userId = own.Id;
            await using var count = scope.Command("SELECT count(*) FROM users.registration_tokens WHERE user_id = @u AND created_at > @since");
            count.Parameters.AddWithValue("u", userId);
            count.Parameters.AddWithValue("since", since);
            if ((long)(await count.ExecuteScalarAsync(cancellationToken))! >= maxSince)
            {
                return null;
            }

            await using var rename = scope.Command("UPDATE users.users SET display_name = @n, updated_at = @now, row_version = row_version + 1 WHERE id = @u");
            rename.Parameters.Add(new NpgsqlParameter("n", NpgsqlTypes.NpgsqlDbType.Text) { Value = (object?)displayName ?? DBNull.Value });
            rename.Parameters.AddWithValue("now", now);
            rename.Parameters.AddWithValue("u", userId);
            await rename.ExecuteNonQueryAsync(cancellationToken);
        }
        else
        {
            return null;
        }

        var tokenId = Guid.CreateVersion7();
        await EndLinksAsync(scope, userId, now, cancellationToken);
        await using (var insert = scope.Command("INSERT INTO users.registration_tokens (id, organization_id, user_id, email_normalized, token_hash, created_at, expires_at) VALUES (@id, @o, @u, @m, @h, @now, @exp)"))
        {
            insert.Parameters.AddWithValue("id", tokenId);
            insert.Parameters.AddWithValue("o", organizationId);
            insert.Parameters.AddWithValue("u", userId);
            insert.Parameters.AddWithValue("m", email.Normalized);
            insert.Parameters.AddWithValue("h", tokenHash);
            insert.Parameters.AddWithValue("now", now);
            insert.Parameters.AddWithValue("exp", expiresAt);
            await insert.ExecuteNonQueryAsync(cancellationToken);
        }

        await AuditAsync(scope, organizationId, "user.register", userId, now, correlationId, cancellationToken);
        await scope.CommitAsync(cancellationToken);
        return tokenId;
    }

    public async Task<string?> PeekAsync(Guid organizationId, byte[] tokenHash, DateTimeOffset now, CancellationToken cancellationToken)
    {
        await using var scope = await PostgresLoginStore.Scope.OpenAsync(dataSource, organizationId, readOnly: true, cancellationToken);
        await using var cmd = scope.Command("SELECT t.email_normalized " + Usable);
        cmd.Parameters.AddWithValue("h", tokenHash);
        cmd.Parameters.AddWithValue("now", now);
        return await cmd.ExecuteScalarAsync(cancellationToken) as string;
    }

    public async Task<bool> CompleteAsync(Guid organizationId, byte[] tokenHash, string passwordHash, string algorithm, bool awaitApproval, DateTimeOffset now, string correlationId, CancellationToken cancellationToken)
    {
        await using var scope = await PostgresLoginStore.Scope.OpenAsync(dataSource, organizationId, readOnly: false, cancellationToken);
        Guid userId;
        // Using the token is one atomic update, so two requests with one link cannot both win.
        await using (var use = scope.Command("UPDATE users.registration_tokens SET used_at = @now WHERE used_at IS NULL AND id = (SELECT t.id " + Usable + ") RETURNING user_id"))
        {
            use.Parameters.AddWithValue("h", tokenHash);
            use.Parameters.AddWithValue("now", now);
            if (await use.ExecuteScalarAsync(cancellationToken) is not Guid found)
            {
                return false;
            }

            userId = found;
        }

        try
        {
            // The unique index on verified addresses refuses an address that another user verified meanwhile: then nothing of this transaction happens.
            await using var verify = scope.Command("UPDATE users.user_emails SET verified_at = @now WHERE user_id = @u AND is_primary");
            verify.Parameters.AddWithValue("now", now);
            verify.Parameters.AddWithValue("u", userId);
            await verify.ExecuteNonQueryAsync(cancellationToken);
        }
        catch (PostgresException ex) when (ex.SqlState == PostgresErrorCodes.UniqueViolation)
        {
            return false;
        }

        await using (var activate = scope.Command("UPDATE users.users SET status = CASE WHEN @wait THEN status ELSE 'Active' END, updated_at = @now, row_version = row_version + 1 WHERE id = @u AND status = 'Pending'"))
        {
            activate.Parameters.AddWithValue("wait", awaitApproval);
            activate.Parameters.AddWithValue("now", now);
            activate.Parameters.AddWithValue("u", userId);
            if (await activate.ExecuteNonQueryAsync(cancellationToken) != 1)
            {
                return false;
            }
        }

        await using (var password = scope.Command("INSERT INTO users.password_credentials (user_id, organization_id, hash, algorithm, changed_at) VALUES (@u, @o, @hash, @alg, @now) ON CONFLICT (user_id) DO UPDATE SET hash = @hash, algorithm = @alg, needs_rehash = false, must_change = false, changed_at = @now, failed_attempts = 0, last_failed_at = NULL"))
        {
            password.Parameters.AddWithValue("u", userId);
            password.Parameters.AddWithValue("o", organizationId);
            password.Parameters.AddWithValue("hash", passwordHash);
            password.Parameters.AddWithValue("alg", algorithm);
            password.Parameters.AddWithValue("now", now);
            await password.ExecuteNonQueryAsync(cancellationToken);
        }

        await EndLinksAsync(scope, userId, now, cancellationToken);
        await AuditAsync(scope, organizationId, "user.register.verify", userId, now, correlationId, cancellationToken);
        if (awaitApproval)
        {
            await StoreEvents.AppendAsync(
                scope.Connection, scope.Transaction, UserEventTypes.RegistrationWaiting, organizationId, new EventActor("user", userId), new UserRegistrationStep(userId), correlationId, now, cancellationToken);
        }

        await scope.CommitAsync(cancellationToken);
        return true;
    }

    private static async Task EndLinksAsync(PostgresLoginStore.Scope scope, Guid userId, DateTimeOffset now, CancellationToken cancellationToken)
    {
        await using var end = scope.Command("UPDATE users.registration_tokens SET used_at = @now WHERE user_id = @u AND used_at IS NULL");
        end.Parameters.AddWithValue("now", now);
        end.Parameters.AddWithValue("u", userId);
        await end.ExecuteNonQueryAsync(cancellationToken);
    }

    // Constitution V: the audit event commits with the change. Action, actor and ids only: no address, token or password. The actor is the person registering.
    private static async Task AuditAsync(PostgresLoginStore.Scope scope, Guid organizationId, string action, Guid userId, DateTimeOffset now, string correlationId, CancellationToken cancellationToken)
    {
        await AuditOutbox.InsertAsync(scope.Connection, scope.Transaction, AuditOutbox.Recorded, organizationId,
            System.Text.Json.JsonSerializer.Serialize(new { action, actor = new { Type = "user", Id = userId }, target = new { Type = "user", Id = userId } }), correlationId, now, cancellationToken);
    }
}
