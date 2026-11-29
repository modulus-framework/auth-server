using System.Globalization;
using System.Text.Json;
using Synvro.BuildingBlocks.Application.Events;
using Synvro.Modules.Notifications.Contracts;
using Synvro.Modules.OrganizationTenancy.Contracts;

namespace Synvro.Modules.UsersCredentials.Application;

/// <summary>
/// FR-RLM-009, AS-RLM-23: tells the owners that a recovery of their organization's ownership was requested. An owner without a verified email gets nothing. No link and no
/// address of the claimant: cancelling needs a signed-in session with step-up. The system template ends the text with "at {time}.".
/// </summary>
public sealed class OwnerRecoveryRequestedConsumer(IUserContactStore contacts, INotificationSender notifications) : IIntegrationEventConsumer
{
    public string Consumer => "users.owner-recovery-notice";

    public string EventType => OrganizationEventTypes.OwnerRecoveryRequested;

    public async Task HandleAsync(EventMessage message, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(message);
        var organization = message.OrganizationId ?? throw new InvalidOperationException(message.Type + " without an organization");
        var requested = message.Data.Deserialize<OrganizationOwnerRecoveryRequested>(JsonSerializerOptions.Web) ?? throw new InvalidOperationException(message.Type + " without data");
        var text =
            $"A platform administrator asked to give your organization a new owner (owner recovery {requested.RecoveryId}). Nothing has changed yet: two other administrators " +
            "must approve it, and at least 72 hours pass after that before anyone is invited. If your organization does not want this, an owner must sign in and cancel the " +
            "request, and you should contact your platform operator. The request was made";
        foreach (var owner in requested.OwnerUserIds)
        {
            if (await contacts.FindAsync(organization, owner, cancellationToken) is not { } contact)
            {
                continue;
            }

            // One per recipient and recovery, so a repeat after a failure queues nothing twice.
            await notifications.EnqueueAsync(
                new NotificationRequest(organization, TemplateKeys.SecurityAlert, contact.Locale ?? "en", contact.Email, "owner-recovery-requested:" + requested.RecoveryId.ToString("N"), new Dictionary<string, string>
                {
                    ["event"] = text,
                    ["time"] = message.OccurredAt.ToString("u", CultureInfo.InvariantCulture),
                }),
                cancellationToken);
        }
    }
}
