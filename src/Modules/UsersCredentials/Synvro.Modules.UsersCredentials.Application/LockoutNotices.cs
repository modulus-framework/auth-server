using System.Globalization;
using System.Text.Json;
using Synvro.BuildingBlocks.Application.Events;
using Synvro.Modules.MfaTotp.Contracts;
using Synvro.Modules.Notifications.Contracts;
using Synvro.Modules.UsersCredentials.Contracts;

namespace Synvro.Modules.UsersCredentials.Application;

/// <summary>Remembers which lockout emails a user was sent (FR-USR-004, AS-USR-28).</summary>
public interface ILockoutNoticeStore
{
    /// <summary>
    /// True when this lock is to be told: none of its type was told for this user in the 24 hours before it started, or it is the very lock last told (its handling is being repeated).
    /// True also records it. Atomic: of two locks of one type handled at once, one gets true.
    /// </summary>
    Task<bool> ClaimAsync(Guid organizationId, Guid userId, string lockType, Guid eventId, DateTimeOffset lockedAt, CancellationToken cancellationToken);
}

/// <summary>AS-USR-27: tells a user that password sign-in was locked, for their account or for one of the browsers known for it. Built from the <c>user.locked</c> event.</summary>
public sealed class PasswordLockNoticeConsumer(IUserContactStore contacts, ILockoutNoticeStore notices, INotificationSender notifications) : IIntegrationEventConsumer
{
    public string Consumer => "users.password-lock-notice";

    public string EventType => UserEventTypes.UserLocked;

    public Task HandleAsync(EventMessage message, CancellationToken cancellationToken)
    {
        var data = LockoutNotice.Data<UserLocked>(message);
        var text = data.Lock switch
        {
            UserLockTypes.AccountPassword =>
                "Too many wrong passwords were entered for your account, so password sign-in is locked for a while. If it was not you, someone may be guessing your password. " +
                "A browser you used to sign in during the last 90 days is not held by this lock. From any other, wait, reset your password from the sign-in page, or contact your administrator. The lock started",
            UserLockTypes.KnownBrowserPassword =>
                "Too many wrong passwords were entered in a browser that has signed in to your account before, so password sign-in is locked in that browser for a while. " +
                "If it was not you, someone may be using your device or a copy of its browser data: reset your password from the sign-in page, which also makes your account forget its browsers, and tell your administrator. The lock started",
            _ => throw new InvalidOperationException(message.Type + " with an unknown type of lock"),
        };
        return LockoutNotice.SendAsync(message, data.UserId, data.Lock, text, contacts, notices, notifications, cancellationToken);
    }
}

/// <summary>
/// AS-USR-27: tells a user that the second sign-in step was locked. Its codes are only asked of someone who gave the password or holds a session, so the email says so. Built from the
/// <c>mfa.locked</c> event.
/// </summary>
public sealed class SecondStepLockNoticeConsumer(IUserContactStore contacts, ILockoutNoticeStore notices, INotificationSender notifications) : IIntegrationEventConsumer
{
    private const string LockType = "second_step";

    private const string Text =
        "Too many wrong codes were entered at the second sign-in step of your account, so that step is locked for a while. " +
        "If it was not you, someone has your password or an open session of yours: reset your password from the sign-in page now and tell your administrator. The lock started";

    public string Consumer => "users.second-step-lock-notice";

    public string EventType => MfaEventTypes.Locked;

    public Task HandleAsync(EventMessage message, CancellationToken cancellationToken) =>
        LockoutNotice.SendAsync(message, LockoutNotice.Data<MfaLocked>(message).UserId, LockType, Text, contacts, notices, notifications, cancellationToken);
}

/// <summary>
/// A user without a verified email gets nothing, and uses up no notice. The system template ends the text with "at {time}.", the time the lock started. No network address and no link
/// (owner decision 2026-11-27).
/// </summary>
internal static class LockoutNotice
{
    public static TData Data<TData>(EventMessage message)
        where TData : class
    {
        ArgumentNullException.ThrowIfNull(message);
        return message.Data.Deserialize<TData>(JsonSerializerOptions.Web) ?? throw new InvalidOperationException(message.Type + " without data");
    }

    public static async Task SendAsync(
        EventMessage message, Guid userId, string lockType, string text, IUserContactStore contacts, ILockoutNoticeStore notices, INotificationSender notifications, CancellationToken cancellationToken)
    {
        var organization = message.OrganizationId ?? throw new InvalidOperationException(message.Type + " without an organization");
        if (await contacts.FindAsync(organization, userId, cancellationToken) is not { } contact
            || !await notices.ClaimAsync(organization, userId, lockType, message.Id, message.OccurredAt, cancellationToken))
        {
            return;
        }

        // Keyed by the event, so a repeat after a failure queues the email once.
        await notifications.EnqueueAsync(
            new NotificationRequest(organization, TemplateKeys.SecurityAlert, contact.Locale ?? "en", contact.Email, "lockout:" + message.Id.ToString("N"), new Dictionary<string, string>
            {
                ["event"] = text,
                ["time"] = message.OccurredAt.ToString("u", CultureInfo.InvariantCulture),
            }),
            cancellationToken);
    }
}
