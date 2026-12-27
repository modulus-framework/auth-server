using Synvro.BuildingBlocks.Application.Reports;
using Synvro.BuildingBlocks.Infrastructure.Reports;

namespace Synvro.Modules.KeyLifecycle.Infrastructure;

/// <summary>FR-API-007: the organization's key versions, by their public description only: no key material and no reference to it.</summary>
public static class KeyReports
{
    public static IReportGenerator List { get; } = new SqlReport(
        new ReportDefinition("key-list", "key.read", new Dictionary<string, IReadOnlyList<string>>
        {
            ["purpose"] = ["signing", "signing_rsa", "encryption"],
            ["state"] = ["Generated", "Active", "Retiring", "Retired", "Revoked", "Destroyed"],
        }),
        ["kid", "purpose", "algorithm", "state", "createdAt", "activateAt", "retireAt", "retiredAt", "revokedAt", "destroyedAt"],
        "SELECT kid, purpose, algorithm, state, created_at, activate_at, retire_at, retired_at, revoked_at, destroyed_at FROM keys.key_versions " +
        "WHERE organization_id = @organization AND (@purpose::text IS NULL OR purpose = @purpose) AND (@state::text IS NULL OR state = @state) " +
        "ORDER BY created_at, id LIMIT @limit");
}
