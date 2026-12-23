namespace Synvro.Modules.OidcFederation.Contracts;

/// <summary>A provider a person may sign in with, for the button on the sign-in page.</summary>
public sealed record FederationButton(string Alias, string DisplayName);

/// <summary>Where to send the browser, and the value its cookie must hold until it comes back.</summary>
public sealed record FederationStart(Uri? Redirect, string? Binder, string ProviderName)
{
    /// <summary>The provider does not answer: nothing was started (AS-FED-09).</summary>
    public bool Unavailable => Redirect is null;
}

/// <summary>How a return from a provider ended.</summary>
public abstract record FederationResult
{
    private FederationResult()
    {
    }

    /// <summary>The provider account is linked to this person. This organization's own second step and session rules still apply.</summary>
    public sealed record SignedIn(Guid UserId, string ReturnUrl) : FederationResult;

    /// <summary>The provider account is linked to nobody: the person has to sign in here first. <see cref="LinkToken"/> goes into that one form, never into a cookie.</summary>
    public sealed record LinkNeeded(string LinkToken, string ReturnUrl, string ProviderName, string? Account) : FederationResult;

    /// <summary>Every refusal looks the same to the person (AS-FED-02). <see cref="ReturnUrl"/> is null when the browser's own start is not known.</summary>
    public sealed record Failed(string? ReturnUrl) : FederationResult;
}

public sealed record LinkedAccount(Guid Id, string Alias, string DisplayName, string SubjectHash, DateTimeOffset LinkedAt);

public enum UnlinkOutcome
{
    Unlinked,
    NotFound,

    /// <summary>Without this link the person could not sign in at all (FR-FED-004).</summary>
    LastCredential,
}

/// <summary>A person's own links, for the account API (FR-FED-004). The person comes from the token, never from the request.</summary>
public interface IAccountLinks
{
    Task<IReadOnlyList<LinkedAccount>> ListAsync(Guid organizationId, Guid userId, CancellationToken cancellationToken);

    Task<UnlinkOutcome> UnlinkAsync(Guid organizationId, Guid userId, Guid linkId, CancellationToken cancellationToken);
}

/// <summary>Sign-in with an external provider (FR-FED-002, FR-FED-003), as the sign-in pages use it. Every call is for one organization.</summary>
public interface IFederatedSignIn
{
    Task<IReadOnlyList<FederationButton>> ProvidersAsync(Guid organizationId, CancellationToken cancellationToken);

    /// <param name="returnUrl">Already checked by the caller to lead only to this host.</param>
    Task<FederationStart?> StartAsync(Guid organizationId, string alias, Uri organizationBase, string returnUrl, CancellationToken cancellationToken);

    Task<FederationResult> CompleteAsync(Guid organizationId, string alias, Uri organizationBase, string? binder, string? state, string? code, string? error, string? issuer, CancellationToken cancellationToken);

    /// <summary>The person has signed in with the form that offered the link and needs no second step: the link is made.</summary>
    Task LinkAsync(Guid organizationId, string linkToken, Guid userId, CancellationToken cancellationToken);

    /// <summary>The same person still has a second step: the link waits for that challenge and no other sign-in.</summary>
    Task HoldLinkAsync(Guid organizationId, string linkToken, Guid userId, string challenge, CancellationToken cancellationToken);

    /// <summary>Remembers that the first step behind this second-step challenge was a provider and not a password.</summary>
    Task MarkChallengeAsync(Guid organizationId, Guid userId, string challenge, CancellationToken cancellationToken);

    /// <summary>After the second step succeeded: makes a held link, and says whether the first step was a provider.</summary>
    Task<bool> CompleteChallengeAsync(Guid organizationId, Guid userId, string? challenge, CancellationToken cancellationToken);
}
