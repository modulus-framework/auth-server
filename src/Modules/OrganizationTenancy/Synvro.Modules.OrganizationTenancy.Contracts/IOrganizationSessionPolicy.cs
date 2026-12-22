namespace Synvro.Modules.OrganizationTenancy.Contracts;

/// <summary>
/// How long after sign-in a session of the organization may live (FR-SES-002, <c>settings.session.absoluteLifetimeMinutes</c>), for module 011. It is the organization's setting,
/// never above the platform's ceiling. Read-only; fails closed: an unknown organization or an unreadable setting is an error, never a longer session.
/// </summary>
public interface IOrganizationSessionPolicy
{
    /// <summary>The lifetime of an organization that never chose one.</summary>
    const int DefaultAbsoluteMinutes = 720;

    Task<TimeSpan> AbsoluteLifetimeAsync(Guid organizationId, CancellationToken cancellationToken);

    /// <summary>
    /// How many live sessions one person may hold in the organization and what happens at the limit (FR-SES-002, <c>settings.session.maxConcurrentSessions</c> and
    /// <c>concurrentSessionStrategy</c>). Null when the organization set no limit (the default). A default of null is for test doubles; the real reader answers or fails.
    /// </summary>
    /// <summary>The smallest idle timeout the settings accept.</summary>
    const int MinIdleMinutes = 5;

    /// <summary>
    /// How long a session may go unused (FR-SES-002, <c>settings.session.idleTimeoutMinutes</c>), never above the platform's ceiling; null when the organization chose none, and the host's default applies.
    /// Fails closed like the lifetime. A default of null is for test doubles.
    /// </summary>
    Task<TimeSpan?> IdleTimeoutAsync(Guid organizationId, CancellationToken cancellationToken) => Task.FromResult<TimeSpan?>(null);

    Task<ConcurrentSessionLimit?> ConcurrentLimitAsync(Guid organizationId, CancellationToken cancellationToken) => Task.FromResult<ConcurrentSessionLimit?>(null);
}

/// <summary>At the limit a new sign-in either ends the person's oldest sessions or is refused.</summary>
public enum ConcurrentSessionStrategy
{
    EvictOldest,
    Block,
}

public sealed record ConcurrentSessionLimit(int Max, ConcurrentSessionStrategy Strategy)
{
    /// <summary>The settings accept 1 to this many; more is no limit worth having.</summary>
    public const int MaxAllowed = 100;

    public const string EvictOldestName = "evict-oldest";

    public const string BlockName = "block";
}
