using Synvro.BuildingBlocks.Application.Commands;

namespace Synvro.Bff;

/// <summary>The Console sessions of an erased organization (FR-RLM-010). They are chosen by time, so that the erasing role cannot read their hashes.</summary>
public static class BffErasure
{
    public static IOrganizationErasureStep Step { get; } = new OrganizationErasureStep("console-sessions",
    [
        new("bff.sessions", ["created_at"]),
    ]);
}
