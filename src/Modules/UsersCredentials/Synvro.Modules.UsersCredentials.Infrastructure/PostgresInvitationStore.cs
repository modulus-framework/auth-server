using Synvro.BuildingBlocks.Infrastructure.Persistence;
using Npgsql;
using Synvro.Modules.Authorization.Contracts;
using Synvro.Modules.OrganizationTenancy.Contracts;
using Synvro.Modules.PlatformBootstrap.Contracts;
using Synvro.Modules.UsersCredentials.Application;
using Synvro.Modules.UsersCredentials.Contracts;
using Synvro.Modules.UsersCredentials.Domain;

namespace Synvro.Modules.UsersCredentials.Infrastructure;

/// <summary>
/// Invitation tokens and redemption. Runs as <c>synvro_app</c> with <c>app.organization_id</c> set per transaction (RLS). The owner ports (modules 001 and 013) are needed to redeem an owner
/// a recovery's or a platform administrator's (module 002); without them such a link is refused (fail closed).
/// </summary>
public sealed class PostgresInvitationStore(
    NpgsqlDataSource dataSource, IOrganizationOwnerInvitations? owners = null, IInvitedOwnerRolePort? ownerRole = null, IOrganizationOwnerRecoveryInvitations? recoveries = null,
    IPlatformAdminInvitations? platformAdmins = null) : IInvitationStore
{
    private const string Open = "t.used_at IS NULL AND t.revoked_at IS NULL AND t.expires_at > @now";

    public async Task<bool> UserExistsAsync(Guid organizationId, Guid userId, CancellationToken cancellationToken)
    {
        await using var scope = await PostgresLoginStore.Scope.OpenAsync(dataSource, organizationId, readOnly: true, cancellationToken);
        await using var cmd = scope.Command("SELECT 1 FROM users.users WHERE id = @u");
        cmd.Parameters.AddWithValue("u", userId);
        return await cmd.ExecuteScalarAsync(cancellationToken) is not null;
    }

    public async Task<InvitationTarget?> FindPendingUserAsync(Guid organizationId, Guid userId, CancellationToken cancellationToken)
    {
        await using var scope = await PostgresLoginStore.Scope.OpenAsync(dataSource, organizationId, readOnly: true, cancellationToken);
        await using var cmd = scope.Command("SELECT u.id, e.email, e.email_normalized, u.locale FROM users.users u JOIN users.user_emails e ON e.user_id = u.id WHERE u.id = @u AND u.status = 'Pending' AND NOT EXISTS (SELECT 1 FROM users.user_emails v WHERE v.user_id = u.id AND v.verified_at IS NOT NULL) ORDER BY e.is_primary DESC, e.email_normalized LIMIT 1");
        cmd.Parameters.AddWithValue("u", userId);
        return await ReadAsync(cmd, cancellationToken);
    }

    public async Task<Guid> StoreAsync(Guid organizationId, InvitationTarget target, byte[] tokenHash, DateTimeOffset now, DateTimeOffset expiresAt, string actorType, Guid actorId, string correlationId, CancellationToken cancellationToken)
    {
        await using var scope = await PostgresLoginStore.Scope.OpenAsync(dataSource, organizationId, readOnly: false, cancellationToken);
        // A recovery's link replaces only earlier links of that recovery, and no other invitation replaces it: the organization's administrators do not decide about a recovery.
        await using (var end = scope.Command(target.OwnerRecoveryId is null
            ? "UPDATE users.invitation_tokens SET revoked_at = @now WHERE user_id = @id AND owner_recovery_id IS NULL AND used_at IS NULL AND revoked_at IS NULL"
            : "UPDATE users.invitation_tokens SET revoked_at = @now WHERE owner_recovery_id = @id AND used_at IS NULL AND revoked_at IS NULL"))
        {
            end.Parameters.AddWithValue("now", now);
            end.Parameters.AddWithValue("id", target.OwnerRecoveryId ?? target.UserId);
            await end.ExecuteNonQueryAsync(cancellationToken);
        }

        if (target.OwnerRequestId is not null)
        {
            // One open owner link per organization: a replaced address's link ends too.
            await using var earlier = scope.Command("UPDATE users.invitation_tokens SET revoked_at = @now WHERE owner_request_id IS NOT NULL AND used_at IS NULL AND revoked_at IS NULL");
            earlier.Parameters.AddWithValue("now", now);
            await earlier.ExecuteNonQueryAsync(cancellationToken);
        }

        var id = Guid.CreateVersion7();
        await using (var insert = scope.Command("INSERT INTO users.invitation_tokens (id, organization_id, user_id, email_normalized, token_hash, created_at, expires_at, owner_request_id, owner_recovery_id, platform_admin_request_id) VALUES (@id, @o, @u, @e, @h, @now, @exp, @owner, @recovery, @admin)"))
        {
            insert.Parameters.Add(new NpgsqlParameter("owner", NpgsqlTypes.NpgsqlDbType.Uuid) { Value = (object?)target.OwnerRequestId ?? DBNull.Value });
            insert.Parameters.Add(new NpgsqlParameter("admin", NpgsqlTypes.NpgsqlDbType.Uuid) { Value = (object?)target.PlatformAdminRequestId ?? DBNull.Value });
            insert.Parameters.Add(new NpgsqlParameter("recovery", NpgsqlTypes.NpgsqlDbType.Uuid) { Value = (object?)target.OwnerRecoveryId ?? DBNull.Value });
            insert.Parameters.AddWithValue("id", id);
            insert.Parameters.AddWithValue("o", organizationId);
            insert.Parameters.AddWithValue("u", target.UserId);
            insert.Parameters.AddWithValue("e", target.EmailNormalized);
            insert.Parameters.AddWithValue("h", tokenHash);
            insert.Parameters.AddWithValue("now", now);
            insert.Parameters.AddWithValue("exp", expiresAt);
            await insert.ExecuteNonQueryAsync(cancellationToken);
        }

        await AuditAsync(scope, organizationId, "user.invitation.send", actorType, actorId, target.UserId, correlationId, now, cancellationToken);
        await scope.CommitAsync(cancellationToken);
        return id;
    }

    public async Task<InvitationTarget?> EnsureOwnerInviteeAsync(Guid organizationId, EmailAddress email, string correlationId, DateTimeOffset now, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(email);
        await using var scope = await PostgresLoginStore.Scope.OpenAsync(dataSource, organizationId, readOnly: false, cancellationToken);
        await using (var find = scope.Command("SELECT u.id, u.status FROM users.users u WHERE lower(u.username) = @e OR EXISTS (SELECT 1 FROM users.user_emails m WHERE m.user_id = u.id AND m.email_normalized = @e) ORDER BY (u.status = 'Pending'), u.id LIMIT 1"))
        {
            find.Parameters.AddWithValue("e", email.Normalized);
            await using var r = await find.ExecuteReaderAsync(cancellationToken);
            if (await r.ReadAsync(cancellationToken))
            {
                // Any non-Pending holder of the address sorts first, so it is never overlooked.
                return r.GetString(1) == nameof(UserStatus.Pending) ? new InvitationTarget(r.GetGuid(0), email.Value, email.Normalized, null) : null;
            }
        }

        var user = User.Invite(organizationId, email);
        await using (var insert = scope.Command("INSERT INTO users.users (id, organization_id, username, status) VALUES (@id, @o, @u, 'Pending')"))
        {
            insert.Parameters.AddWithValue("id", user.Id);
            insert.Parameters.AddWithValue("o", organizationId);
            insert.Parameters.AddWithValue("u", user.Username);
            await insert.ExecuteNonQueryAsync(cancellationToken);
        }

        await using (var address = scope.Command("INSERT INTO users.user_emails (id, organization_id, user_id, email, email_normalized, is_primary) VALUES (@id, @o, @u, @e, @n, true)"))
        {
            address.Parameters.AddWithValue("id", Guid.CreateVersion7());
            address.Parameters.AddWithValue("o", organizationId);
            address.Parameters.AddWithValue("u", user.Id);
            address.Parameters.AddWithValue("e", email.Value);
            address.Parameters.AddWithValue("n", email.Normalized);
            await address.ExecuteNonQueryAsync(cancellationToken);
        }

        // The same event as for any new user: ids and status only.
        await using (var created = scope.Command("INSERT INTO core.outbox_messages (id, organization_id, type, payload, correlation_id, created_at) VALUES (@id, @o, @type, @payload::jsonb, @cid, @now)"))
        {
            created.Parameters.AddWithValue("id", Guid.CreateVersion7());
            created.Parameters.AddWithValue("o", organizationId);
            created.Parameters.AddWithValue("type", UserEventTypes.UserCreated);
            created.Parameters.AddWithValue("payload", System.Text.Json.JsonSerializer.Serialize(new { actor = new { Type = "system", Id = (Guid?)null }, data = new UserCreated(user.Id, nameof(UserStatus.Pending)) }));
            created.Parameters.AddWithValue("cid", correlationId);
            created.Parameters.AddWithValue("now", now);
            await created.ExecuteNonQueryAsync(cancellationToken);
        }

        await AuditAsync(scope, organizationId, "organization.owner.invitee_create", "system", Guid.Empty, user.Id, correlationId, now, cancellationToken);
        await scope.CommitAsync(cancellationToken);
        return new InvitationTarget(user.Id, email.Value, email.Normalized, null);
    }

    public async Task<InvitationTarget?> FindPendingInviteeAsync(Guid organizationId, Guid userId, string emailNormalized, CancellationToken cancellationToken)
    {
        await using var scope = await PostgresLoginStore.Scope.OpenAsync(dataSource, organizationId, readOnly: true, cancellationToken);
        await using var cmd = scope.Command("SELECT u.id, e.email, e.email_normalized, u.locale FROM users.users u JOIN users.user_emails e ON e.user_id = u.id WHERE u.id = @u AND u.status = 'Pending' AND e.email_normalized = @e LIMIT 1");
        cmd.Parameters.AddWithValue("u", userId);
        cmd.Parameters.AddWithValue("e", emailNormalized);
        return await ReadAsync(cmd, cancellationToken);
    }

    public async Task<RecoveryInvitee> EnsureRecoveryInviteeAsync(Guid organizationId, EmailAddress email, string correlationId, DateTimeOffset now, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(email);
        var holders = new List<(Guid Id, string Status, string? Locale, bool HasAddress, bool Verified)>();
        await using (var scope = await PostgresLoginStore.Scope.OpenAsync(dataSource, organizationId, readOnly: true, cancellationToken))
        {
            await using var find = scope.Command(
                "SELECT u.id, u.status, u.locale, m.id IS NOT NULL, m.verified_at IS NOT NULL FROM users.users u "
                + "LEFT JOIN users.user_emails m ON m.user_id = u.id AND m.email_normalized = @e WHERE lower(u.username) = @e OR m.id IS NOT NULL ORDER BY u.id");
            find.Parameters.AddWithValue("e", email.Normalized);
            await using var r = await find.ExecuteReaderAsync(cancellationToken);
            while (await r.ReadAsync(cancellationToken))
            {
                holders.Add((r.GetGuid(0), r.GetString(1), r.IsDBNull(2) ? null : r.GetString(2), r.GetBoolean(3), r.GetBoolean(4)));
            }
        }

        var blocked = new RecoveryInvitee(RecoveryInviteeKind.Blocked, null);
        RecoveryInvitee For((Guid Id, string Status, string? Locale, bool HasAddress, bool Verified) holder)
        {
            var target = new InvitationTarget(holder.Id, email.Value, email.Normalized, holder.Locale);
            // A link works only for a user who has the address itself, not just a username that looks like it.
            return !holder.HasAddress ? blocked
                : holder.Status == nameof(UserStatus.Pending) ? new RecoveryInvitee(RecoveryInviteeKind.SetPassword, target)
                : holder.Status == nameof(UserStatus.Active) ? new RecoveryInvitee(RecoveryInviteeKind.SignIn, target)
                : blocked;
        }

        // A verified address says whose it is. Without one, one account that is not Pending decides; several cannot be told apart, so none is chosen.
        if (holders.FindIndex(h => h.Verified) is var verified and >= 0)
        {
            return For(holders[verified]);
        }

        var others = holders.Where(h => h.Status != nameof(UserStatus.Pending)).ToList();
        if (others.Count > 0)
        {
            return others.Count == 1 ? For(others[0]) : blocked;
        }

        if (holders.Count > 0)
        {
            return holders.FindIndex(h => h.HasAddress) is var pending and >= 0 ? For(holders[pending]) : blocked;
        }

        return await EnsureOwnerInviteeAsync(organizationId, email, correlationId, now, cancellationToken) is { } created
            ? new RecoveryInvitee(RecoveryInviteeKind.SetPassword, created)
            : blocked;
    }

    public async Task<RecoveryLink?> PeekRecoveryAsync(Guid organizationId, byte[] tokenHash, DateTimeOffset now, CancellationToken cancellationToken)
    {
        await using var scope = await PostgresLoginStore.Scope.OpenAsync(dataSource, organizationId, readOnly: true, cancellationToken);
        await using var cmd = scope.Command($"SELECT t.user_id, t.owner_recovery_id, t.created_at FROM users.invitation_tokens t JOIN users.users u ON u.id = t.user_id WHERE t.token_hash = @h AND {Open} AND t.owner_recovery_id IS NOT NULL AND u.status = 'Active' AND EXISTS (SELECT 1 FROM users.user_emails e WHERE e.user_id = t.user_id AND e.email_normalized = t.email_normalized)");
        cmd.Parameters.AddWithValue("h", tokenHash);
        cmd.Parameters.AddWithValue("now", now);
        await using var r = await cmd.ExecuteReaderAsync(cancellationToken);
        return await r.ReadAsync(cancellationToken) ? new RecoveryLink(r.GetGuid(0), r.GetGuid(1), r.GetFieldValue<DateTimeOffset>(2)) : null;
    }

    public async Task<bool> AcceptRecoveryAsync(Guid organizationId, byte[] tokenHash, Guid userId, DateTimeOffset now, string correlationId, CancellationToken cancellationToken)
    {
        if (recoveries is null || ownerRole is null)
        {
            return false;
        }

        try
        {
            await using var scope = await PostgresLoginStore.Scope.OpenAsync(dataSource, organizationId, readOnly: false, cancellationToken);
            string email;
            Guid recovery;
            await using (var use = scope.Command($"UPDATE users.invitation_tokens t SET used_at = @now FROM users.users u WHERE t.token_hash = @h AND {Open} AND t.owner_recovery_id IS NOT NULL AND t.user_id = @u AND u.id = t.user_id AND u.status = 'Active' AND EXISTS (SELECT 1 FROM users.user_emails e WHERE e.user_id = t.user_id AND e.email_normalized = t.email_normalized) RETURNING t.email_normalized, t.owner_recovery_id"))
            {
                use.Parameters.AddWithValue("h", tokenHash);
                use.Parameters.AddWithValue("u", userId);
                use.Parameters.AddWithValue("now", now);
                await using var r = await use.ExecuteReaderAsync(cancellationToken);
                if (!await r.ReadAsync(cancellationToken))
                {
                    return false;
                }

                email = r.GetString(0);
                recovery = r.GetGuid(1);
            }

            // Leaving the scope uncommitted rolls back: the token, the acceptance and the role commit together or not at all.
            if (!await recoveries.TryAcceptAsync(scope.Transaction, organizationId, recovery, userId, correlationId, now, cancellationToken))
            {
                return false;
            }

            await ownerRole.GrantRecoveredAsync(scope.Transaction, organizationId, userId, correlationId, now, cancellationToken);
            await VerifyAddressAsync(scope, userId, email, now, cancellationToken);
            await AuditAsync(scope, organizationId, "user.invitation.accept", "user", userId, userId, correlationId, now, cancellationToken);
            await scope.CommitAsync(cancellationToken);
            return true;
        }
        catch (PostgresException ex) when (ex.SqlState == PostgresErrorCodes.UniqueViolation)
        {
            return false;
        }
    }

    private static async Task VerifyAddressAsync(PostgresLoginStore.Scope scope, Guid userId, string email, DateTimeOffset now, CancellationToken cancellationToken)
    {
        await using var verify = scope.Command("UPDATE users.user_emails SET verified_at = @now WHERE user_id = @u AND email_normalized = @e AND verified_at IS NULL");
        verify.Parameters.AddWithValue("now", now);
        verify.Parameters.AddWithValue("u", userId);
        verify.Parameters.AddWithValue("e", email);
        await verify.ExecuteNonQueryAsync(cancellationToken);
    }

    public async Task<bool> RevokeAsync(Guid organizationId, Guid userId, DateTimeOffset now, string actorType, Guid actorId, string correlationId, CancellationToken cancellationToken)
    {
        await using var scope = await PostgresLoginStore.Scope.OpenAsync(dataSource, organizationId, readOnly: false, cancellationToken);
        await using (var revoke = scope.Command("UPDATE users.invitation_tokens SET revoked_at = @now WHERE user_id = @u AND owner_recovery_id IS NULL AND platform_admin_request_id IS NULL AND used_at IS NULL AND revoked_at IS NULL"))
        {
            revoke.Parameters.AddWithValue("now", now);
            revoke.Parameters.AddWithValue("u", userId);
            if (await revoke.ExecuteNonQueryAsync(cancellationToken) == 0)
            {
                return false;
            }
        }

        await AuditAsync(scope, organizationId, "user.invitation.revoke", actorType, actorId, userId, correlationId, now, cancellationToken);
        await scope.CommitAsync(cancellationToken);
        return true;
    }

    public async Task<InvitationRecord?> GetLatestAsync(Guid organizationId, Guid userId, CancellationToken cancellationToken)
    {
        await using var scope = await PostgresLoginStore.Scope.OpenAsync(dataSource, organizationId, readOnly: true, cancellationToken);
        await using var cmd = scope.Command("SELECT t.id, t.created_at, t.expires_at, t.used_at, t.revoked_at, EXISTS (SELECT 1 FROM users.user_emails e WHERE e.user_id = t.user_id AND e.email_normalized = t.email_normalized) FROM users.invitation_tokens t WHERE t.user_id = @u AND t.owner_recovery_id IS NULL ORDER BY t.created_at DESC, t.id DESC LIMIT 1");
        cmd.Parameters.AddWithValue("u", userId);
        await using var r = await cmd.ExecuteReaderAsync(cancellationToken);
        return await r.ReadAsync(cancellationToken)
            ? new InvitationRecord(r.GetGuid(0), r.GetFieldValue<DateTimeOffset>(1), r.GetFieldValue<DateTimeOffset>(2), r.IsDBNull(3) ? null : r.GetFieldValue<DateTimeOffset>(3), r.IsDBNull(4) ? null : r.GetFieldValue<DateTimeOffset>(4), r.GetBoolean(5))
            : null;
    }

    public async Task<InvitationTarget?> PeekAsync(Guid organizationId, byte[] tokenHash, DateTimeOffset now, CancellationToken cancellationToken)
    {
        await using var scope = await PostgresLoginStore.Scope.OpenAsync(dataSource, organizationId, readOnly: true, cancellationToken);
        await using var cmd = scope.Command($"SELECT u.id, e.email, e.email_normalized, u.locale FROM users.invitation_tokens t JOIN users.users u ON u.id = t.user_id JOIN users.user_emails e ON e.user_id = u.id AND e.email_normalized = t.email_normalized WHERE t.token_hash = @h AND {Open} AND u.status = 'Pending' LIMIT 1");
        cmd.Parameters.AddWithValue("h", tokenHash);
        cmd.Parameters.AddWithValue("now", now);
        return await ReadAsync(cmd, cancellationToken);
    }

    public async Task<bool> RedeemAsync(Guid organizationId, byte[] tokenHash, string passwordHash, string algorithm, DateTimeOffset now, string correlationId, CancellationToken cancellationToken)
    {
        try
        {
            await using var scope = await PostgresLoginStore.Scope.OpenAsync(dataSource, organizationId, readOnly: false, cancellationToken);
            Guid userId;
            string email;
            Guid? ownerRequest;
            Guid? ownerRecovery;
            Guid? adminRequest;
            await using (var use = scope.Command($"UPDATE users.invitation_tokens t SET used_at = @now FROM users.users u WHERE t.token_hash = @h AND {Open} AND u.id = t.user_id AND u.status = 'Pending' AND EXISTS (SELECT 1 FROM users.user_emails e WHERE e.user_id = t.user_id AND e.email_normalized = t.email_normalized) RETURNING t.user_id, t.email_normalized, t.owner_request_id, t.owner_recovery_id, t.platform_admin_request_id"))
            {
                use.Parameters.AddWithValue("h", tokenHash);
                use.Parameters.AddWithValue("now", now);
                await using var r = await use.ExecuteReaderAsync(cancellationToken);
                if (!await r.ReadAsync(cancellationToken))
                {
                    return false;
                }

                userId = r.GetGuid(0);
                email = r.GetString(1);
                ownerRequest = r.IsDBNull(2) ? null : r.GetGuid(2);
                ownerRecovery = r.IsDBNull(3) ? null : r.GetGuid(3);
                adminRequest = r.IsDBNull(4) ? null : r.GetGuid(4);
            }

            // Same transaction: the administrator becomes Active only together with their account.
            if (adminRequest is { } invited
                && (platformAdmins is null || !await platformAdmins.TryActivateAsync(scope.Transaction, organizationId, userId, invited, correlationId, now, cancellationToken)))
            {
                return false;
            }

            if (ownerRecovery is { } recovery)
            {
                if (recoveries is null || ownerRole is null
                    || !await recoveries.TryAcceptAsync(scope.Transaction, organizationId, recovery, userId, correlationId, now, cancellationToken))
                {
                    return false;
                }

                await ownerRole.GrantRecoveredAsync(scope.Transaction, organizationId, userId, correlationId, now, cancellationToken);
            }

            if (ownerRequest is { } request)
            {
                // Same transaction: the token, the acceptance and the role commit together or not at all (leaving the scope uncommitted rolls back).
                if (owners is null || ownerRole is null
                    || !await owners.TryAcceptAsync(scope.Transaction, organizationId, request, userId, now, cancellationToken)
                    || !await ownerRole.TryGrantAsync(scope.Transaction, organizationId, userId, correlationId, now, cancellationToken))
                {
                    return false;
                }
            }

            await VerifyAddressAsync(scope, userId, email, now, cancellationToken);

            await using (var set = scope.Command("INSERT INTO users.password_credentials (user_id, organization_id, hash, algorithm, needs_rehash, changed_at, failed_attempts) VALUES (@u, @o, @hash, @alg, false, @now, 0) ON CONFLICT (user_id) DO UPDATE SET hash = @hash, algorithm = @alg, needs_rehash = false, must_change = false, changed_at = @now, failed_attempts = 0, last_failed_at = NULL"))
            {
                set.Parameters.AddWithValue("u", userId);
                set.Parameters.AddWithValue("o", organizationId);
                set.Parameters.AddWithValue("hash", passwordHash);
                set.Parameters.AddWithValue("alg", algorithm);
                set.Parameters.AddWithValue("now", now);
                await set.ExecuteNonQueryAsync(cancellationToken);
            }

            await using (var activate = scope.Command("UPDATE users.users SET status = 'Active' WHERE id = @u AND status = 'Pending'"))
            {
                activate.Parameters.AddWithValue("u", userId);
                await activate.ExecuteNonQueryAsync(cancellationToken);
            }

            await using (var others = scope.Command("UPDATE users.invitation_tokens SET revoked_at = @now WHERE user_id = @u AND used_at IS NULL AND revoked_at IS NULL"))
            {
                others.Parameters.AddWithValue("now", now);
                others.Parameters.AddWithValue("u", userId);
                await others.ExecuteNonQueryAsync(cancellationToken);
            }

            await AuditAsync(scope, organizationId, "user.invitation.accept", "user", userId, userId, correlationId, now, cancellationToken);
            await scope.CommitAsync(cancellationToken);
            return true;
        }
        catch (PostgresException ex) when (ex.SqlState == PostgresErrorCodes.UniqueViolation)
        {
            // The address is already verified for another user (unique per organization): the invitation cannot be redeemed, and the rollback keeps the token unused.
            return false;
        }
    }

    private static async Task AuditAsync(PostgresLoginStore.Scope scope, Guid organizationId, string action, string actorType, Guid actorId, Guid userId, string correlationId, DateTimeOffset now, CancellationToken cancellationToken)
    {
        // Same transaction as the change (Constitution V): action, actor and the user id only; never the token or the address.
        await AuditOutbox.InsertAsync(scope.Connection, scope.Transaction, AuditOutbox.Recorded, organizationId,
            System.Text.Json.JsonSerializer.Serialize(new { action, actor = new { Type = actorType, Id = actorId }, target = new { Type = "user", Id = userId } }), correlationId, now, cancellationToken);
    }

    private static async Task<InvitationTarget?> ReadAsync(NpgsqlCommand cmd, CancellationToken cancellationToken)
    {
        await using var r = await cmd.ExecuteReaderAsync(cancellationToken);
        return await r.ReadAsync(cancellationToken) ? new InvitationTarget(r.GetGuid(0), r.GetString(1), r.GetString(2), r.IsDBNull(3) ? null : r.GetString(3)) : null;
    }
}
