using Npgsql;
using Synvro.BuildingBlocks.Infrastructure.Persistence;
using Synvro.Modules.UsersCredentials.Application;

namespace Synvro.Modules.UsersCredentials.Infrastructure;

/// <summary>Writes users inside the command's unit of work. Organization commands run as <c>synvro_app</c> under RLS; the platform path enters PlatformScope first (SELECT and INSERT only).</summary>
public sealed class PostgresUserStore(IDbSession session, PlatformScope platformScope) : IUserStore
{
    public Task<bool> AddAsync(NewUser user, CancellationToken cancellationToken) => InsertAsync(user, cancellationToken);

    public async Task<bool> AddInPlatformScopeAsync(NewUser user, CancellationToken cancellationToken)
    {
        await platformScope.EnterAsync("users.platform_user.create", cancellationToken);
        return await InsertAsync(user, cancellationToken);
    }

    public async Task<Domain.User?> FindAsync(Guid userId, CancellationToken cancellationToken)
    {
        await using var cmd = Command("SELECT organization_id, username, display_name, status FROM users.users WHERE id = @id");
        cmd.Parameters.AddWithValue("id", userId);
        await using var r = await cmd.ExecuteReaderAsync(cancellationToken);
        return await r.ReadAsync(cancellationToken) && Enum.TryParse<Domain.UserStatus>(r.GetString(3), out var status)
            ? new Domain.User(userId, r.GetGuid(0), r.GetString(1), r.IsDBNull(2) ? null : r.GetString(2), status)
            : null;
    }

    public async Task<bool> IsAwaitingApprovalAsync(Guid userId, CancellationToken cancellationToken)
    {
        await using var cmd = Command("SELECT 1 FROM users.users u WHERE u.id = @id AND " + PostgresUserReader.AwaitingApproval);
        cmd.Parameters.AddWithValue("id", userId);
        return await cmd.ExecuteScalarAsync(cancellationToken) is not null;
    }

    public async Task<bool> UnlockAsync(Guid userId, string reason, CancellationToken cancellationToken)
    {
        int browsers;
        await using (var cmd = Command("UPDATE users.known_browsers SET failed_attempts = 0, locked_until = NULL WHERE user_id = @id AND locked_until > now()"))
        {
            cmd.Parameters.AddWithValue("id", userId);
            browsers = await cmd.ExecuteNonQueryAsync(cancellationToken);
        }

        await using (var cmd = Command("UPDATE users.users SET locked_until = NULL, status_reason = @reason, updated_at = now(), row_version = row_version + 1 WHERE id = @id AND locked_until > now()"))
        {
            cmd.Parameters.AddWithValue("id", userId);
            cmd.Parameters.AddWithValue("reason", reason);
            if (await cmd.ExecuteNonQueryAsync(cancellationToken) == 0)
            {
                // Only browsers were locked, if anything: the account's own count is left as it is.
                return browsers > 0;
            }
        }

        await using var reset = Command("UPDATE users.password_credentials SET failed_attempts = 0 WHERE user_id = @id");
        reset.Parameters.AddWithValue("id", userId);
        await reset.ExecuteNonQueryAsync(cancellationToken);
        return true;
    }

    public async Task SetStatusAsync(Guid userId, Domain.UserStatus status, string reason, CancellationToken cancellationToken)
    {
        await using var cmd = Command("UPDATE users.users SET status = @status, status_reason = @reason, updated_at = now(), row_version = row_version + 1 WHERE id = @id");
        cmd.Parameters.AddWithValue("reason", reason);
        cmd.Parameters.AddWithValue("status", status.ToString());
        cmd.Parameters.AddWithValue("id", userId);
        await cmd.ExecuteNonQueryAsync(cancellationToken);
    }

    public async Task<bool> HasPasswordAsync(Guid userId, CancellationToken cancellationToken)
    {
        await using var cmd = Command("SELECT 1 FROM users.password_credentials WHERE user_id = @id");
        cmd.Parameters.AddWithValue("id", userId);
        return await cmd.ExecuteScalarAsync(cancellationToken) is not null;
    }

    public async Task<bool> RequirePasswordChangeAsync(Guid userId, CancellationToken cancellationToken)
    {
        await using var cmd = Command("UPDATE users.password_credentials SET must_change = true WHERE user_id = @id");
        cmd.Parameters.AddWithValue("id", userId);
        return await cmd.ExecuteNonQueryAsync(cancellationToken) == 1;
    }

