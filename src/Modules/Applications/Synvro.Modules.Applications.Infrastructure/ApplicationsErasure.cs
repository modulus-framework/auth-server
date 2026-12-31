using Synvro.BuildingBlocks.Application.Commands;

namespace Synvro.Modules.Applications.Infrastructure;

/// <summary>Module 008's data step of the erasure of an organization (FR-RLM-010), children before parents.</summary>
public static class ApplicationsErasure
{
    public static IOrganizationErasureStep Step { get; } = new OrganizationErasureStep("applications",
    [
        new("apps.application_credentials", ["id"]),
        new("apps.redirect_uris", ["id"]),
        new("apps.post_logout_uris", ["id"]),
        new("apps.allowed_origins", ["id"]),
        new("apps.application_scopes", ["application_id"]),
        new("apps.resource_scopes", ["resource_id"]),
        new("apps.resources", ["id"]),
        new("apps.scope_claims", ["id"]),
        new("apps.scopes", ["id"]),
        new("apps.applications", ["id"]),
    ]);
}
