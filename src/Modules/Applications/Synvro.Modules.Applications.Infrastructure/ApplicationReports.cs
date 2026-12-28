using Synvro.BuildingBlocks.Application.Reports;
using Synvro.BuildingBlocks.Infrastructure.Reports;

namespace Synvro.Modules.Applications.Infrastructure;

/// <summary>FR-API-007: the organization's applications. No secret, redirect address or setting is in it.</summary>
public static class ApplicationReports
{
    public static IReportGenerator List { get; } = new SqlReport(
        new ReportDefinition("application-list", "app.read", new Dictionary<string, IReadOnlyList<string>>
        {
            ["type"] = ["web", "spa", "native", "mobile", "m2m", "service", "api"],
            ["status"] = ["Active", "Disabled"],
        }),
        ["id", "clientId", "name", "type", "status", "createdAt"],
        "SELECT id, client_id, name, type, status, created_at FROM apps.applications " +
        "WHERE organization_id = @organization AND status <> 'Deleted' AND (@type::text IS NULL OR type = @type) AND (@status::text IS NULL OR status = @status) " +
        "ORDER BY id LIMIT @limit");
}
