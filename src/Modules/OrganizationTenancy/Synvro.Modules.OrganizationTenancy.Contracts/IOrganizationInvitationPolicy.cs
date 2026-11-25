namespace Synvro.Modules.OrganizationTenancy.Contracts;

/// <summary>How long an invitation the organization sends stays valid (<c>settings.registration.invitationLifetimeDays</c>, 1 to 7, default 7). Read-only, for module 004.</summary>
public interface IOrganizationInvitationPolicy
{
    public const int DefaultDays = 7;

    public const int MinDays = 1;

    public const int MaxDays = 7;

    /// <summary>The configured lifetime. A missing or out-of-range value (which validation prevents) gives the 7-day default, never a longer time.</summary>
    Task<TimeSpan> LifetimeAsync(Guid organizationId, CancellationToken cancellationToken);
}
