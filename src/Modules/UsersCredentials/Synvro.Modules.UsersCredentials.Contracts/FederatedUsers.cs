namespace Synvro.Modules.UsersCredentials.Contracts;

/// <summary>What sign-in with an external provider needs of module 004 (FR-FED-003). Called inside the caller's unit of work.</summary>
public interface IFederatedUsers
{
    /// <summary>Active and not locked: the same people a password would sign in.</summary>
    Task<bool> CanSignInAsync(Guid organizationId, Guid userId, CancellationToken cancellationToken);

    /// <summary>Whether the account has a password it could sign in with.</summary>
    Task<bool> HasPasswordAsync(Guid organizationId, Guid userId, CancellationToken cancellationToken);

    /// <summary>Sets these custom attributes and leaves the others. False, and nothing written, when the result would break the attribute limits.</summary>
    Task<bool> SetAttributesAsync(Guid organizationId, Guid userId, IReadOnlyDictionary<string, System.Text.Json.JsonElement> attributes, CancellationToken cancellationToken);

    Task RecordSignInAsync(Guid organizationId, Guid userId, CancellationToken cancellationToken);

    /// <summary>
    /// A new Active account without a password, its address verified because the provider vouched for it. Null when any account of the organization already has the address or the name,
    /// verified or not: there is never a second account for one address.
    /// </summary>
    Task<Guid?> CreateAsync(Guid organizationId, string email, string? displayName, CancellationToken cancellationToken);
}
