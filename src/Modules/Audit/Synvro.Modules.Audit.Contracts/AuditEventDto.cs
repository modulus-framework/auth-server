using System.Text.Json;
using System.Text.Json.Serialization;

namespace Synvro.Modules.Audit.Contracts;

/// <summary>
/// <c>AuditEvent</c> of the contract. <paramref name="Ip"/> is absent when the record never had a client address or it has been erased. The hashes are lower-case hex.
/// </summary>
public sealed record AuditEventDto(
    Guid Id,
    DateTimeOffset OccurredAt,
    string ActorType,
    [property: JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] Guid? ActorId,
    string Action,
    [property: JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] string? TargetType,
    [property: JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] string? TargetId,
    string Outcome,
    string CorrelationId,
    [property: JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] string? Ip,
    JsonElement Data,
    string Hash,
    string PrevHash);

/// <summary><c>PageAuditEvent</c> of the contract: newest first; <paramref name="NextCursor"/> is null on the last page.</summary>
public sealed record AuditEventPage(IReadOnlyList<AuditEventDto> Items, string? NextCursor);
