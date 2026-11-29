namespace Synvro.Modules.OrganizationTenancy.Contracts;

/// <summary>Where an organization's own pages are, for a module that builds a link outside a request (an outbox consumer). Read-only; only for an <c>Active</c> organization.</summary>
public interface IOrganizationIssuers
{
    Task<Uri?> FindActiveAsync(Guid organizationId, CancellationToken cancellationToken);
}
