using Synvro.BuildingBlocks.Application.Commands;

namespace Synvro.Modules.Protocol.Infrastructure;

/// <summary>Module 007's data step of the erasure of an organization (FR-RLM-010), children before parents.</summary>
public static class ProtocolErasure
{
    public static IOrganizationErasureStep Step { get; } = new OrganizationErasureStep("protocol",
    [
        new("protocol.pending_logouts", ["id"]),
        new("protocol.backchannel_logout_deliveries", ["id"]),
        new("protocol.consumed_tokens", ["token_id"]),
        new("protocol.oidc_tokens", ["id"]),
        new("protocol.oidc_authorizations", ["id"]),
        new("protocol.oidc_scopes", ["id"]),
        new("protocol.oidc_applications", ["id"]),
    ]);
}
