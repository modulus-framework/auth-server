using Npgsql;
using Synvro.BuildingBlocks.Infrastructure.Http;

namespace Synvro.BuildingBlocks.Infrastructure.Persistence;

/// <summary>
/// The one place that writes audit records into the transactional outbox (architecture test <c>AuditWriterTests</c>). The client's address is not part of the record: it is given to the
/// audit store as a setting of this transaction, which the store's trigger reads as the transaction commits. Outbox rows are kept for a period of their own and longer under legal hold, so an
/// address written there could not be erased when its period ends (ADR-018).
/// </summary>
public static class AuditOutbox
{
    public const string Recorded = "audit.recorded";

    public const string PlatformScopeEntered = "audit.platform_scope_entered";

    public static async Task InsertAsync(NpgsqlConnection connection, NpgsqlTransaction transaction, string type, Guid? organizationId, string payload, string correlationId, DateTimeOffset occurredAt, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(transaction); // the setting lasts as long as the transaction: without one the record would have no address
        await using var insert = new NpgsqlCommand(
            "SELECT set_config('app.client_ip', @ip, true); INSERT INTO core.outbox_messages (id, organization_id, type, payload, correlation_id, created_at) VALUES (@id, @org, @type, @payload::jsonb, @cid, @at)",
            connection,
            transaction);
        insert.Parameters.AddWithValue("ip", ClientAddress.Current?.ToString() ?? string.Empty);
        insert.Parameters.AddWithValue("id", Guid.CreateVersion7());
        insert.Parameters.AddWithValue("org", NpgsqlTypes.NpgsqlDbType.Uuid, (object?)organizationId ?? DBNull.Value);
        insert.Parameters.AddWithValue("type", type);
        insert.Parameters.AddWithValue("payload", payload);
        insert.Parameters.AddWithValue("cid", correlationId);
        insert.Parameters.AddWithValue("at", occurredAt);
        await insert.ExecuteNonQueryAsync(cancellationToken);
    }
}
