using System.Text.Json;
using Npgsql;
using Synvro.BuildingBlocks.Application.Commands;

namespace Synvro.BuildingBlocks.Infrastructure.Persistence;

/// <summary>
/// Writes the audit record of a privileged command into the transactional outbox, in the same transaction as the change (Constitution V). Module 015 consumes
/// <c>audit.recorded</c> events and owns the audit store. The payload carries the action, the actor, what was acted on, role references and claim mapping names; the record of a refused attempt also its outcome and reason code.
/// </summary>
public sealed class OutboxAuditWriter(IDbSession session) : IAuditWriter
{
    public async Task WriteAsync(AuditRecord record, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(record);
        await AuditOutbox.InsertAsync(session.Connection, session.Transaction!, AuditOutbox.Recorded, record.OrganizationId?.Value,
            JsonSerializer.Serialize(new { action = record.Action, actor = record.Actor, target = record.Target, roles = record.Roles, claims = record.Claims, outcome = record.Refusal is null ? null : "denied", failure = record.Refusal }), record.CorrelationId, record.OccurredAt, cancellationToken);
    }
}
