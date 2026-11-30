using Synvro.BuildingBlocks.Application.Commands;

namespace Synvro.Modules.Notifications.Infrastructure;

/// <summary>Module 003's data step of the erasure of an organization (FR-RLM-010), children before parents.</summary>
public static class NotificationsErasure
{
    public static IOrganizationErasureStep Step { get; } = new OrganizationErasureStep("notifications",
    [
        new("notify.deliveries", ["id"]),
        new("notify.template_versions", ["template_id"]),
        new("notify.templates", ["id"]),
        new("notify.email_settings", ["organization_id"]),
    ]);
}
