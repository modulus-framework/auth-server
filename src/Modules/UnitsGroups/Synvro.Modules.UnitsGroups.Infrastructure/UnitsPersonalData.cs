using Synvro.BuildingBlocks.Application.Commands;

namespace Synvro.Modules.UnitsGroups.Infrastructure;

/// <summary>Module 005's part (FR-USR-009): the units and groups the person is in.</summary>
public static class UnitsPersonalData
{
    public static PersonalDataStep Step { get; } = new("memberships",
        """
        SELECT json_build_object(
          'units', coalesce((SELECT json_agg(json_build_object('unit', u.name, 'role', m.role, 'addedAt', m.added_at) ORDER BY m.added_at) FROM units.unit_members m JOIN units.units u ON u.id = m.unit_id WHERE m.user_id = @u), '[]'),
          'groups', coalesce((SELECT json_agg(json_build_object('group', g.name, 'addedAt', m.added_at) ORDER BY m.added_at) FROM units.group_members m JOIN units.groups g ON g.id = m.group_id WHERE m.user_id = @u), '[]'),
          'invitationsAccepted', coalesce((SELECT json_agg(json_build_object('role', i.role, 'acceptedAt', i.accepted_at) ORDER BY i.accepted_at) FROM units.unit_invitations i WHERE i.accepted_by = @u), '[]'))::text
        """,
        [
        "DELETE FROM units.unit_members WHERE user_id = @u",
        "DELETE FROM units.group_members WHERE user_id = @u",
        "DELETE FROM units.unit_invitations WHERE accepted_by = @u",
        ]);
}
