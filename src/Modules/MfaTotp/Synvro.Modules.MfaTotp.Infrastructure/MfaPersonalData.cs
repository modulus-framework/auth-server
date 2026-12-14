using Synvro.BuildingBlocks.Application.Commands;

namespace Synvro.Modules.MfaTotp.Infrastructure;

/// <summary>Module 005's part (FR-USR-009): the authenticator's state is exported without its secret, and removed with the recovery codes.</summary>
public static class MfaPersonalData
{
    public static PersonalDataStep Step { get; } = new("authenticator",
        """
        SELECT json_build_object('totpEnabled', EXISTS (SELECT 1 FROM mfa.totp_factors WHERE user_id = @u AND status = 'Active'), 'recoveryCodesRemaining', (SELECT count(*) FROM mfa.recovery_codes WHERE user_id = @u AND used_at IS NULL))::text
        """,
        [
        "DELETE FROM mfa.login_challenges WHERE user_id = @u",
        "DELETE FROM mfa.recovery_codes WHERE user_id = @u",
        "DELETE FROM mfa.totp_factors WHERE user_id = @u",
        ]);
}
