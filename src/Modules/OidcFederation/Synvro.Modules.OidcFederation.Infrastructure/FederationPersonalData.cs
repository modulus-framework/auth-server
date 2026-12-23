using Synvro.BuildingBlocks.Application.Commands;

namespace Synvro.Modules.OidcFederation.Infrastructure;

/// <summary>Module 014's part of a person's data (FR-USR-009): the links are exported and removed.</summary>
public static class FederationPersonalData
{
    public static PersonalDataStep Step { get; } = new("linkedAccounts",
        """
        SELECT coalesce(json_agg(json_build_object('provider', p.alias, 'subject', a.subject, 'linkedAt', a.linked_at, 'lastLoginAt', a.last_login_at) ORDER BY a.linked_at), '[]')::text
        FROM federation.external_accounts a JOIN federation.identity_providers p ON p.id = a.idp_id WHERE a.user_id = @u
        """,
        [
            "DELETE FROM federation.sign_in_states WHERE user_id = @u",
            "DELETE FROM federation.external_accounts WHERE user_id = @u",
        ]);
}
