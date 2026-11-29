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
        await OwnerRecoveryOwnerNotices.SendAsync(contacts, notifications, organization, requested.OwnerUserIds, "owner-recovery-requested:" + requested.RecoveryId.ToString("N"), text, message.OccurredAt, cancellationToken);
    }
}

/// <summary>
/// FR-RLM-009, AS-RLM-23: the waiting period has passed. Those who owned the organization at the request are told first, then the one invitation goes to the claimant. Nothing is
/// sent once the recovery is no longer invited, so a message delivered late cannot revive a cancelled one.
/// </summary>
public sealed class OwnerRecoveryInvitedConsumer(
    IOrganizationOwnerRecoveryInvitations recoveries, IUserContactStore contacts, INotificationSender notifications, InvitationService invitations, TimeProvider time) : IIntegrationEventConsumer
{
    public string Consumer => "users.owner-recovery-invitation";

    public string EventType => OrganizationEventTypes.OwnerRecoveryInvited;

    public async Task HandleAsync(EventMessage message, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(message);
        var invited = message.Data.Deserialize<OrganizationOwnerRecoveryInvited>(JsonSerializerOptions.Web) ?? throw new InvalidOperationException(message.Type + " without data");
        if (await recoveries.FindInvitedAsync(invited.OrganizationId, invited.RecoveryId, time.GetUtcNow(), cancellationToken) is not { } open)
        {
            return;
        }

        var text =
            $"The invitation to give your organization a new owner has been sent (owner recovery {invited.RecoveryId}). Nothing changes until it is accepted. If your organization does not "
            + "want this, an owner must sign in and cancel the recovery now, and you should contact your platform operator. It was sent";
        await OwnerRecoveryOwnerNotices.SendAsync(contacts, notifications, invited.OrganizationId, invited.OwnerUserIds, "owner-recovery-invited:" + invited.RecoveryId.ToString("N"), text, message.OccurredAt, cancellationToken);
        await invitations.SendRecoveryAsync(invited.OrganizationId, open, cancellationToken);
    }
}

internal static class OwnerRecoveryOwnerNotices
{
    /// <summary>One mail per owner who has a verified address, one per recipient and key, so a repeat after a failure queues nothing twice.</summary>
    public static async Task SendAsync(
        IUserContactStore contacts, INotificationSender notifications, Guid organization, IReadOnlyList<Guid> owners, string key, string text, DateTimeOffset at, CancellationToken cancellationToken)
    {
        foreach (var owner in owners)
        {
            if (await contacts.FindAsync(organization, owner, cancellationToken) is not { } contact)
            {
                continue;
            }

            await notifications.EnqueueAsync(
                new NotificationRequest(organization, TemplateKeys.SecurityAlert, contact.Locale ?? "en", contact.Email, key, new Dictionary<string, string>
                {
                    ["event"] = text,
                    ["time"] = at.ToString("u", CultureInfo.InvariantCulture),
                }),
                cancellationToken);
        }
    }
}
