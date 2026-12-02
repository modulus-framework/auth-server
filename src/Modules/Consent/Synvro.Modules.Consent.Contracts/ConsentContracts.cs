namespace Synvro.Modules.Consent.Contracts;

/// <summary>What a person granted to an application: the granted scopes, distinct from the requested ones (FR-CNS-001). Ids only; the application's name is looked up where it is shown.</summary>
public sealed record OwnConsent(Guid Id, Guid ApplicationId, IReadOnlyList<string> Scopes, DateTimeOffset GrantedAt, DateTimeOffset? ExpiresAt);

/// <summary>
/// A person's own consents (FR-CNS-003). The user is the caller, never taken from a request; every call is scoped to one organization. Revoking ends the consent and what depends on it
/// (the application's authorizations and refresh tokens for that person) and is audited as the person.
/// </summary>
public interface IAccountConsents
{
    /// <summary>The person's consents that are neither revoked nor expired, newest first, at most 100.</summary>
    Task<IReadOnlyList<OwnConsent>> ListAsync(Guid organizationId, Guid userId, CancellationToken cancellationToken);

    /// <summary>False when the person has no live consent for that application.</summary>
    Task<bool> RevokeAsync(Guid organizationId, Guid userId, Guid applicationId, CancellationToken cancellationToken);
}

/// <summary>Records what a person granted (FR-CNS-001): the consent screen of the authorization flow calls it. A new grant for the same application replaces the earlier live one.</summary>
public interface IConsentGrants
{
    Task GrantAsync(Guid organizationId, Guid userId, Guid applicationId, IReadOnlyList<string> scopes, DateTimeOffset? expiresAt, CancellationToken cancellationToken);
}
