using Synvro.BuildingBlocks.Application.Commands;

namespace Synvro.Modules.Audit.Infrastructure;

/// <summary>Module 015's data step of the erasure of an organization (FR-RLM-010): the export files and the retention policy. Records and security events are kept.</summary>
public static class AuditErasure
{
    public static IOrganizationErasureStep Step { get; } = new OrganizationErasureStep("audit-exports",
    [
        new("audit_export.jobs", ["id"]),
        new("audit_retention.policies", ["organization_id"]),
    ]);
}
