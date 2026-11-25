using Synvro.BuildingBlocks.Domain;
using Synvro.Modules.OrganizationTenancy.Contracts;

namespace Synvro.Modules.OrganizationTenancy.Application.Create;

public sealed class OrganizationCreator(CreateOrganizationHandler handler) : IOrganizationCreator
{
    public const string PlatformSlug = "platform";

    public Task<Result<OrganizationDto>> CreatePlatformOrganizationAsync(string name, string primaryHostname, CancellationToken cancellationToken) =>
        handler.CreateAsync(new CreateOrganizationCommand(name, PlatformSlug, primaryHostname, null), allowedReservedSlug: PlatformSlug, ownerEmail: null, cancellationToken);
}
