using Synvro.BuildingBlocks.Application.Commands;

namespace Synvro.Modules.Authorization.Infrastructure;

/// <summary>Module 013's part (FR-USR-009): the person's own role assignments.</summary>
public static class AuthorizationPersonalData
{
    public static PersonalDataStep Step { get; } = new("roles",
        """
        SELECT coalesce(json_agg(json_build_object('role', role_ref, 'scopeType', scope_type, 'scopeId', scope_id, 'assignedAt', assigned_at) ORDER BY assigned_at), '[]')::text FROM authz.role_assignments WHERE subject_type = 'user' AND subject_id = @u
        """,
        [
        "DELETE FROM authz.role_assignments WHERE subject_type = 'user' AND subject_id = @u",
        ]);
}
