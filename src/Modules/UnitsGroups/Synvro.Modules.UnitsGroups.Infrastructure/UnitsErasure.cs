using Synvro.BuildingBlocks.Application.Commands;

namespace Synvro.Modules.UnitsGroups.Infrastructure;

/// <summary>Module 005's data step of the erasure of an organization (FR-RLM-010), children before parents.</summary>
public static class UnitsErasure
{
    public static IOrganizationErasureStep Step { get; } = new OrganizationErasureStep("units",
    [
        new("units.units", ["id"]),
    ]);
}
