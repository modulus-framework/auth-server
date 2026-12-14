namespace Synvro.Modules.OrganizationTenancy.Contracts;

/// <summary>Whether an organization's data is under legal hold (FR-RLM-010), for jobs of other modules that remove data. Read-only, cross-organization by design.</summary>
public interface IOrganizationLegalHold
{
    Task<bool> IsHeldAsync(Guid organizationId, CancellationToken cancellationToken);
}
