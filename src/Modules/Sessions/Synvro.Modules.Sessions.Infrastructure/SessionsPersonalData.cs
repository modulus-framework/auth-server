using Synvro.BuildingBlocks.Application.Commands;

namespace Synvro.Modules.Sessions.Infrastructure;

/// <summary>Module 010's part (FR-USR-009): the sessions still kept, without their tokens; deletion ends the live ones.</summary>
public static class SessionsPersonalData
{
    public static PersonalDataStep Step { get; } = new("sessions",
        """
        SELECT coalesce(json_agg(json_build_object('signedInAt', created_at, 'lastSeenAt', last_seen_at, 'methods', amr, 'endedAt', revoked_at) ORDER BY created_at DESC), '[]')::text FROM sessions.sessions WHERE user_id = @u
        """,
        [
        "UPDATE sessions.sessions SET revoked_at = now() WHERE user_id = @u AND revoked_at IS NULL",
        ]);
}
