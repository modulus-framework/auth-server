namespace Synvro.Modules.OrganizationTenancy.Contracts;

/// <summary>
/// The sign-in rules an organization has chosen (FR-RLM-005), for module 009 at login. Read-only; fails closed: an unknown organization or an unreadable setting is an error, never "not required".
/// </summary>
public interface IOrganizationAuthPolicy
{
    /// <summary>True when every user of the organization must use a second factor (<c>settings.mfa.required</c>).</summary>
    Task<bool> IsMfaRequiredAsync(Guid organizationId, CancellationToken cancellationToken);
}
