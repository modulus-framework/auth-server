using System.Globalization;
using System.Text.Json;
using Synvro.BuildingBlocks.Application.Events;
using Synvro.Modules.Notifications.Contracts;
using Synvro.Modules.UsersCredentials.Contracts;

namespace Synvro.Modules.UsersCredentials.Application;

/// <summary>FR-USR-002: tells a person whose confirmed registration waits for an administrator.</summary>
public sealed class RegistrationWaitingNoticeConsumer(IUserContactStore contacts, INotificationSender notifications) : IIntegrationEventConsumer
{
    // The system template ends the text with "at {time}.".
    private const string Text = "Your email address is confirmed. An administrator has to approve your account before you can sign in. You registered";

    public string Consumer => "users.registration-waiting-notice";

    public string EventType => UserEventTypes.RegistrationWaiting;

    public Task HandleAsync(EventMessage message, CancellationToken cancellationToken) =>
        RegistrationNotice.SendAsync(message, Text, "registration-waiting:", contacts, notifications, cancellationToken);
}

/// <summary>FR-USR-002: tells a person that an administrator approved their registration.</summary>
public sealed class RegistrationApprovedNoticeConsumer(IUserContactStore contacts, INotificationSender notifications) : IIntegrationEventConsumer
{
    private const string Text = "An administrator approved your account. You can sign in now. It was approved";

    public string Consumer => "users.registration-approved-notice";

    public string EventType => UserEventTypes.RegistrationApproved;

    public Task HandleAsync(EventMessage message, CancellationToken cancellationToken) =>
        RegistrationNotice.SendAsync(message, Text, "registration-approved:", contacts, notifications, cancellationToken);
}

/// <summary>No link and nothing the person typed into the form. A user without a verified email gets nothing.</summary>
internal static class RegistrationNotice
{
    public static async Task SendAsync(EventMessage message, string text, string key, IUserContactStore contacts, INotificationSender notifications, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(message);
        var organization = message.OrganizationId ?? throw new InvalidOperationException(message.Type + " without an organization");
        var data = message.Data.Deserialize<UserRegistrationStep>(JsonSerializerOptions.Web) ?? throw new InvalidOperationException(message.Type + " without data");
        if (await contacts.FindAsync(organization, data.UserId, cancellationToken) is not { } contact)
        {
            return;
        }

        await notifications.EnqueueAsync(
            new NotificationRequest(organization, TemplateKeys.AccountNotice, contact.Locale ?? "en", contact.Email, key + message.Id.ToString("N"), new Dictionary<string, string>
            {
                ["event"] = text,
                ["time"] = message.OccurredAt.ToUniversalTime().ToString("u", CultureInfo.InvariantCulture),
            }),
            cancellationToken);
    }
}
