using System.Text.Json;
using Npgsql;
using Synvro.BuildingBlocks.Application.Commands;

namespace Synvro.BuildingBlocks.Infrastructure.Persistence;

/// <summary>
/// Writes the audit record of a privileged command into the transactional outbox, in the same transaction as the change (Constitution V). Module 015 consumes
/// <c>audit.recorded</c> events and owns the audit store. The payload carries the action, the actor, what was acted on and role references only.
/// </summary>
public sealed class OutboxAuditWriter(IDbSession session) : IAuditWriter
{
    public async Task WriteAsync(AuditRecord record, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(record);
        await using var cmd = new NpgsqlCommand(
            "INSERT INTO core.outbox_messages (id, organization_id, type, payload, correlation_id, created_at) VALUES (@id, @org, 'audit.recorded', @payload::jsonb, @cid, @at)",
            session.Connection,
            session.Transaction);
        cmd.Parameters.AddWithValue("id", Guid.CreateVersion7());
        cmd.Parameters.AddWithValue("org", (object?)record.OrganizationId?.Value ?? DBNull.Value);
        cmd.Parameters.AddWithValue("payload", JsonSerializer.Serialize(new { action = record.Action, actor = record.Actor, target = record.Target, roles = record.Roles }));
        cmd.Parameters.AddWithValue("cid", record.CorrelationId);
        cmd.Parameters.AddWithValue("at", record.OccurredAt);
        await cmd.ExecuteNonQueryAsync(cancellationToken);
    }
}
