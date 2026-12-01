using System.Text.Json;
using Npgsql;
using NpgsqlTypes;
using Synvro.BuildingBlocks.Application.Events;
using Synvro.BuildingBlocks.Infrastructure.Persistence;
using Synvro.Modules.UsersCredentials.Application;
using Synvro.Modules.UsersCredentials.Contracts;

namespace Synvro.Modules.UsersCredentials.Infrastructure;

/// <summary>The change a sign-in is held back for (FR-USR-003). Runs as <c>synvro_app</c> with <c>app.organization_id</c> set per transaction (RLS), so another organization's host finds nothing.</summary>
public sealed class PostgresForcedPasswordChangeStore(NpgsqlDataSource dataSource) : IForcedPasswordChangeStore
{
    /// <summary>What makes a stored step usable. A status change raises <c>row_version</c>, so a user suspended and made active again does not get the step back.</summary>
    private const string Usable =
        """
        FROM users.password_change_challenges s
        JOIN users.users u ON u.id = s.user_id
        JOIN users.password_credentials c ON c.user_id = s.user_id
        WHERE s.token_hash = @token AND s.expires_at > @now AND u.status = 'Active' AND u.row_version = s.user_version AND c.changed_at = s.password_changed_at
        """;

    public async Task<bool> OpenIfRequiredAsync(Guid organizationId, Guid userId, byte[] tokenHash, IReadOnlyList<string> amr, DateTimeOffset? setBefore, DateTimeOffset now, DateTimeOffset expiresAt, CancellationToken cancellationToken)
    {
        await using var scope = await PostgresLoginStore.Scope.OpenAsync(dataSource, organizationId, readOnly: false, cancellationToken);
        await using (var marked = scope.Command("SELECT 1 FROM users.password_credentials WHERE user_id = @u AND (must_change OR changed_at < @before)"))
        {
            marked.Parameters.AddWithValue("u", userId);
            // Without an expiry @before is null, which nothing is earlier than.
            marked.Parameters.Add(new NpgsqlParameter("before", NpgsqlDbType.TimestampTz) { Value = (object?)setBefore ?? DBNull.Value });
            if (await marked.ExecuteScalarAsync(cancellationToken) is null)
            {
                return false;
            }
        }

        // One step a user: an earlier one, left unfinished, ends.
        await using (var earlier = scope.Command("DELETE FROM users.password_change_challenges WHERE user_id = @u"))
        {
            earlier.Parameters.AddWithValue("u", userId);
            await earlier.ExecuteNonQueryAsync(cancellationToken);
        }

        // The status is not asked here: a mark or an expiry holds the sign-in back whatever it is, and the step is only usable while the user is Active.
        await using (var open = scope.Command(
            """
            INSERT INTO users.password_change_challenges (token_hash, organization_id, user_id, amr, password_changed_at, user_version, created_at, expires_at)
            SELECT @token, c.organization_id, c.user_id, @amr, c.changed_at, u.row_version, @now, @expires
            FROM users.password_credentials c JOIN users.users u ON u.id = c.user_id WHERE c.user_id = @u
            """))
        {
            open.Parameters.AddWithValue("token", tokenHash);
            open.Parameters.Add(new NpgsqlParameter("amr", NpgsqlDbType.Array | NpgsqlDbType.Text) { Value = amr.ToArray() });
            open.Parameters.AddWithValue("now", now);
            open.Parameters.AddWithValue("expires", expiresAt);
            open.Parameters.AddWithValue("u", userId);
            await open.ExecuteNonQueryAsync(cancellationToken);
        }

        await scope.CommitAsync(cancellationToken);
        return true;
    }

    public async Task<OpenForcedChange?> FindAsync(Guid organizationId, byte[] tokenHash, DateTimeOffset now, CancellationToken cancellationToken)
    {
        await using var scope = await PostgresLoginStore.Scope.OpenAsync(dataSource, organizationId, readOnly: true, cancellationToken);
        await using var cmd = scope.Command("SELECT s.user_id, s.amr, c.hash, COALESCE((SELECT e.email_normalized FROM users.user_emails e WHERE e.user_id = u.id AND e.is_primary), u.username) " + Usable);
        cmd.Parameters.AddWithValue("token", tokenHash);
        cmd.Parameters.AddWithValue("now", now);
        await using var r = await cmd.ExecuteReaderAsync(cancellationToken);
        return await r.ReadAsync(cancellationToken) ? new OpenForcedChange(r.GetGuid(0), r.GetFieldValue<string[]>(1), r.GetString(2), r.GetString(3)) : null;
    }

    public async Task<bool> CompleteAsync(Guid organizationId, byte[] tokenHash, string newPasswordHash, string algorithm, int historyCount, DateTimeOffset now, string correlationId, CancellationToken cancellationToken)
    {
        await using var scope = await PostgresLoginStore.Scope.OpenAsync(dataSource, organizationId, readOnly: false, cancellationToken);
        Guid userId;
        // The lock on all three rows makes a second use, a reset or a status change wait, and then find nothing.
        await using (var still = scope.Command("SELECT s.user_id " + Usable + " FOR UPDATE OF s, u, c"))
        {
            still.Parameters.AddWithValue("token", tokenHash);
            still.Parameters.AddWithValue("now", now);
            if (await still.ExecuteScalarAsync(cancellationToken) is not Guid found)
            {
                return false;
            }

            userId = found;
        }

        await using (var spend = scope.Command("DELETE FROM users.password_change_challenges WHERE user_id = @u"))
        {
            spend.Parameters.AddWithValue("u", userId);
            await spend.ExecuteNonQueryAsync(cancellationToken);
        }

        await PasswordReplacement.SetAsync(scope, organizationId, userId, newPasswordHash, algorithm, historyCount, now, cancellationToken);
        await PasswordReplacement.ForgetAsync(scope, userId, now, cancellationToken);
        await AuditOutbox.InsertAsync(scope.Connection, scope.Transaction, AuditOutbox.Recorded, organizationId,
            JsonSerializer.Serialize(new { action = "user.password.change", actor = new { Type = "user", Id = userId }, target = new { Type = "user", Id = userId } }), correlationId, now, cancellationToken);
        await StoreEvents.AppendAsync(
            scope.Connection, scope.Transaction, UserEventTypes.PasswordChanged, organizationId, new EventActor("user", userId), new UserPasswordChanged(userId, AtSignIn: true), correlationId, now, cancellationToken);
        await scope.CommitAsync(cancellationToken);
        return true;
    }
}
