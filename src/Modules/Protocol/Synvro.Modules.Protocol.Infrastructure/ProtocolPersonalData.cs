using Synvro.BuildingBlocks.Application.Commands;

namespace Synvro.Modules.Protocol.Infrastructure;

/// <summary>Module 007's part (FR-USR-009): every family and token of the person ends. Nothing of them is exported.</summary>
public static class ProtocolPersonalData
{
    public static PersonalDataStep Step { get; } = new("protocol",
        null,
        [
        "UPDATE protocol.oidc_authorizations SET status = 'revoked' WHERE subject = @u::text AND status IS DISTINCT FROM 'revoked'",
        "UPDATE protocol.oidc_tokens SET status = 'revoked', payload = NULL WHERE subject = @u::text AND status IS DISTINCT FROM 'revoked'",
        ]);
}
