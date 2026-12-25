using System.Text.Json;
using System.Text.Json.Serialization;

namespace Synvro.Modules.Audit.Contracts;

/// <summary>A security event (FR-AUD-005). <c>Subject</c> is an id or a key id; <c>Data</c> holds ids and counts only.</summary>
public sealed record SecurityEventDto(Guid Id, DateTimeOffset OccurredAt, string Type, string Severity, [property: JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] string? Subject, JsonElement Data);

public sealed record SecurityEventPage(IReadOnlyList<SecurityEventDto> Items, string? NextCursor);
