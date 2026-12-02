using Synvro.Modules.Consent.Contracts;

namespace Synvro.Modules.Consent.Application;

/// <summary>Persistence of consents. Each call is its own transaction in one organization, audited in that transaction.</summary>
public interface IConsentStore
{
    Task GrantAsync(Guid organizationId, Guid userId, Guid applicationId, IReadOnlyList<string> scopes, DateTimeOffset grantedAt, DateTimeOffset? expiresAt, CancellationToken cancellationToken);

    Task<IReadOnlyList<OwnConsent>> ListLiveAsync(Guid organizationId, Guid userId, DateTimeOffset now, CancellationToken cancellationToken);

    /// <summary>Ends the live consent and audits it as the person, in one transaction; false when there is none.</summary>
    Task<bool> RevokeAsync(Guid organizationId, Guid userId, Guid applicationId, DateTimeOffset now, CancellationToken cancellationToken);
}

/// <summary>The consent rules. Scope names are kept as given, de-duplicated and ordered; an empty set is not a consent.</summary>
public sealed class ConsentService(IConsentStore store, TimeProvider time) : IAccountConsents, IConsentGrants
{
    public Task<IReadOnlyList<OwnConsent>> ListAsync(Guid organizationId, Guid userId, CancellationToken cancellationToken) =>
        store.ListLiveAsync(organizationId, userId, time.GetUtcNow(), cancellationToken);

    public Task<bool> RevokeAsync(Guid organizationId, Guid userId, Guid applicationId, CancellationToken cancellationToken) =>
        store.RevokeAsync(organizationId, userId, applicationId, time.GetUtcNow(), cancellationToken);

    public Task GrantAsync(Guid organizationId, Guid userId, Guid applicationId, IReadOnlyList<string> scopes, DateTimeOffset? expiresAt, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(scopes);
        var granted = scopes.Where(s => !string.IsNullOrWhiteSpace(s)).Distinct(StringComparer.Ordinal).Order(StringComparer.Ordinal).ToArray();
        return granted.Length == 0
            ? throw new ArgumentException("A consent grants at least one scope.", nameof(scopes))
            : store.GrantAsync(organizationId, userId, applicationId, granted, time.GetUtcNow(), expiresAt, cancellationToken);
    }
}
