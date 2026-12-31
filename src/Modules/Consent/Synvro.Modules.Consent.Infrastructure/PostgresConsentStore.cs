using Npgsql;
using NpgsqlTypes;
using Synvro.BuildingBlocks.Application;
using Synvro.BuildingBlocks.Infrastructure.Persistence;
using Synvro.Modules.Consent.Application;
using Synvro.Modules.Consent.Contracts;

namespace Synvro.Modules.Consent.Infrastructure;

/// <summary>Consents are read and written by endpoints outside any command's unit of work, so each call runs its own transaction as <c>synvro_app</c> with <c>app.organization_id</c> set (RLS).</summary>
public sealed class PostgresConsentStore(NpgsqlDataSource dataSource, ICorrelationContext? correlation = null) : IConsentStore, IConsentDecisionStore
{
    public async Task<LiveConsent> FindLiveAsync(Guid organizationId, Guid userId, Guid applicationId, DateTimeOffset now, CancellationToken cancellationToken)
    {
        await using var connection = await dataSource.OpenConnectionAsync(cancellationToken);
        await using var transaction = await connection.BeginTransactionAsync(cancellationToken);
        await SetOrganizationAsync(connection, transaction, organizationId, readOnly: true, cancellationToken);
        await using var cmd = new NpgsqlCommand("SELECT granted_scopes, approved_scopes FROM consent.user_consents WHERE user_id = @user AND application_id = @app AND revoked_at IS NULL AND (expires_at IS NULL OR expires_at > @now)", connection, transaction);
        cmd.Parameters.AddWithValue("user", userId);
        cmd.Parameters.AddWithValue("app", applicationId);
        cmd.Parameters.AddWithValue("now", now);
        await using var r = await cmd.ExecuteReaderAsync(cancellationToken);
        return await r.ReadAsync(cancellationToken) ? new(r.GetFieldValue<string[]>(0), r.GetFieldValue<string[]>(1)) : LiveConsent.None;
    }

    public async Task AddAsync(Guid organizationId, Guid userId, PendingDecision decision, DateTimeOffset now, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(decision);
        await using var connection = await dataSource.OpenConnectionAsync(cancellationToken);
        await using var transaction = await connection.BeginTransactionAsync(cancellationToken);
        await SetOrganizationAsync(connection, transaction, organizationId, readOnly: false, cancellationToken);
        await using (var expired = new NpgsqlCommand("DELETE FROM consent.decisions WHERE user_id = @user AND expires_at <= @now", connection, transaction))
        {
            expired.Parameters.AddWithValue("user", userId);
            expired.Parameters.AddWithValue("now", now);
            await expired.ExecuteNonQueryAsync(cancellationToken);
        }

        await using (var insert = new NpgsqlCommand("INSERT INTO consent.decisions (id, organization_id, user_id, session_id, application_id, token_hash, request_hash, scopes, expires_at) VALUES (@id, @org, @user, @session, @app, @token, @request, @scopes, @exp)", connection, transaction))
        {
            insert.Parameters.AddWithValue("id", Guid.CreateVersion7());
            insert.Parameters.AddWithValue("org", organizationId);
            insert.Parameters.AddWithValue("user", userId);
            insert.Parameters.AddWithValue("session", decision.SessionId);
            insert.Parameters.AddWithValue("app", decision.ApplicationId);
            insert.Parameters.AddWithValue("token", decision.TokenHash);
            insert.Parameters.AddWithValue("request", decision.RequestHash);
            insert.Parameters.Add(new NpgsqlParameter("scopes", NpgsqlDbType.Array | NpgsqlDbType.Text) { Value = decision.Scopes.ToArray() });
            insert.Parameters.AddWithValue("exp", decision.ExpiresAt);
            await insert.ExecuteNonQueryAsync(cancellationToken);
        }

        await transaction.CommitAsync(cancellationToken);
    }

    public async Task<IReadOnlyList<string>?> TakeAsync(Guid organizationId, Guid userId, byte[] tokenHash, Guid sessionId, Guid applicationId, byte[] requestHash, DateTimeOffset now, CancellationToken cancellationToken)
    {
        await using var connection = await dataSource.OpenConnectionAsync(cancellationToken);
        await using var transaction = await connection.BeginTransactionAsync(cancellationToken);
        await SetOrganizationAsync(connection, transaction, organizationId, readOnly: false, cancellationToken);
        string[]? scopes;
        await using (var take = new NpgsqlCommand("DELETE FROM consent.decisions WHERE token_hash = @token AND user_id = @user AND session_id = @session AND application_id = @app AND request_hash = @request AND expires_at > @now RETURNING scopes", connection, transaction))
        {
            take.Parameters.AddWithValue("token", tokenHash);
            take.Parameters.AddWithValue("user", userId);
            take.Parameters.AddWithValue("session", sessionId);
            take.Parameters.AddWithValue("app", applicationId);
            take.Parameters.AddWithValue("request", requestHash);
            take.Parameters.AddWithValue("now", now);
            scopes = await take.ExecuteScalarAsync(cancellationToken) as string[];
        }

        await transaction.CommitAsync(cancellationToken);
        return scopes;
    }

