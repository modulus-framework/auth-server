using Synvro.BuildingBlocks.Application.Commands;

namespace Synvro.Modules.KeyLifecycle.Infrastructure;

/// <summary>The database records of the keys (FR-RLM-010). The database lets the eraser delete them only once the keys are recorded as destroyed.</summary>
public static class KeyRecordsErasure
{
    public static IOrganizationErasureStep Step { get; } = new OrganizationErasureStep(ErasureStepNames.KeyRecords,
    [
        new("keys.platform_key_approvals", ["id"]),
        new("keys.key_events", ["id"]),
        new("keys.key_versions", ["id"]),
    ]);
}
