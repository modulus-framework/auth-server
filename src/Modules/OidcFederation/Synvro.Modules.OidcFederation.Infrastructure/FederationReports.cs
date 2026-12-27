using Synvro.BuildingBlocks.Application.Reports;
using Synvro.BuildingBlocks.Infrastructure.Reports;

namespace Synvro.Modules.OidcFederation.Infrastructure;

/// <summary>FR-API-007: the organization's identity providers. No client id, secret reference or configuration is in it.</summary>
public static class FederationReports
{
    public static IReportGenerator List { get; } = new SqlReport(
        new ReportDefinition("provider-list", "idp.read", new Dictionary<string, IReadOnlyList<string>>
        {
            ["type"] = ["oidc", "google", "entra", "synvro"],
        }),
        ["id", "alias", "displayName", "type", "issuer", "enabled", "firstLoginPolicy", "createdAt"],
        "SELECT id, alias, display_name, type, issuer, enabled, first_login_policy, created_at FROM federation.identity_providers " +
        "WHERE organization_id = @organization AND (@type::text IS NULL OR type = @type) " +
        "ORDER BY alias LIMIT @limit");
}
