using Synvro.BuildingBlocks.Application.Commands;

namespace Synvro.BuildingBlocks.Infrastructure.Persistence;

/// <summary>The shared tables of module 000 (FR-RLM-010): only delivered and dead-lettered events go, and the step waits for the others. Consumed event ids stay.</summary>
public static class CoreErasure
{
    public static IOrganizationErasureStep Step { get; } = new OrganizationErasureStep("events",
    [
        new("core.outbox_messages", ["id"], "t.state IN ('Dispatched', 'DeadLettered', 'Discarded')"),
        new("core.idempotency_keys", ["key"]),
    ]);
}
