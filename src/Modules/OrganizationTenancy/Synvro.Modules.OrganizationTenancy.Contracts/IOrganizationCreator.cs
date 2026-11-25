using Synvro.BuildingBlocks.Domain;

namespace Synvro.Modules.OrganizationTenancy.Contracts;

/// <summary>
/// What other modules may ask of module 001: create the <b>Platform Organization</b> during first-run setup (module 002, FR-PLT-002). It runs inside the caller's unit of work
/// so the organization and the setup completion commit together, and it starts the normal provisioning saga: there is no special case for the platform organization except
/// that its reserved slug <c>platform</c> is allowed.
/// </summary>
public interface IOrganizationCreator
{
    Task<Result<OrganizationDto>> CreatePlatformOrganizationAsync(string name, string primaryHostname, CancellationToken cancellationToken);
}
