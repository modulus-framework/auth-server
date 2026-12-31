using Synvro.BuildingBlocks.Application.Commands;

namespace Synvro.Modules.Consent.Infrastructure;

/// <summary>Module 009's part (FR-USR-009).</summary>
public static class ConsentPersonalData
{
    public static PersonalDataStep Step { get; } = new("consents",
        """
        SELECT coalesce(json_agg(json_build_object('applicationId', application_id, 'scopes', granted_scopes, 'approvedScopes', approved_scopes, 'grantedAt', granted_at, 'expiresAt', expires_at, 'revokedAt', revoked_at) ORDER BY granted_at DESC), '[]')::text FROM consent.user_consents WHERE user_id = @u
        """,
        [
        "DELETE FROM consent.decisions WHERE user_id = @u",
        "DELETE FROM consent.user_consents WHERE user_id = @u",
        ]);
}
