namespace Synvro.Modules.OrganizationTenancy.Contracts;

/// <summary>What an organization requires of a password chosen from now on.</summary>
/// <param name="HistoryCount">How many of the user's latest passwords, the current one included, may not be chosen again.</param>
/// <param name="Names">The organization's slug and display name, which a password may not contain.</param>
public sealed record OrganizationPasswordRules(int MinimumLength, int HistoryCount, IReadOnlyList<string> Names);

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

    /// <summary>The security baseline's number of latest passwords that may not be reused.</summary>
    const int HistoryFloor = 5;

    /// <summary>The most an organization may ask for in <c>settings.password.historyCount</c>: each one is a slow hash to compare at a reset.</summary>
    const int HistoryCeiling = 24;

    /// <summary>All the rules at once, for whoever is about to set a password.</summary>
    Task<OrganizationPasswordRules> RulesAsync(Guid organizationId, CancellationToken cancellationToken);
}
