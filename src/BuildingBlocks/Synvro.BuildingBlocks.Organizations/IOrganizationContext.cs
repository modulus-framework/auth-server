namespace Synvro.BuildingBlocks.Organizations;

/// <summary>
/// The organization of the current request or job. Populated by organization resolution (module 001) or explicitly by a job.
/// Code that needs an organization and has no context fails closed (Constitution I).
/// </summary>
public interface IOrganizationContext
{
    OrganizationId OrganizationId { get; }

    string Slug { get; }

    Uri Issuer { get; }
}
