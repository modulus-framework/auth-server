namespace Synvro.Modules.Protocol.Contracts;

/// <summary>FR-APP-005: the permissions a scope asks a person to hold one of. Implemented by module 008.</summary>
public interface IScopeRequirements
{
    /// <summary>Only the scopes among <paramref name="scopes"/> that name any permission.</summary>
    Task<IReadOnlyDictionary<string, IReadOnlyList<string>>> ForScopesAsync(Guid organizationId, IReadOnlyCollection<string> scopes, CancellationToken cancellationToken);
}