    public async Task GrantAsync(Guid organizationId, Guid userId, Guid applicationId, IReadOnlyList<string> scopes, IReadOnlyList<string> approved, DateTimeOffset grantedAt, DateTimeOffset? expiresAt, CancellationToken cancellationToken)
    {
        await using var connection = await dataSource.OpenConnectionAsync(cancellationToken);
        await using var transaction = await connection.BeginTransactionAsync(cancellationToken);
        await SetOrganizationAsync(connection, transaction, organizationId, readOnly: false, cancellationToken);
        // A new grant replaces the live one: the earlier row is ended, not changed, so the history stays.
        await using (var end = new NpgsqlCommand("UPDATE consent.user_consents SET revoked_at = @now WHERE user_id = @user AND application_id = @app AND revoked_at IS NULL", connection, transaction))
        {
            end.Parameters.AddWithValue("now", grantedAt);
            end.Parameters.AddWithValue("user", userId);
            end.Parameters.AddWithValue("app", applicationId);
            await end.ExecuteNonQueryAsync(cancellationToken);
        }

        var id = Guid.CreateVersion7();
        await using (var insert = new NpgsqlCommand("INSERT INTO consent.user_consents (id, organization_id, user_id, application_id, granted_scopes, approved_scopes, granted_at, expires_at) VALUES (@id, @org, @user, @app, @scopes, @approved, @at, @exp)", connection, transaction))
        {
            insert.Parameters.AddWithValue("id", id);
            insert.Parameters.AddWithValue("org", organizationId);
            insert.Parameters.AddWithValue("user", userId);
            insert.Parameters.AddWithValue("app", applicationId);
            insert.Parameters.Add(new NpgsqlParameter("scopes", NpgsqlDbType.Array | NpgsqlDbType.Text) { Value = scopes.ToArray() });
            insert.Parameters.Add(new NpgsqlParameter("approved", NpgsqlDbType.Array | NpgsqlDbType.Text) { Value = approved.ToArray() });
            insert.Parameters.AddWithValue("at", grantedAt);
            insert.Parameters.Add(new NpgsqlParameter("exp", NpgsqlDbType.TimestampTz) { Value = (object?)expiresAt ?? DBNull.Value });
            await insert.ExecuteNonQueryAsync(cancellationToken);
        }

        await OutboxAudit.AppendAsync(connection, transaction, organizationId, new AuditEntry("consent.grant", "user", userId, "application", applicationId), correlation?.Id, grantedAt, cancellationToken);
        await ConsentEvents.AddAsync(new Session(connection, transaction), ConsentEventTypes.Granted, organizationId, userId, userId, applicationId, correlation?.Id, grantedAt, cancellationToken);
        await transaction.CommitAsync(cancellationToken);
    }

    public async Task<IReadOnlyList<OwnConsent>> ListLiveAsync(Guid organizationId, Guid userId, DateTimeOffset now, CancellationToken cancellationToken)
    {
        await using var connection = await dataSource.OpenConnectionAsync(cancellationToken);
        await using var transaction = await connection.BeginTransactionAsync(cancellationToken);
        await SetOrganizationAsync(connection, transaction, organizationId, readOnly: true, cancellationToken);
        await using var cmd = new NpgsqlCommand(
            "SELECT id, application_id, granted_scopes, granted_at, expires_at FROM consent.user_consents WHERE user_id = @user AND revoked_at IS NULL AND (expires_at IS NULL OR expires_at > @now) ORDER BY granted_at DESC, id DESC LIMIT 100",
            connection,
            transaction);
        cmd.Parameters.AddWithValue("user", userId);
        cmd.Parameters.AddWithValue("now", now);
        var items = new List<OwnConsent>();
        await using var r = await cmd.ExecuteReaderAsync(cancellationToken);
        while (await r.ReadAsync(cancellationToken))
        {
            items.Add(new OwnConsent(r.GetGuid(0), r.GetGuid(1), r.GetFieldValue<string[]>(2), r.GetFieldValue<DateTimeOffset>(3), r.IsDBNull(4) ? null : r.GetFieldValue<DateTimeOffset>(4)));
        }

        return items;
    }

    public async Task<bool> RevokeAsync(Guid organizationId, Guid userId, Guid applicationId, DateTimeOffset now, CancellationToken cancellationToken)
    {
        await using var connection = await dataSource.OpenConnectionAsync(cancellationToken);
        await using var transaction = await connection.BeginTransactionAsync(cancellationToken);
        await SetOrganizationAsync(connection, transaction, organizationId, readOnly: false, cancellationToken);
        await using (var update = new NpgsqlCommand("UPDATE consent.user_consents SET revoked_at = @now, revoked_by = @user WHERE user_id = @user AND application_id = @app AND revoked_at IS NULL AND (expires_at IS NULL OR expires_at > @now)", connection, transaction))
        {
            update.Parameters.AddWithValue("now", now);
            update.Parameters.AddWithValue("user", userId);
            update.Parameters.AddWithValue("app", applicationId);
            if (await update.ExecuteNonQueryAsync(cancellationToken) == 0)
            {
                return false;
            }
        }

        await OutboxAudit.AppendAsync(connection, transaction, organizationId, new AuditEntry("consent.revoke", "user", userId, "application", applicationId), correlation?.Id, now, cancellationToken);
        await ConsentEvents.AddAsync(new Session(connection, transaction), ConsentEventTypes.Revoked, organizationId, userId, userId, applicationId, correlation?.Id, now, cancellationToken);
        await transaction.CommitAsync(cancellationToken);
        return true;
    }

    private sealed record Session(NpgsqlConnection Connection, NpgsqlTransaction Transaction) : IDbSession
    {
        public Guid TransactionId { get; } = Guid.CreateVersion7();
    }

    private static async Task SetOrganizationAsync(NpgsqlConnection connection, NpgsqlTransaction transaction, Guid organizationId, bool readOnly, CancellationToken cancellationToken)
    {
        await using var setup = new NpgsqlCommand((readOnly ? "SET TRANSACTION READ ONLY; " : string.Empty) + "SELECT set_config('app.organization_id', @org, true)", connection, transaction);
        setup.Parameters.AddWithValue("org", organizationId.ToString());
        await setup.ExecuteNonQueryAsync(cancellationToken);
    }
}
