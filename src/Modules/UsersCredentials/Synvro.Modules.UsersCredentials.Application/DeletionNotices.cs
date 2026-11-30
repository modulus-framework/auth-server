using System.Globalization;
using System.Text.Json;
using Synvro.BuildingBlocks.Application.Events;
using Synvro.Modules.Authorization.Contracts;
using Synvro.Modules.Notifications.Contracts;
using Synvro.Modules.OrganizationTenancy.Contracts;

namespace Synvro.Modules.UsersCredentials.Application;

/// <summary>
/// FR-RLM-012, AS-RLM-43: when deletion of an organization is requested, tells each owner who has a verified address the earliest date of erasure. No link (deletion is
/// platform only, BR-019) and not the operator's reason. The event holds no address. One mail per owner and erasure date; nothing once the deletion was taken back or the erasure started.
/// </summary>
public sealed class OrganizationDeletionNoticeConsumer(
    IOrganizationDeletionSchedule schedule, IOrganizationOwnerDirectory owners, IUserContactStore contacts, INotificationSender notifications) : IIntegrationEventConsumer
{
    public string Consumer => "users.organization-deletion-notice";

    public string EventType => OrganizationEventTypes.StatusChanged;

    public async Task HandleAsync(EventMessage message, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(message);
        var changed = message.Data.Deserialize<OrganizationStatusChanged>(JsonSerializerOptions.Web) ?? throw new InvalidOperationException("status event without data");
        // The state name is verbatim from state-machines.md.
        if (changed.To != "PendingDeletion" || await schedule.FindAsync(changed.OrganizationId, cancellationToken) is not { } pending)
        {
            return;
        }

        var key = "deletion-notice:" + pending.EraseNotBefore.UtcTicks.ToString(CultureInfo.InvariantCulture);
        foreach (var owner in await owners.UserOwnersAsync(changed.OrganizationId, cancellationToken))
        {
            if (await contacts.FindAsync(changed.OrganizationId, owner, cancellationToken) is not { } contact)
            {
                continue;
            }

            await notifications.EnqueueAsync(
                new NotificationRequest(changed.OrganizationId, TemplateKeys.OrganizationDeletion, contact.Locale ?? "en", contact.Email, key, new Dictionary<string, string>
                {
                    ["organization.name"] = pending.Name,
                    ["erase_not_before"] = pending.EraseNotBefore.ToUniversalTime().ToString("u", CultureInfo.InvariantCulture),
                }),
                cancellationToken);
        }
    }
}
