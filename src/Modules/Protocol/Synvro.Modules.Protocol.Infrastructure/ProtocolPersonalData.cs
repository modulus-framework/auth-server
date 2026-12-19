using Synvro.BuildingBlocks.Application.Commands;

namespace Synvro.Modules.Protocol.Infrastructure;

/// <summary>Module 007's part (FR-USR-009): every family and token of the person ends, and the live sessions are noted so that their applications can be told (AS-USR-54). Nothing of them is exported.</summary>
public static class ProtocolPersonalData
{
    public static PersonalDataStep Step { get; } = new("protocol",
        null,
        [
        // Before the families are revoked: afterwards nothing tells which were still alive.
        "INSERT INTO protocol.pending_logouts (organization_id, session_id, client_id, subject) SELECT a.organization_id, a.session_id, c.client_id, a.subject FROM protocol.oidc_authorizations a JOIN protocol.oidc_applications c ON c.id = a.application_id WHERE a.subject = @u::text AND a.status = 'valid' AND a.session_id IS NOT NULL AND c.client_id IS NOT NULL ON CONFLICT DO NOTHING",
        "UPDATE protocol.oidc_authorizations SET status = 'revoked' WHERE subject = @u::text AND status IS DISTINCT FROM 'revoked'",
        "UPDATE protocol.oidc_tokens SET status = 'revoked', payload = NULL WHERE subject = @u::text AND status IS DISTINCT FROM 'revoked'",
        ]);
}
