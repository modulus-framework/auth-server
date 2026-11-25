using Synvro.Modules.OrganizationTenancy.Contracts;
using Synvro.Modules.OrganizationTenancy.Domain;

namespace Synvro.Modules.OrganizationTenancy.Application;

internal static class OrganizationMapper
{
    public static OrganizationDto ToDto(Organization o) => new(
        o.Id.Value,
        o.Slug.Value,
        o.Name,
        o.Status.ToString(),
        o.PrimaryHostname.Value,
        o.Issuer.ToString(),
        o.StatusReason,
        o.CreatedAt,
        o.UpdatedAt);
}
