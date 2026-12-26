using System.Globalization;
using System.Text.Json;
using Synvro.BuildingBlocks.Application.Events;
using Synvro.Modules.Authorization.Contracts;
using Synvro.Modules.Notifications.Contracts;
using Synvro.Modules.Sessions.Contracts;

namespace Synvro.Modules.UsersCredentials.Application;

/// <summary>
/// FR-SES-009, AS-SES-13 (AB-24): a registration left waiting is told to the person, so that one they did not ask for does not go unnoticed, and to those who can approve it: the security
/// administrators, or the owners when nobody holds that role (as for security events; others who hold <c>device.approve</c> are not mailed). No link, no id and not the device's name, which the
/// requester chose. Each recipient gets at most one mail in a clock hour, so that repeated requests do not fill anyone's mail.
/// </summary>
public sealed class DeviceWaitingNoticeConsumer(ISecurityAdminDirectory approvers, IUserContactStore contacts, INotificationSender notifications) : IIntegrationEventConsumer
{
    // The system template ends the text with "at {time}.".
    private const string ToPerson =
        "A new browser was registered for your account and is waiting for approval. If you are not signing in on a new device right now, someone may know your password: change it and tell your " +
        "administrator. The waiting request can be withdrawn under My devices where your organization has an account portal. It was registered";

    private const string ToApprover =
        "A new device is waiting for approval in your organization, possibly more than one. Check with the person before you approve it. The audit log names them (action device.enrollment_request). " +
        "The first was registered";

    public string Consumer => "users.device-waiting-notice";

    public string EventType => "device.enrollment_requested";

    public async Task HandleAsync(EventMessage message, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(message);
        var organization = message.OrganizationId ?? throw new InvalidOperationException(message.Type + " without an organization");
        var data = message.Data.Deserialize<DeviceChanged>(JsonSerializerOptions.Web) ?? throw new InvalidOperationException(message.Type + " without data");
        if (!data.Waiting)
        {
            return;
        }

        await TellAsync(organization, data.UserId, "person", ToPerson, message.OccurredAt, cancellationToken);
        foreach (var approver in (await approvers.UsersToAlertAsync(organization, cancellationToken)).Where(a => a != data.UserId))
        {
            await TellAsync(organization, approver, "approver", ToApprover, message.OccurredAt, cancellationToken);
        }
    }

    private async Task TellAsync(Guid organization, Guid user, string role, string text, DateTimeOffset at, CancellationToken cancellationToken)
    {
        if (await contacts.FindAsync(organization, user, cancellationToken) is not { } contact)
        {
            return;
        }

        var key = string.Create(CultureInfo.InvariantCulture, $"device-waiting:{role}:{at.UtcDateTime:yyyyMMddHH}:{user:N}");
        await notifications.EnqueueAsync(
            new NotificationRequest(organization, TemplateKeys.SecurityAlert, contact.Locale ?? "en", contact.Email, key, new Dictionary<string, string>
            {
                ["event"] = text,
                ["time"] = at.ToUniversalTime().ToString("u", CultureInfo.InvariantCulture),
            }),
            cancellationToken);
    }
}
