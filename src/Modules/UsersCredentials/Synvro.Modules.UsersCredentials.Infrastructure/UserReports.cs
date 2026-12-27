using Synvro.BuildingBlocks.Application.Reports;
using Synvro.BuildingBlocks.Infrastructure.Reports;

namespace Synvro.Modules.UsersCredentials.Infrastructure;

/// <summary>FR-API-007: the organization's users, deleted ones left out.</summary>
public static class UserReports
{
    public static IReportGenerator List { get; } = new SqlReport(
        new ReportDefinition("user-list", "user.read", new Dictionary<string, IReadOnlyList<string>>
        {
            ["status"] = ["Pending", "Active", "Inactive", "Locked", "Suspended", "Archived"],
        }),
        ["id", "username", "displayName", "status", "createdAt", "lastLoginAt"],
        "SELECT id, username, display_name, status, created_at, last_login_at FROM users.users " +
        "WHERE organization_id = @organization AND status <> 'Deleted' AND (@status::text IS NULL OR status = @status) " +
        "ORDER BY id LIMIT @limit");
}
