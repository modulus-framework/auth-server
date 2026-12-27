using Synvro.BuildingBlocks.Application.Commands;

namespace Synvro.Modules.Authorization.Infrastructure;

/// <summary>Module 013's data step of the erasure of an organization (FR-RLM-010), children before parents. A role goes only once no role names it as its parent.</summary>
public static class AuthorizationErasure
{
    public static IOrganizationErasureStep Step { get; } = new OrganizationErasureStep("authorization",
    [
        new("authz.policy_versions", ["policy_id"]),
        new("authz.application_permissions", ["key"]),
        new("authz.decisions", ["id"]),
        new("authz.policies", ["id"]),
        new("authz.role_assignments", ["id"]),
        new("authz.role_permissions", ["role_id"]),
        new("authz.roles", ["id"], "NOT EXISTS (SELECT 1 FROM authz.roles AS child WHERE child.parent_role_id = t.id)"),
    ]);
}
