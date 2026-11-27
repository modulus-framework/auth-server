using System.Text.Json.Serialization;

namespace Synvro.Modules.Audit.Contracts;

/// <summary><c>VerifyResult</c> of the contract. <paramref name="Verified"/> true does not by itself mean an anchor confirmed the chain: that is <paramref name="AnchorMatch"/>.</summary>
public sealed record VerifyResultDto(
    bool Verified,
    DateTimeOffset From,
    DateTimeOffset To,
    long EventsChecked,
    [property: JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] Guid? FirstBrokenEventId,
    bool AnchorMatch);
