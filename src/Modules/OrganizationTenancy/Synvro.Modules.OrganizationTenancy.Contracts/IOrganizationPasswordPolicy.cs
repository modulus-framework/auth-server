namespace Synvro.Modules.OrganizationTenancy.Contracts;

/// <summary>
/// The minimum length of a password chosen from now on (FR-USR-003, <c>settings.password.minLength</c>), for modules 004 and 009. It is the highest of the security baseline, the platform's minimum
/// and the organization's setting, so an organization can only make the rule stricter. Read-only; fails closed: an unknown organization or an unreadable setting is an error, never a weaker rule.
/// </summary>
public interface IOrganizationPasswordPolicy
{
    /// <summary>The security baseline's minimum (docs/architecture/security-baseline.md).</summary>
    const int Floor = 12;

    /// <summary>The minimum without any organization setting; first-run setup uses it, before the Platform Organization has settings.</summary>
    int PlatformMinimumLength { get; }

    Task<int> MinimumLengthAsync(Guid organizationId, CancellationToken cancellationToken);
}
