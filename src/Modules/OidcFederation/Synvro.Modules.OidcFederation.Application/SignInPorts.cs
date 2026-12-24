using Synvro.Modules.OidcFederation.Domain;

namespace Synvro.Modules.OidcFederation.Application;

public enum SignInStateKind
{
    Redirect,
    Link,
    SecondStep,
}

/// <summary>Something in flight, found by the hash of a value only the browser holds.</summary>
public sealed record SignInState(Guid? ProviderId, Guid? UserId, string? Subject, string? ReturnUrl);

/// <summary>Persistence of links and sign-ins in flight. Every call runs inside a unit of work with the organization set for row-level security.</summary>
public interface ISignInStore
{
    Task AddStateAsync(Guid organizationId, SignInStateKind kind, byte[] keyHash, SignInState state, TimeSpan lifetime, byte[]? challengeHash, CancellationToken cancellationToken);

    /// <summary>Removes and returns it: each is good once. Null when there is none, or it has expired.</summary>
    Task<SignInState?> TakeStateAsync(SignInStateKind kind, byte[] keyHash, CancellationToken cancellationToken);

    /// <summary>Ties a waiting link to the person who signed in with its form, and to their second-step challenge.</summary>
    Task HoldLinkAsync(byte[] keyHash, Guid userId, byte[] challengeHash, CancellationToken cancellationToken);

    Task<SignInState?> TakeHeldLinkAsync(byte[] challengeHash, Guid userId, CancellationToken cancellationToken);

    Task<Guid?> FindUserAsync(Guid providerId, string subject, CancellationToken cancellationToken);

    /// <summary>False when the subject is linked already, or the person has a link to this provider.</summary>
    Task<bool> LinkAsync(Guid organizationId, Guid providerId, Guid userId, string subject, CancellationToken cancellationToken);

    Task SignedInAsync(Guid providerId, string subject, CancellationToken cancellationToken);

    /// <summary>The person's links, held against change until the transaction ends when <paramref name="forUpdate"/>, so two removals cannot both take the last one.</summary>
    Task<IReadOnlyList<ExternalAccount>> LinksOfAsync(Guid userId, bool forUpdate, CancellationToken cancellationToken);

    Task RemoveLinkAsync(Guid userId, Guid linkId, CancellationToken cancellationToken);
}

public sealed record ExternalAccount(Guid Id, string Alias, string DisplayName, string Subject, DateTimeOffset LinkedAt);

/// <summary>What a validated ID token says.</summary>
/// <param name="Claims">The claims with a single value (text, number or yes/no), for the mappers.</param>
public sealed record ExternalIdentity(string Subject, string? Email, bool EmailVerified, string? Name, IReadOnlyDictionary<string, System.Text.Json.JsonElement> Claims);

/// <summary>The server side of the provider: the code is exchanged and the ID token checked (FR-FED-002). Null for every failure; the reason is logged, never shown.</summary>
public interface IProviderClient
{
    /// <summary>Whether the provider answers: its signing keys can be fetched, or were recently.</summary>
    Task<bool> IsReachableAsync(StoredProvider provider, CancellationToken cancellationToken);

    Task<ExternalIdentity?> ExchangeAsync(StoredProvider provider, string code, string redirectUri, string codeVerifier, string nonce, CancellationToken cancellationToken);
}
