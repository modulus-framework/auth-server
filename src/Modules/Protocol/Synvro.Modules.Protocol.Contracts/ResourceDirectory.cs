namespace Synvro.Modules.Protocol.Contracts;

/// <summary>
/// What the protocol layer needs from module 008 about resources (FR-OID-004, FR-OID-010; owner decision 2026-12-08, <c>proposal-resource-audiences.md</c>), read in the given
/// organization only. Without an implementation no token gets a resource audience and no client may introspect for a resource.
/// </summary>
public interface IResourceDirectory
{
    /// <summary>The identifiers of the resources that own any of <paramref name="scopes"/>, read now (so a deleted resource is gone from the next token).</summary>
    Task<IReadOnlyList<string>> AudiencesForScopesAsync(Guid organizationId, IReadOnlyCollection<string> scopes, CancellationToken cancellationToken);

    /// <summary>True when <paramref name="clientId"/> is the introspection client of a resource whose identifier is one of <paramref name="audiences"/>.</summary>
    Task<bool> MayIntrospectAsync(Guid organizationId, string clientId, IReadOnlyCollection<string> audiences, CancellationToken cancellationToken);
}
