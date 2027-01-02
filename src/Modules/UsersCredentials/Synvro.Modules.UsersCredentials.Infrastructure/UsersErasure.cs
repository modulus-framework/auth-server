using Synvro.BuildingBlocks.Application.Commands;

namespace Synvro.Modules.UsersCredentials.Infrastructure;

/// <summary>Module 004's data step of the erasure of an organization (FR-RLM-010), children before parents.</summary>
public static class UsersErasure
{
    public static IOrganizationErasureStep Step { get; } = new OrganizationErasureStep("users",
    [
        new("users.deletion_requests", ["user_id"]),
        new("users.data_exports", ["id"]),
        new("users.password_reset_tokens", ["id"]),
        new("users.invitation_tokens", ["id"]),
        new("users.registration_tokens", ["id"]),
        new("users.known_browsers", ["user_id"]),
        new("users.known_networks", ["user_id"]),
        new("users.lockout_notices", ["user_id"]),
        new("users.password_history", ["id"]),
        new("users.password_change_challenges", ["token_hash"]),
        new("users.password_credentials", ["user_id"]),
        new("users.user_emails", ["id"]),
        new("users.users", ["id"]),
    ]);
}
