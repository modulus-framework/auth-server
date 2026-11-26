using System.Text.Json;
using Npgsql;

namespace Synvro.BuildingBlocks.Infrastructure.Persistence;

/// <summary>
/// An audit record written by a store that runs its own transaction, outside the command pipeline: sign-ins and sessions. Ids and fixed codes only, never anything a person typed or a token
/// (Constitution IV): <see cref="Methods"/> are authentication method names and <see cref="Failure"/> is a constant of the code that refused.
/// </summary>
public sealed record AuditEntry(string Action, string ActorType, Guid? ActorId, string? TargetType = null, Guid? TargetId = null)
{
    public const string Succeeded = "success";
    public const string Failed = "failure";

    public string Outcome { get; init; } = Succeeded;

    public IReadOnlyList<string>? Methods { get; init; }

    public string? Failure { get; init; }
}

public static class OutboxAudit
{
    /// <summary>Appends the record in the caller's transaction, so it commits or rolls back with what it describes (Constitution V). Module 015 stores it as that transaction commits.</summary>
    public static async Task AppendAsync(NpgsqlConnection connection, NpgsqlTransaction transaction, Guid organizationId, AuditEntry entry, string? correlationId, DateTimeOffset occurredAt, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(entry);
        await using var insert = new NpgsqlCommand(
            "INSERT INTO core.outbox_messages (id, organization_id, type, payload, correlation_id, created_at) VALUES (@id, @org, 'audit.recorded', @payload::jsonb, @cid, @at)",
            connection,
            transaction);
        insert.Parameters.AddWithValue("id", Guid.CreateVersion7());
        insert.Parameters.AddWithValue("org", organizationId);
        insert.Parameters.AddWithValue("payload", JsonSerializer.Serialize(new
        {
            action = entry.Action,
            actor = new { Type = entry.ActorType, Id = entry.ActorId },
            target = entry.TargetType is null ? null : new { Type = entry.TargetType, Id = entry.TargetId },
            outcome = entry.Outcome,
            methods = entry.Methods,
            failure = entry.Failure,
        }));
        insert.Parameters.AddWithValue("cid", correlationId ?? Guid.CreateVersion7().ToString("N"));
        insert.Parameters.AddWithValue("at", occurredAt);
        await insert.ExecuteNonQueryAsync(cancellationToken);
    }
}
