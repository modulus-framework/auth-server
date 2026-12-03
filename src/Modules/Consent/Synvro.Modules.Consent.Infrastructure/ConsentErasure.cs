using Synvro.BuildingBlocks.Application.Commands;

namespace Synvro.Modules.Consent.Infrastructure;

/// <summary>Module 012's data step of the erasure of an organization (FR-RLM-010).</summary>
public static class ConsentErasure
{
    public static IOrganizationErasureStep Step { get; } = new OrganizationErasureStep("consent",
    [
        new("consent.user_consents", ["id"]),
        new("consent.decisions", ["id"]),
    ]);
}
