using System.Text.Json;
using Synvro.BuildingBlocks.Application.Events;
using Synvro.Modules.MfaTotp.Contracts;
using Synvro.Modules.Notifications.Contracts;

namespace Synvro.Modules.UsersCredentials.Application;

/// <summary>Where a person can be told about a change to their account: their verified email and locale. Null when they have none (username-only accounts, unverified email).</summary>
public sealed record UserContact(string Email, string? Locale);

public interface IUserContactStore
{
    Task<UserContact?> FindAsync(Guid organizationId, Guid userId, CancellationToken cancellationToken);
}

/// <summary>
/// FR-MFA-004, AS-MFA-05: when an administrator resets a user's MFA the user is told, so a reset they did not ask for does not go unnoticed (AB-11). Built from the <c>mfa.reset</c> event.
/// </summary>
public sealed class MfaResetNoticeConsumer(IUserContactStore contacts, INotificationSender notifications) : IIntegrationEventConsumer
{
    public string Consumer => "users.mfa-reset-notice";

    public string EventType => MfaEventTypes.Reset;

    public Task HandleAsync(EventMessage message, CancellationToken cancellationToken) =>
        MfaNotice.SendAsync<MfaReset>(message, data => data.UserId, "mfa-reset:", "An administrator reset your authenticator and recovery codes", contacts, notifications, cancellationToken);
}

/// <summary>FR-MFA-003, AS-MFA-04: each use of a recovery code is told to the user, so a stolen code does not go unnoticed (AB-11). Built from the <c>mfa.recovery_code_used</c> event.</summary>
public sealed class MfaRecoveryCodeNoticeConsumer(IUserContactStore contacts, INotificationSender notifications) : IIntegrationEventConsumer
{
    public string Consumer => "users.mfa-recovery-code-notice";

    public string EventType => MfaEventTypes.RecoveryCodeUsed;

    public Task HandleAsync(EventMessage message, CancellationToken cancellationToken) =>
        MfaNotice.SendAsync<MfaRecoveryCodeUsed>(message, data => data.UserId, "mfa-recovery-code:", "A recovery code was used on your account", contacts, notifications, cancellationToken);
}

/// <summary>
/// The events carry ids only; the address and language are read here, where module 004 owns them. A user without a verified email gets nothing (the audit event still exists). The time in the
/// mail is when the change happened, not when it was delivered. Repeating an event queues nothing twice (the dedupe key is the event id).
/// </summary>
internal static class MfaNotice
{
    public static async Task SendAsync<TData>(
        EventMessage message, Func<TData, Guid> userOf, string dedupePrefix, string change, IUserContactStore contacts, INotificationSender notifications, CancellationToken cancellationToken)
        where TData : class
    {
        ArgumentNullException.ThrowIfNull(message);
        var organization = message.OrganizationId ?? throw new InvalidOperationException(message.Type + " without an organization");
        var data = message.Data.Deserialize<TData>(JsonSerializerOptions.Web) ?? throw new InvalidOperationException(message.Type + " without data");
        if (await contacts.FindAsync(organization, userOf(data), cancellationToken) is not { } contact)
        {
            return;
        }

        await notifications.EnqueueAsync(
            new NotificationRequest(organization, TemplateKeys.MfaChange, contact.Locale ?? "en", contact.Email, dedupePrefix + message.Id.ToString("N"), new Dictionary<string, string>
            {
                ["change"] = change,
                ["time"] = message.OccurredAt.ToString("u", System.Globalization.CultureInfo.InvariantCulture),
            }),
            cancellationToken);
    }
}
