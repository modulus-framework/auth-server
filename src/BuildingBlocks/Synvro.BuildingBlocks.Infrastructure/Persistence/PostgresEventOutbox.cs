using System.Text.Json;
using Npgsql;
using Synvro.BuildingBlocks.Application.Events;

namespace Synvro.BuildingBlocks.Infrastructure.Persistence;

/// <summary>Writes integration events into <c>core.outbox_messages</c> inside the current transaction; the dispatcher publishes them after commit.</summary>
public sealed class PostgresEventOutbox(IDbSession session) : IEventOutbox
{
    public async Task EnqueueAsync(EventEnvelope envelope, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(envelope);
        await using var cmd = new NpgsqlCommand(
            "INSERT INTO core.outbox_messages (id, organization_id, type, payload, correlation_id, created_at) VALUES (@id, @org, @type, @payload::jsonb, @cid, @at)",
            session.Connection,
            session.Transaction);
        cmd.Parameters.AddWithValue("id", envelope.Id);
        cmd.Parameters.AddWithValue("org", (object?)envelope.OrganizationId?.Value ?? DBNull.Value);
        cmd.Parameters.AddWithValue("type", envelope.Type);
        cmd.Parameters.AddWithValue("payload", JsonSerializer.Serialize(new { actor = envelope.Actor, data = envelope.Data }));
        cmd.Parameters.AddWithValue("cid", envelope.CorrelationId);
        cmd.Parameters.AddWithValue("at", envelope.OccurredAt);
        await cmd.ExecuteNonQueryAsync(cancellationToken);
    }
}

/// <summary>An integration event written by a store that runs its own transaction, outside the command pipeline. Audit records go through <see cref="AuditOutbox"/> instead.</summary>
public static class StoreEvents
{
    public static async Task AppendAsync(NpgsqlConnection connection, NpgsqlTransaction transaction, string type, Guid organizationId, EventActor actor, object data, string? correlationId, DateTimeOffset occurredAt, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(transaction); // the event commits or rolls back with what it describes
        await using var insert = new NpgsqlCommand(
            "INSERT INTO core.outbox_messages (id, organization_id, type, payload, correlation_id, created_at) VALUES (@id, @org, @type, @payload::jsonb, @cid, @at)",
            connection,
            transaction);
        insert.Parameters.AddWithValue("id", Guid.CreateVersion7());
        insert.Parameters.AddWithValue("org", organizationId);
        insert.Parameters.AddWithValue("type", type);
        insert.Parameters.AddWithValue("payload", JsonSerializer.Serialize(new { actor, data }));
        insert.Parameters.AddWithValue("cid", correlationId ?? Guid.CreateVersion7().ToString("N"));
        insert.Parameters.AddWithValue("at", occurredAt);
        await insert.ExecuteNonQueryAsync(cancellationToken);
    }
}