    private async Task<bool> InsertAsync(NewUser user, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(user);
        await using (var cmd = Command("INSERT INTO users.users (id, organization_id, username, status, display_name, locale, attributes_jsonb) VALUES (@id, @org, @username, @status, @name, @locale, @attributes::jsonb) ON CONFLICT DO NOTHING"))
        {
            cmd.Parameters.AddWithValue("id", user.User.Id);
            cmd.Parameters.AddWithValue("org", user.User.OrganizationId);
            cmd.Parameters.AddWithValue("username", user.User.Username);
            cmd.Parameters.AddWithValue("status", user.User.Status.ToString());
            cmd.Parameters.Add(new NpgsqlParameter("name", NpgsqlTypes.NpgsqlDbType.Text) { Value = (object?)user.User.DisplayName ?? DBNull.Value });
            cmd.Parameters.Add(new NpgsqlParameter("locale", NpgsqlTypes.NpgsqlDbType.Text) { Value = (object?)user.Locale ?? DBNull.Value });
            cmd.Parameters.AddWithValue("attributes", user.AttributesJson);
            if (await cmd.ExecuteNonQueryAsync(cancellationToken) == 0)
            {
                return false;
            }
        }

        if (user.Email is not null && !await InsertEmailAsync(user, cancellationToken))
        {
            return false;
        }

        if (user.PasswordHash is not null)
        {
            await using var cmd = Command("INSERT INTO users.password_credentials (user_id, organization_id, hash, algorithm, must_change) VALUES (@user, @org, @hash, @algorithm, @must)");
            cmd.Parameters.AddWithValue("must", user.MustChangePassword);
            cmd.Parameters.AddWithValue("user", user.User.Id);
            cmd.Parameters.AddWithValue("org", user.User.OrganizationId);
            cmd.Parameters.AddWithValue("hash", user.PasswordHash);
            cmd.Parameters.AddWithValue("algorithm", user.PasswordAlgorithm ?? "unknown");
            await cmd.ExecuteNonQueryAsync(cancellationToken);
        }

        return true;
    }

    public async Task<bool> UpdateProfileAsync(Guid userId, int expectedVersion, string? displayName, string? locale, string? timezone, string attributesJson, CancellationToken cancellationToken)
    {
        await using var cmd = Command(
            "UPDATE users.users SET display_name = @name, locale = @locale, timezone = @tz, attributes_jsonb = @attributes::jsonb, updated_at = now(), row_version = row_version + 1 WHERE id = @id AND row_version = @version");
        cmd.Parameters.AddWithValue("id", userId);
        cmd.Parameters.AddWithValue("version", expectedVersion);
        cmd.Parameters.Add(new NpgsqlParameter("name", NpgsqlTypes.NpgsqlDbType.Text) { Value = (object?)displayName ?? DBNull.Value });
        cmd.Parameters.Add(new NpgsqlParameter("locale", NpgsqlTypes.NpgsqlDbType.Text) { Value = (object?)locale ?? DBNull.Value });
        cmd.Parameters.Add(new NpgsqlParameter("tz", NpgsqlTypes.NpgsqlDbType.Text) { Value = (object?)timezone ?? DBNull.Value });
        cmd.Parameters.AddWithValue("attributes", attributesJson);
        return await cmd.ExecuteNonQueryAsync(cancellationToken) == 1;
    }

    private async Task<bool> InsertEmailAsync(NewUser user, CancellationToken cancellationToken)
    {
        await using var cmd = Command(
            "INSERT INTO users.user_emails (id, organization_id, user_id, email, email_normalized, is_primary, verified_at) VALUES (@id, @org, @user, @email, @norm, true, CASE WHEN @verified THEN now() END) ON CONFLICT DO NOTHING");
        cmd.Parameters.AddWithValue("id", Guid.CreateVersion7());
        cmd.Parameters.AddWithValue("org", user.User.OrganizationId);
        cmd.Parameters.AddWithValue("user", user.User.Id);
        cmd.Parameters.AddWithValue("email", user.Email!);
        cmd.Parameters.AddWithValue("norm", user.EmailNormalized!);
        cmd.Parameters.AddWithValue("verified", user.EmailVerified);
        return await cmd.ExecuteNonQueryAsync(cancellationToken) > 0;
    }

    private NpgsqlCommand Command(string sql) => new(sql, session.Connection, session.Transaction);
}
