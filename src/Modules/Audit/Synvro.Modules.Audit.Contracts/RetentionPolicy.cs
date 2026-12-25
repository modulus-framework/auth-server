using System.Text.Json.Serialization;

namespace Synvro.Modules.Audit.Contracts;

public sealed record RetentionClassDto(string Class, int Days);

/// <summary><c>RetentionPolicy</c> of the contract. <c>Version</c> travels as the ETag.</summary>
public sealed record RetentionPolicyDto(
    IReadOnlyList<RetentionClassDto> Classes, bool LegalHold, [property: JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] string? LegalHoldReason, [property: JsonIgnore] int Version);
