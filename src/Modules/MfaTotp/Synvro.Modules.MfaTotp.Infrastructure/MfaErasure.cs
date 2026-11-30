using Synvro.BuildingBlocks.Application.Commands;

namespace Synvro.Modules.MfaTotp.Infrastructure;

/// <summary>Module 010's data step of the erasure of an organization (FR-RLM-010), children before parents.</summary>
public static class MfaErasure
{
    public static IOrganizationErasureStep Step { get; } = new OrganizationErasureStep("mfa",
    [
        new("mfa.login_challenges", ["id"]),
        new("mfa.recovery_codes", ["id"]),
        new("mfa.totp_factors", ["id"]),
    ]);
}
