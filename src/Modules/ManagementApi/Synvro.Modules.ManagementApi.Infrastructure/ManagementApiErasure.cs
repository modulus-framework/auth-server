using Synvro.BuildingBlocks.Application.Commands;

namespace Synvro.Modules.ManagementApi.Infrastructure;

/// <summary>Module 016's data step of the erasure of an organization (FR-RLM-010). Deliveries first: they hang on their webhook.</summary>
public static class ManagementApiErasure
{
    public static IOrganizationErasureStep Step { get; } = new OrganizationErasureStep("webhooks",
    [
        new("api.webhook_deliveries", ["id"]),
        new("api.webhooks", ["id"]),
        new("api.report_jobs", ["id"]),
    ]);
}
