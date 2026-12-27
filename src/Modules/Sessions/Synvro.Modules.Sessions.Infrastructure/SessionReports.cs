using Synvro.BuildingBlocks.Application.Reports;
using Synvro.BuildingBlocks.Infrastructure.Reports;

namespace Synvro.Modules.Sessions.Infrastructure;

/// <summary>FR-API-007: the organization's sessions, ended ones among them while they are kept. Nothing that would identify a session to the server is in it.</summary>
public static class SessionReports
{
    public static IReportGenerator List { get; } = new SqlReport(
        new ReportDefinition("session", "session.read", new Dictionary<string, IReadOnlyList<string>>()),
        ["id", "userId", "createdAt", "authTime", "lastSeenAt", "absoluteExpiresAt", "revokedAt", "authMethods", "deviceId"],
        "SELECT id, user_id, created_at, auth_time, last_seen_at, absolute_expires_at, revoked_at, amr, device_id FROM sessions.sessions " +
        "WHERE organization_id = @organization ORDER BY created_at, id LIMIT @limit");
}
