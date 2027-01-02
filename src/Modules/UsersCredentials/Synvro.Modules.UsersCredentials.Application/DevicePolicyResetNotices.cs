using System.Globalization;
using System.Text.Json;
using Synvro.BuildingBlocks.Application.Events;
using Synvro.Modules.Authorization.Contracts;
using Synvro.Modules.Notifications.Contracts;
using Synvro.Modules.Sessions.Contracts;

namespace Synvro.Modules.UsersCredentials.Application;

/// <summary>FR-SES-015, AS-SES-33: the owners are told when the platform is asked to stop enforcing their device lock, and when it has. No link, id, name or reason.</summary>
public sealed class DevicePolicyResetNoticeConsumer(IOrganizationOwnerDirectory owners, IUserContactStore contacts, INotificationSender notifications) : IIntegrationEventConsumer
{
    // The system template ends the text with "at {time}.".
    private const string Asked =
        "The platform operator has been asked to stop enforcing device lock in your organization, so that locked-out people can sign in again. Two more administrators of the platform have to " +
        "approve it within 24 hours. If nobody asked for this, contact the platform operator. It was requested";

    private const string Done =
        "Device lock is no longer enforced in your organization: the platform operator set it to monitor after two approvals. People can sign in from unapproved browsers until you enforce it " +
        "again. This was done";

    public string Consumer => "users.device-policy-reset-notice";

    public string EventType => "device.policy_reset";

    public async Task HandleAsync(EventMessage message, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(message);
        var organization = message.OrganizationId ?? throw new InvalidOperationException(message.Type + " without an organization");
        var data = message.Data.Deserialize<DevicePolicyResetChanged>(JsonSerializerOptions.Web) ?? throw new InvalidOperationException(message.Type + " without data");
        foreach (var owner in await owners.UserOwnersAsync(organization, cancellationToken))
        {
            if (await contacts.FindAsync(organization, owner, cancellationToken) is not { } contact)
            {
                continue;
            }

            await notifications.EnqueueAsync(
                new NotificationRequest(organization, TemplateKeys.SecurityAlert, contact.Locale ?? "en", contact.Email,
                    $"device-reset:{(data.Completed ? "done" : "asked")}:{data.RequestId:N}:{owner:N}", new Dictionary<string, string>
                    {
                        ["event"] = data.Completed ? Done : Asked,
                        ["time"] = message.OccurredAt.ToUniversalTime().ToString("u", CultureInfo.InvariantCulture),
                    }),
                cancellationToken);
        }
    }
}
