namespace Synvro.Modules.Consent.Contracts;

/// <summary>One authorization request as consent sees it. <c>Mode</c> is the application's consent mode; <c>RequestKey</c> identifies exactly this request, so a decision made for it serves no other.</summary>
public sealed record ConsentRequest(Guid OrganizationId, Guid UserId, Guid SessionId, Guid ApplicationId, string Mode, IReadOnlyList<string> RequestedScopes, string RequestKey, bool PromptConsent);

public enum ConsentOutcome
{
    Granted,
    Ask,
    Denied,
}

/// <summary><c>Scopes</c>: what the tokens may carry when granted, what the screen must offer when asking, empty when denied.</summary>
public sealed record ConsentAnswer(ConsentOutcome Outcome, IReadOnlyList<string> Scopes);

/// <summary><c>Decision</c> is a single-use value for the browser; <c>Narrowed</c> says the new consent covers less than the earlier one, so the application's earlier tokens must end.</summary>
public sealed record ConsentDecision(string Decision, bool Narrowed);

/// <summary>Consent in the authorization flow (FR-CNS-001, FR-CNS-002). System clients are never passed here.</summary>
public interface IAuthorizationConsent
{
    /// <summary>The cookie that carries a decision from the screen back to the authorization endpoint.</summary>
    const string DecisionCookie = "__Host-synvro_consent";

    static readonly TimeSpan DecisionLifetime = TimeSpan.FromMinutes(5);

    /// <summary>The answer for this request, using up <paramref name="decision"/> when it belongs to it. Records the consent of an implicit application.</summary>
    Task<ConsentAnswer> EvaluateAsync(ConsentRequest request, string? decision, CancellationToken cancellationToken);

    /// <summary>
    /// Whether the person's consent to the application is still live and holds every one of <paramref name="scopes"/>. Asked at each exchange, so that an expired or revoked consent ends
    /// the grant even where the tokens were not revoked. Not for system clients.
    /// </summary>
    Task<bool> StillGrantedAsync(Guid organizationId, Guid userId, Guid applicationId, IReadOnlyList<string> scopes, CancellationToken cancellationToken);

    /// <summary>The scopes the screen must offer for this request; empty when it has nothing to ask.</summary>
    Task<IReadOnlyList<string>> ToAskAsync(ConsentRequest request, CancellationToken cancellationToken);

    /// <summary>Records what the person chose among the offered scopes; null <paramref name="approved"/> means they refused, which changes no earlier consent.</summary>
    Task<ConsentDecision> DecideAsync(ConsentRequest request, IReadOnlyList<string>? approved, CancellationToken cancellationToken);
}
