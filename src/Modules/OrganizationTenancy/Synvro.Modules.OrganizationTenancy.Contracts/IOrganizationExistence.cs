namespace Synvro.Modules.OrganizationTenancy.Contracts;

/// <summary>
/// Whether an organization exists, for platform commands that act on one named in the route. False for an unknown organization and for one whose erasure has started (nothing may be
/// written for it, FR-RLM-010). Read-only, cross-organization by design (platform role, ADR-002 constraint 5).
/// </summary>
public interface IOrganizationExistence
{
    Task<bool> ExistsAsync(Guid organizationId, CancellationToken cancellationToken);
}
