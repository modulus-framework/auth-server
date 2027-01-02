using System.Globalization;
using System.Text.Json;
using Synvro.BuildingBlocks.Application.Events;
using Synvro.Modules.Notifications.Contracts;
using Synvro.Modules.UsersCredentials.Contracts;

namespace Synvro.Modules.UsersCredentials.Application;

/// <summary>FR-AUT-006, FR-SES-004: the person is told of a sign-in from a browser or network not used for their account before. No link, address or device name.</summary>
public sealed class UnusualSignInNoticeConsumer(IUserContactStore contacts, INotificationSender notifications) : IIntegrationEventConsumer
{
    // The system template ends the text with "at {time}.".
    private const string Text =
        "There was a sign-in to your account from a browser or network not used for it before. If this was not you, change your password, end your other sessions and tell your " +
        "administrator. It happened";

    public string Consumer => "users.unusual-sign-in-notice";

    public string EventType => UserEventTypes.UnusualSignIn;

    public async Task HandleAsync(EventMessage message, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(message);
        var organization = message.OrganizationId ?? throw new InvalidOperationException(message.Type + " without an organization");
        var data = message.Data.Deserialize<UnusualSignIn>(JsonSerializerOptions.Web) ?? throw new InvalidOperationException(message.Type + " without data");
        if (await contacts.FindAsync(organization, data.UserId, cancellationToken) is not { } contact)
        {
            return;
        }

        await notifications.EnqueueAsync(
            new NotificationRequest(organization, TemplateKeys.SecurityAlert, contact.Locale ?? "en", contact.Email, "unusual-sign-in:" + message.Id.ToString("N"), new Dictionary<string, string>
            {
                ["event"] = Text,
                ["time"] = message.OccurredAt.ToUniversalTime().ToString("u", CultureInfo.InvariantCulture),
            }),
            cancellationToken);
    }
}
