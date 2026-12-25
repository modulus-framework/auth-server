using Npgsql;
using NpgsqlTypes;
using Synvro.BuildingBlocks.Infrastructure.Persistence;
using Synvro.Modules.Audit.Application;

namespace Synvro.Modules.Audit.Infrastructure;

public sealed class PostgresAuditRetentionStore(IDbSession session) : IAuditRetentionStore
{
    public async Task<StoredRetention> GetAsync(Guid organization, CancellationToken cancellationToken)
    {
        await using var command = Command("SELECT audit_days, security_days, legal_hold, legal_hold_reason, row_version FROM audit_retention.policies WHERE organization_id = @organization");
        command.Parameters.AddWithValue("organization", organization);
        await using var reader = await command.ExecuteReaderAsync(cancellationToken);
        if (!await reader.ReadAsync(cancellationToken))
        {
            return new(new(null, null, false, null), 0);
        }

        return new(
            new(reader.IsDBNull(0) ? null : reader.GetInt32(0), reader.IsDBNull(1) ? null : reader.GetInt32(1), reader.GetBoolean(2), reader.IsDBNull(3) ? null : reader.GetString(3)),
            reader.GetInt32(4));
    }

    public async Task<bool> SaveAsync(Guid organization, RetentionSettings settings, int version, DateTimeOffset now, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(settings);
        await using var command = Command(version == 0
            ? """
              INSERT INTO audit_retention.policies (organization_id, audit_days, security_days, legal_hold, legal_hold_reason, updated_at)
              VALUES (@organization, @audit, @security, @hold, @reason, @now) ON CONFLICT (organization_id) DO NOTHING
              """
            : """
              UPDATE audit_retention.policies SET audit_days = @audit, security_days = @security, legal_hold = @hold, legal_hold_reason = @reason, updated_at = @now, row_version = row_version + 1
              WHERE organization_id = @organization AND row_version = @version
              """);
        command.Parameters.AddWithValue("organization", organization);
        command.Parameters.AddWithValue("audit", NpgsqlDbType.Integer, (object?)settings.AuditDays ?? DBNull.Value);
        command.Parameters.AddWithValue("security", NpgsqlDbType.Integer, (object?)settings.SecurityEventDays ?? DBNull.Value);
        command.Parameters.AddWithValue("hold", settings.LegalHold);
        command.Parameters.AddWithValue("reason", NpgsqlDbType.Text, (object?)settings.LegalHoldReason ?? DBNull.Value);
        command.Parameters.AddWithValue("now", now.ToUniversalTime());
        if (version != 0)
        {
            command.Parameters.AddWithValue("version", version);
        }

        return await command.ExecuteNonQueryAsync(cancellationToken) == 1;
    }

    private NpgsqlCommand Command(string sql) => new(sql, session.Connection, session.Transaction);
}
