using Synvro.BuildingBlocks.Application.Commands;

namespace Synvro.Modules.UnitsGroups.Infrastructure;

/// <summary>Module 005's data step of the erasure of an organization (FR-RLM-010), children before parents.</summary>
public static class UnitsErasure
{
    public static IOrganizationErasureStep Step { get; } = new OrganizationErasureStep("units",
    [
        new("units.group_application_links", ["group_id", "application_id"]),
        new("units.unit_invitations", ["id"]),
        new("units.group_role_links", ["group_id", "role_ref"]),
        new("units.group_members", ["group_id", "user_id"]),
        new("units.groups", ["id"]),
        new("units.unit_members", ["unit_id", "user_id"]),
        new("units.units", ["id"]),
    ]);
}
