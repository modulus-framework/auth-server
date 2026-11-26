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
}
