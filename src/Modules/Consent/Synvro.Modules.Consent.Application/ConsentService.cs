using Synvro.Modules.Consent.Contracts;

namespace Synvro.Modules.Consent.Application;

/// <summary>Persistence of consents. Each call is its own transaction in one organization, audited in that transaction.</summary>
public interface IConsentStore
{
    Task GrantAsync(Guid organizationId, Guid userId, Guid applicationId, IReadOnlyList<string> scopes, DateTimeOffset grantedAt, DateTimeOffset? expiresAt, CancellationToken cancellationToken);

    Task<IReadOnlyList<OwnConsent>> ListLiveAsync(Guid organizationId, Guid userId, DateTimeOffset now, CancellationToken cancellationToken);

    /// <summary>The scopes of the live consent for one application; empty when there is none.</summary>
    Task<IReadOnlyList<string>> FindLiveAsync(Guid organizationId, Guid userId, Guid applicationId, DateTimeOffset now, CancellationToken cancellationToken);

    /// <summary>Ends the live consent and audits it as the person, in one transaction; false when there is none.</summary>
    Task<bool> RevokeAsync(Guid organizationId, Guid userId, Guid applicationId, DateTimeOffset now, CancellationToken cancellationToken);
}

/// <summary>A single-use decision as stored: the hash of the browser's value, what it is bound to, and the scopes it grants (none: refused).</summary>
public sealed record PendingDecision(byte[] TokenHash, Guid SessionId, Guid ApplicationId, byte[] RequestHash, IReadOnlyList<string> Scopes, DateTimeOffset ExpiresAt);

/// <summary>Persistence of the decisions between the consent screen and the authorization endpoint.</summary>
public interface IConsentDecisionStore
{
    /// <summary>Keeps the decision and drops the person's expired ones.</summary>
    Task AddAsync(Guid organizationId, Guid userId, PendingDecision decision, DateTimeOffset now, CancellationToken cancellationToken);

    /// <summary>Removes and returns the scopes of the decision that matches all of it and has not expired; null when there is none. At most one caller gets it.</summary>
    Task<IReadOnlyList<string>?> TakeAsync(Guid organizationId, Guid userId, byte[] tokenHash, Guid sessionId, Guid applicationId, byte[] requestHash, DateTimeOffset now, CancellationToken cancellationToken);
}

/// <summary>The rules of the authorization flow (FR-CNS-001, FR-CNS-002). A consent lasts <see cref="Lifetime"/> (owner decision, 2026-12-03).</summary>
public sealed class AuthorizationConsentService(IConsentStore consents, IConsentDecisionStore decisions, TimeProvider time) : IAuthorizationConsent
{
    public static readonly TimeSpan Lifetime = TimeSpan.FromDays(365);

    private const string Implicit = "implicit";
    private const string Required = "required";

    public async Task<ConsentAnswer> EvaluateAsync(ConsentRequest request, string? decision, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(request);
        var now = time.GetUtcNow();
        if (!string.IsNullOrEmpty(decision)
            && await decisions.TakeAsync(request.OrganizationId, request.UserId, Hash(decision), request.SessionId, request.ApplicationId, Hash(request.RequestKey), now, cancellationToken) is { } chosen)
        {
            var scopes = request.RequestedScopes.Intersect(chosen, StringComparer.Ordinal).ToList();
            return scopes.Count == 0 ? new(ConsentOutcome.Denied, []) : new(ConsentOutcome.Granted, scopes);
        }

        if (request.Mode == Implicit)
        {
            var live = await LiveScopesAsync(request, now, cancellationToken);
            if (request.RequestedScopes.Count > 0 && request.RequestedScopes.Any(s => !live.Contains(s)))
            {
                await consents.GrantAsync(request.OrganizationId, request.UserId, request.ApplicationId, Ordered(live.Concat(request.RequestedScopes)), now, now + Lifetime, cancellationToken);
            }

            return new(ConsentOutcome.Granted, request.RequestedScopes);
        }

        var ask = await ToAskAsync(request, cancellationToken);
        return ask.Count > 0 ? new(ConsentOutcome.Ask, ask) : new(ConsentOutcome.Granted, request.RequestedScopes);
    }

    public async Task<bool> StillGrantedAsync(Guid organizationId, Guid userId, Guid applicationId, IReadOnlyList<string> scopes, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(scopes);
        var live = await consents.FindLiveAsync(organizationId, userId, applicationId, time.GetUtcNow(), cancellationToken);
        return live.Count > 0 && scopes.All(s => live.Contains(s, StringComparer.Ordinal));
    }

    public async Task<IReadOnlyList<string>> ToAskAsync(ConsentRequest request, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(request);
        if (request.Mode == Implicit)
        {
            return [];
        }

        // Any mode other than "required" asks for everything every time, so an unknown mode never skips the screen.
        if (request.Mode != Required || request.PromptConsent)
        {
            return request.RequestedScopes;
        }

        var live = await LiveScopesAsync(request, time.GetUtcNow(), cancellationToken);
        return [.. request.RequestedScopes.Where(s => !live.Contains(s))];
    }

    public async Task<ConsentDecision> DecideAsync(ConsentRequest request, IReadOnlyList<string>? approved, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(request);
        var now = time.GetUtcNow();
        var narrowed = false;
        IReadOnlyList<string> result = [];
        if (approved is not null)
        {
            var offered = await ToAskAsync(request, cancellationToken);
            var live = await LiveScopesAsync(request, now, cancellationToken);
            var grant = Ordered(live.Except(offered, StringComparer.Ordinal).Concat(offered.Intersect(approved, StringComparer.Ordinal)));
            narrowed = live.Except(grant, StringComparer.Ordinal).Any();
            result = [.. request.RequestedScopes.Intersect(grant, StringComparer.Ordinal)];
            if (grant.Length > 0)
            {
                await consents.GrantAsync(request.OrganizationId, request.UserId, request.ApplicationId, grant, now, now + Lifetime, cancellationToken);
            }
            else if (live.Count > 0)
            {
                await consents.RevokeAsync(request.OrganizationId, request.UserId, request.ApplicationId, now, cancellationToken);
            }
        }

        var token = Convert.ToHexString(System.Security.Cryptography.RandomNumberGenerator.GetBytes(32));
        await decisions.AddAsync(request.OrganizationId, request.UserId, new(Hash(token), request.SessionId, request.ApplicationId, Hash(request.RequestKey), result, now + IAuthorizationConsent.DecisionLifetime), now, cancellationToken);
        return new(token, narrowed);
    }

    private async Task<HashSet<string>> LiveScopesAsync(ConsentRequest request, DateTimeOffset now, CancellationToken cancellationToken) =>
        (await consents.FindLiveAsync(request.OrganizationId, request.UserId, request.ApplicationId, now, cancellationToken)).ToHashSet(StringComparer.Ordinal);

    private static string[] Ordered(IEnumerable<string> scopes) => [.. scopes.Distinct(StringComparer.Ordinal).Order(StringComparer.Ordinal)];

    private static byte[] Hash(string value) => System.Security.Cryptography.SHA256.HashData(System.Text.Encoding.UTF8.GetBytes(value));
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
