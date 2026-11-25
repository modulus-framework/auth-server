using System.Text.Json;
using Npgsql;
using Synvro.BuildingBlocks.Application;
using Synvro.BuildingBlocks.Application.Commands;
using Synvro.BuildingBlocks.Application.Events;
using Synvro.BuildingBlocks.Domain;

namespace Synvro.BuildingBlocks.Infrastructure.Persistence;

/// <summary>
/// Cross-organization access (ADR-002 constraint 5): <c>SET LOCAL ROLE synvro_platform</c> for the rest of the current transaction, where that role has only explicit
/// per-table policies and grants (no BYPASSRLS). Entering the scope writes an audit event in the same transaction. Only allow-listed code may call it
/// (architecture test <c>OrganizationAccessRules</c>).
/// </summary>
public sealed class PlatformScope(IDbSession session, IClock clock, ICorrelationContext correlation, ICurrentActor actor)
{
    public async Task EnterAsync(string reason, CancellationToken cancellationToken)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(reason);
        await using (var role = new NpgsqlCommand("SET LOCAL ROLE synvro_platform", session.Connection, session.Transaction))
        {
            await role.ExecuteNonQueryAsync(cancellationToken);
        }

        // Written as synvro_platform (its outbox policy accepts organization-less platform events); ids and the reason only.
        await using var audit = new NpgsqlCommand(
            "INSERT INTO core.outbox_messages (id, organization_id, type, payload, correlation_id, created_at) VALUES (@id, NULL, 'audit.platform_scope_entered', @payload::jsonb, @cid, @at)",
            session.Connection,
            session.Transaction);
        audit.Parameters.AddWithValue("id", Guid.CreateVersion7());
        audit.Parameters.AddWithValue("payload", JsonSerializer.Serialize(new { reason, actor = actor.Actor }));
        audit.Parameters.AddWithValue("cid", correlation.Id);
        audit.Parameters.AddWithValue("at", clock.UtcNow);
        await audit.ExecuteNonQueryAsync(cancellationToken);
    }
}
