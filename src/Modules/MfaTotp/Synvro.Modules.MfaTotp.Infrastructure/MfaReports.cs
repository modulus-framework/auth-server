using Synvro.BuildingBlocks.Application.Reports;
using Synvro.BuildingBlocks.Infrastructure.Reports;

namespace Synvro.Modules.MfaTotp.Infrastructure;

/// <summary>FR-API-007: who has an authenticator, confirmed or not. Module 010 does not know the users without one.</summary>
public static class MfaReports
{
    public static IReportGenerator List { get; } = new SqlReport(
        new ReportDefinition("mfa-factors", "user.read", new Dictionary<string, IReadOnlyList<string>>
        {
            ["status"] = ["Pending", "Active"],
        }),
        ["userId", "method", "status", "createdAt", "confirmedAt"],
        "SELECT user_id, 'totp', status, created_at, confirmed_at FROM mfa.totp_factors " +
        "WHERE organization_id = @organization AND (@status::text IS NULL OR status = @status) " +
        "ORDER BY user_id LIMIT @limit");
}
