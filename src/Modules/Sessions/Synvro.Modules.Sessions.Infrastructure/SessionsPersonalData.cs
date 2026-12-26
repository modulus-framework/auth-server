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

    public static PersonalDataStep Devices { get; } = new("devices",
        """
        SELECT coalesce(json_agg(json_build_object('name', label, 'state', state, 'requestedAt', requested_at, 'decidedAt', decided_at) ORDER BY requested_at DESC), '[]')::text FROM sessions.device_registrations WHERE user_id = @u
        """,
        [
        "DELETE FROM sessions.device_challenges WHERE user_id = @u",
        "DELETE FROM sessions.device_enrollment_codes WHERE user_id = @u",
        "DELETE FROM sessions.device_sign_ins WHERE user_id = @u",
        "DELETE FROM sessions.device_registrations WHERE user_id = @u",
        ]);
}
