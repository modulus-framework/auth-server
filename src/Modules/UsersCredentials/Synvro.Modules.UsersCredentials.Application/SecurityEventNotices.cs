using System.Globalization;
using System.Text.Json;
using Synvro.BuildingBlocks.Application.Events;
using Synvro.Modules.Audit.Contracts;
using Synvro.Modules.Authorization.Contracts;
using Synvro.Modules.Notifications.Contracts;

namespace Synvro.Modules.UsersCredentials.Application;

/// <summary>
/// FR-AUD-005, AS-AUD-07: tells the organization's security administrators of a security event. No ids and no link. One person gets at most one mail of a type in a clock hour, so that an
/// attack does not fill their mail; every event is still listed.
/// </summary>
public sealed class SecurityEventNoticeConsumer(ISecurityAdminDirectory admins, IUserContactStore contacts, INotificationSender notifications) : IIntegrationEventConsumer
{
    public string Consumer => "users.security-event-notice";

    public string EventType => AuditEventTypes.SecurityEventRaised;

    public async Task HandleAsync(EventMessage message, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(message);
        var organization = message.OrganizationId ?? throw new InvalidOperationException(message.Type + " without an organization");
        var raised = message.Data.Deserialize<SecurityEventRaised>(JsonSerializerOptions.Web) ?? throw new InvalidOperationException(message.Type + " without data");
        // The system template ends the text with "at {time}.".
        var text = raised.Type switch
        {
            "login_failure_burst" => "Many failed sign-ins were made on one account of your organization within a few minutes. Someone may be guessing its password. The security events of your organization name the account. It was noticed",
            "refresh_reuse_detected" => "A refresh token that had already been used was presented again, which can mean it was stolen. The sign-in it belonged to was ended. The security events of your organization name the person. It happened",
            "key_revoked" => "A signing key was revoked in your organization. The security events of your organization name it. It happened",
            _ => "A security event was recorded for your organization. See its security events. It happened",
        };

        foreach (var user in await admins.UsersToAlertAsync(organization, cancellationToken))
        {
            if (await contacts.FindAsync(organization, user, cancellationToken) is not { } contact)
            {
                continue;
            }

            var key = string.Create(CultureInfo.InvariantCulture, $"security:{raised.Type}:{message.OccurredAt.UtcDateTime:yyyyMMddHH}:{user:N}");
            await notifications.EnqueueAsync(
                new NotificationRequest(organization, TemplateKeys.SecurityAlert, contact.Locale ?? "en", contact.Email, key, new Dictionary<string, string>
                {
                    ["event"] = text,
                    ["time"] = message.OccurredAt.ToUniversalTime().ToString("u", CultureInfo.InvariantCulture),
                }),
                cancellationToken);
        }
    }
}
