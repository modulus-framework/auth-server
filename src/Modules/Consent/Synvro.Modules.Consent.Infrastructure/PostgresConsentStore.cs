using Npgsql;
using NpgsqlTypes;
using Synvro.BuildingBlocks.Application;
using Synvro.BuildingBlocks.Infrastructure.Persistence;
using Synvro.Modules.Consent.Application;
using Synvro.Modules.Consent.Contracts;

namespace Synvro.Modules.Consent.Infrastructure;

/// <summary>Consents are read and written by endpoints outside any command's unit of work, so each call runs its own transaction as <c>synvro_app</c> with <c>app.organization_id</c> set (RLS).</summary>
public sealed class PostgresConsentStore(NpgsqlDataSource dataSource, ICorrelationContext? correlation = null) : IConsentStore
{
    public async Task GrantAsync(Guid organizationId, Guid userId, Guid applicationId, IReadOnlyList<string> scopes, DateTimeOffset grantedAt, DateTimeOffset? expiresAt, CancellationToken cancellationToken)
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
        await using (var insert = new NpgsqlCommand("INSERT INTO consent.user_consents (id, organization_id, user_id, application_id, granted_scopes, granted_at, expires_at) VALUES (@id, @org, @user, @app, @scopes, @at, @exp)", connection, transaction))
        {
            insert.Parameters.AddWithValue("id", id);
            insert.Parameters.AddWithValue("org", organizationId);
            insert.Parameters.AddWithValue("user", userId);
            insert.Parameters.AddWithValue("app", applicationId);
            insert.Parameters.Add(new NpgsqlParameter("scopes", NpgsqlDbType.Array | NpgsqlDbType.Text) { Value = scopes.ToArray() });
            insert.Parameters.AddWithValue("at", grantedAt);
            insert.Parameters.Add(new NpgsqlParameter("exp", NpgsqlDbType.TimestampTz) { Value = (object?)expiresAt ?? DBNull.Value });
            await insert.ExecuteNonQueryAsync(cancellationToken);
        }

        await OutboxAudit.AppendAsync(connection, transaction, organizationId, new AuditEntry("consent.grant", "user", userId, "application", applicationId), correlation?.Id, grantedAt, cancellationToken);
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
        await transaction.CommitAsync(cancellationToken);
        return true;
    }

    private static async Task SetOrganizationAsync(NpgsqlConnection connection, NpgsqlTransaction transaction, Guid organizationId, bool readOnly, CancellationToken cancellationToken)
    {
        await using var setup = new NpgsqlCommand((readOnly ? "SET TRANSACTION READ ONLY; " : string.Empty) + "SELECT set_config('app.organization_id', @org, true)", connection, transaction);
        setup.Parameters.AddWithValue("org", organizationId.ToString());
        await setup.ExecuteNonQueryAsync(cancellationToken);
    }
}
