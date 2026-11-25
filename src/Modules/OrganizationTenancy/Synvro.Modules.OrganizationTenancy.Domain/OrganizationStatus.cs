namespace Synvro.Modules.OrganizationTenancy.Domain;

/// <summary>State names verbatim from docs/architecture/state-machines.md: <c>Provisioning → Active ⇄ Suspended → Archived → PendingDeletion → Deleted</c>.</summary>
public enum OrganizationStatus
{
    Provisioning,
    Active,
    Suspended,
    Archived,
    PendingDeletion,
    Deleted,
}
