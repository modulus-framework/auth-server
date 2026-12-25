using Npgsql;
using NpgsqlTypes;
using Synvro.BuildingBlocks.Infrastructure.Persistence;
using Synvro.Modules.Consent.Application;
using Synvro.Modules.Consent.Contracts;

namespace Synvro.Modules.Consent.Infrastructure;

public sealed class PostgresConsentAdminStore(IDbSession session) : IConsentAdminStore
{
    private const string Live = "revoked_at IS NULL AND (expires_at IS NULL OR expires_at > @now)";

    public async Task<IReadOnlyList<AdminConsent>> ListLiveAsync(
        Guid organization, Guid? user, Guid? application, ConsentPosition? after, int limit, DateTimeOffset now, CancellationToken cancellationToken)
    {
        await using var command = Command(
            $"""
            SELECT id, user_id, application_id, granted_scopes, granted_at, expires_at FROM consent.user_consents
            WHERE organization_id = @organization AND {Live}
              AND (@user IS NULL OR user_id = @user) AND (@application IS NULL OR application_id = @application)
              AND (@at IS NULL OR (granted_at, id) < (@at, @id))
            ORDER BY granted_at DESC, id DESC LIMIT @limit
            """);
        command.Parameters.AddWithValue("organization", organization);
        command.Parameters.AddWithValue("now", now.ToUniversalTime());
        command.Parameters.AddWithValue("user", NpgsqlDbType.Uuid, (object?)user ?? DBNull.Value);
        command.Parameters.AddWithValue("application", NpgsqlDbType.Uuid, (object?)application ?? DBNull.Value);
        command.Parameters.AddWithValue("at", NpgsqlDbType.TimestampTz, (object?)after?.GrantedAt ?? DBNull.Value);
        command.Parameters.AddWithValue("id", NpgsqlDbType.Uuid, (object?)after?.Id ?? DBNull.Value);
        command.Parameters.AddWithValue("limit", limit);
        var items = new List<AdminConsent>();
        await using var reader = await command.ExecuteReaderAsync(cancellationToken);
        while (await reader.ReadAsync(cancellationToken))
        {
            items.Add(new AdminConsent(
                reader.GetGuid(0), reader.GetGuid(1), reader.GetGuid(2), reader.GetFieldValue<string[]>(3), reader.GetFieldValue<DateTimeOffset>(4),
                reader.IsDBNull(5) ? null : reader.GetFieldValue<DateTimeOffset>(5)));
        }

        return items;
    }

    public async Task<RevokedConsent?> RevokeAsync(Guid organization, Guid consent, Guid by, DateTimeOffset now, CancellationToken cancellationToken)
    {
        await using (var update = Command(
            "UPDATE consent.user_consents SET revoked_at = @now, revoked_by = @by WHERE organization_id = @organization AND id = @id AND revoked_at IS NULL RETURNING user_id, application_id"))
        {
            update.Parameters.AddWithValue("organization", organization);
            update.Parameters.AddWithValue("id", consent);
            update.Parameters.AddWithValue("by", by);
            update.Parameters.AddWithValue("now", now.ToUniversalTime());
            if (await ReadAsync(update, cancellationToken) is { } revoked)
            {
                await ConsentEvents.AddAsync(session, ConsentEventTypes.Revoked, organization, by, revoked.UserId, revoked.ApplicationId, null, now, cancellationToken);
                return revoked;
            }
        }

        await using var earlier = Command(
            """
            SELECT user_id, application_id FROM consent.user_consents c
            WHERE organization_id = @organization AND id = @id AND NOT EXISTS
              (SELECT 1 FROM consent.user_consents l WHERE l.organization_id = c.organization_id AND l.user_id = c.user_id AND l.application_id = c.application_id AND l.revoked_at IS NULL)
            """);
        earlier.Parameters.AddWithValue("organization", organization);
        earlier.Parameters.AddWithValue("id", consent);
        return await ReadAsync(earlier, cancellationToken);
    }

    public async Task<IReadOnlyList<ConsentCount>> CountAsync(Guid organization, bool byUser, int limit, DateTimeOffset now, CancellationToken cancellationToken)
    {
        var column = byUser ? "user_id" : "application_id";
        await using var command = Command(
            $"SELECT {column}, count(*) FROM consent.user_consents WHERE organization_id = @organization AND {Live} GROUP BY {column} ORDER BY count(*) DESC, {column} LIMIT @limit");
        command.Parameters.AddWithValue("organization", organization);
        command.Parameters.AddWithValue("now", now.ToUniversalTime());
        command.Parameters.AddWithValue("limit", limit);
        var counts = new List<ConsentCount>();
        await using var reader = await command.ExecuteReaderAsync(cancellationToken);
        while (await reader.ReadAsync(cancellationToken))
        {
            counts.Add(new ConsentCount(reader.GetGuid(0), reader.GetInt64(1)));
        }

        return counts;
    }

    private static async Task<RevokedConsent?> ReadAsync(NpgsqlCommand command, CancellationToken cancellationToken)
    {
        await using var reader = await command.ExecuteReaderAsync(cancellationToken);
        return await reader.ReadAsync(cancellationToken) ? new RevokedConsent(reader.GetGuid(0), reader.GetGuid(1)) : null;
    }

    private NpgsqlCommand Command(string sql) => new(sql, session.Connection, session.Transaction);
}
