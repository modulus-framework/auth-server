namespace Synvro.Modules.Audit.Contracts;

/// <summary>One sign-in of a person, or an attempt refused for them, as the Account Portal shows it. No client address and no device: only when, how, and for a refusal a fixed reason code.</summary>
public sealed record OwnSignIn(DateTimeOffset At, string Outcome, IReadOnlyList<string> Methods, string? Failure);

/// <summary>A person's own recent sign-ins (FR-ACC-001), newest first. The user is the caller, never taken from the request; the organization comes from the request's context.</summary>
public interface IOwnSignInHistory
{
    Task<IReadOnlyList<OwnSignIn>> ListAsync(Guid userId, int limit, CancellationToken cancellationToken);
}
