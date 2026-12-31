namespace Synvro.Modules.Protocol.Contracts;

/// <summary>One claim a granted scope adds to tokens: the value of the user attribute <c>Attribute</c>, or the fixed JSON value <c>ValueJson</c>.</summary>
public sealed record MappedClaim(string Claim, string? Attribute, string? ValueJson);

/// <summary>
/// What the protocol layer needs from module 008 about claim mappings (FR-APP-005, FR-OID-004), read in the given organization only. Without an implementation no scope adds a claim.
/// </summary>
public interface IScopeClaimDirectory
{
    Task<IReadOnlyList<MappedClaim>> ForScopesAsync(Guid organizationId, IReadOnlyCollection<string> scopes, CancellationToken cancellationToken);
}
