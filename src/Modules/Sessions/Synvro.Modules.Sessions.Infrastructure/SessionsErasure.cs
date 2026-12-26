using Synvro.BuildingBlocks.Application.Commands;

namespace Synvro.Modules.Sessions.Infrastructure;

/// <summary>Module 011's data step of the erasure of an organization (FR-RLM-010), children before parents.</summary>
public static class SessionsErasure
{
    public static IOrganizationErasureStep Step { get; } = new OrganizationErasureStep("sessions",
    [
        new("sessions.sessions", ["id"]),
        new("sessions.organization_sign_outs", ["organization_id"]),
        new("sessions.device_challenges", ["id"]),
        new("sessions.device_enrollment_codes", ["id"]),
        new("sessions.device_sign_ins", ["id"]),
        new("sessions.device_policies", ["organization_id"]),
        new("sessions.device_policy_resets", ["id"]),
        new("sessions.device_registrations", ["id"]),
    ]);
}
