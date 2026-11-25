namespace Synvro.Modules.OrganizationTenancy.Contracts;

/// <summary>
/// What background jobs of other modules may ask of module 001: the ids of all organizations, whatever their status (data of a suspended or archived organization still needs its
/// retention applied). Ids only; read-only, cross-organization by design (platform role, ADR-002 constraint 5).
/// </summary>
public interface IOrganizationLister
{
    Task<IReadOnlyList<Guid>> ListIdsAsync(CancellationToken cancellationToken);
}
