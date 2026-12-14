using Synvro.BuildingBlocks.Application.Commands;

namespace Synvro.Modules.Audit.Infrastructure;

/// <summary>Module 015's part (FR-USR-009): the person's own sign-in and account events, without addresses or event data. Records are kept: they hold ids only.</summary>
public static class AuditPersonalData
{
    public static PersonalDataStep Step { get; } = new("activity",
        """
        SELECT coalesce(json_agg(json_build_object('at', e.occurred_at, 'action', e.action, 'outcome', e.outcome) ORDER BY e.occurred_at DESC), '[]')::text FROM (SELECT occurred_at, action, outcome FROM audit.audit_events WHERE actor_id = @u OR (target_type = 'user' AND target_id = @u::text) ORDER BY occurred_at DESC LIMIT 1000) e
        """,
        [
        ]);
}
