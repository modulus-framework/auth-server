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
