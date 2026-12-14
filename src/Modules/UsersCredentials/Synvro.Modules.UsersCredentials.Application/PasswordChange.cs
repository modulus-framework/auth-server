using System.Globalization;
using System.Text.Json;
using Synvro.BuildingBlocks.Application;
using Synvro.BuildingBlocks.Application.Events;
using Synvro.BuildingBlocks.Domain;
using Synvro.Modules.Notifications.Contracts;
using Synvro.Modules.OrganizationTenancy.Contracts;
using Synvro.Modules.Protocol.Contracts;
using Synvro.Modules.Sessions.Contracts;
using Synvro.Modules.UsersCredentials.Contracts;
using Synvro.Modules.UsersCredentials.Domain;

namespace Synvro.Modules.UsersCredentials.Application;

/// <summary>The signed-in user who is changing their password. <c>Identifier</c> is what the new password may not contain: the normalised email address, or the username without one.</summary>
public sealed record ChangeTarget(UserStatus Status, string? PasswordHash, string Identifier, int FailedAttempts, DateTimeOffset? LockedUntil, KnownBrowser? Browser);

/// <summary>Persistence of a password change by its user (FR-USR-003). Each call is its own transaction in one organization.</summary>
public interface IPasswordChangeStore
{
    /// <summary><c>Browser</c> is filled when one of <paramref name="browsers"/> (hashes) is known for the user and has not lapsed.</summary>
    Task<ChangeTarget?> FindAsync(Guid organizationId, Guid userId, IReadOnlyList<byte[]> browsers, DateTimeOffset now, CancellationToken cancellationToken);

    /// <summary>
    /// In one transaction: replaces the password, only while the stored hash is still <paramref name="previousHash"/> and the user is Active; keeps the replaced hash among the
    /// <paramref name="historyCount"/> latest; ends reset links; forgets known browsers; resets the failure count unless an account lock is in force; writes the audit record and
    /// publishes <c>user.password_changed</c>. False when the password or the status changed meanwhile.
    /// </summary>
    Task<bool> ReplaceAsync(Guid organizationId, Guid userId, string previousHash, string newPasswordHash, string algorithm, int historyCount, DateTimeOffset now, string correlationId, CancellationToken cancellationToken);
}

/// <summary>
/// The current password of a signed-in user, asked again before something that cannot be taken back lightly. A wrong one counts as a failed sign-in; a lock and an account that may not sign in
/// answer the same way. Null when it is not accepted.
/// </summary>
internal static class CurrentPassword
{
    public static async Task<ChangeTarget?> CheckAsync(IPasswordChangeStore store, ILoginStore logins, IPasswordHasher hasher, Guid organizationId, Guid userId, string? password, string? browser, DateTimeOffset now, CancellationToken cancellationToken)
    {
        if (string.IsNullOrEmpty(password) || password.Length > PasswordPolicy.MaxLength)
        {
            await logins.RecordRejectedAsync(organizationId, userId, "invalid_input", cancellationToken);
            return null;
        }

        var target = await store.FindAsync(organizationId, userId, [.. KnownBrowserCookie.Values(browser).Select(KnownBrowserCookie.Hash)], now, cancellationToken);
        var verified = await hasher.VerifyAsync(target?.PasswordHash ?? hasher.UnmatchableHash, password, cancellationToken);
        if (target?.PasswordHash is null)
        {
            await logins.RecordRejectedAsync(organizationId, userId, "no_password", cancellationToken);
            return null;
        }

        // As at sign-in (AS-USR-24, AS-USR-25): a known browser is held by its own count and lock instead of the account's.
        var known = target.Browser;
        if (target.Status != UserStatus.Active || (known is null ? target.LockedUntil : known.LockedUntil) > now)
        {
            await logins.RecordRejectedAsync(organizationId, userId, target.Status != UserStatus.Active ? "not_active" : "locked", cancellationToken);
            return null;
        }

        if (!verified)
        {
            var attempts = (known?.FailedAttempts ?? target.FailedAttempts) + 1;
            await logins.RecordFailureAsync(organizationId, userId, known?.TokenHash, attempts, LockoutPolicy.LockedUntil(attempts, now), cancellationToken);
            return null;
        }

        return target;
    }
}

/// <summary>
/// FR-USR-003, change by the user (owner decisions 2026-12-01). The current password is always asked for, and a wrong one counts as a failed sign-in. Every other session and all refresh
/// tokens are ended before the password is saved and again after: they belong to other modules, so one transaction cannot hold both. The caller keeps its own session.
/// </summary>
public sealed class PasswordChangeService(
    IPasswordChangeStore store,
    IPasswordResetStore history,
    ILoginStore logins,
    IPasswordHasher hasher,
    IOrganizationPasswordPolicy passwords,
    NewPasswordPolicy newPasswords,
    ISessionRotation sessions,
    IUserTokenRevoker tokens,
    TimeProvider time,
    ICorrelationContext correlation) : IPasswordChangePort
{
    /// <summary>One answer for a wrong password, a lock and an account that may not sign in.</summary>
    private static readonly Error Wrong = Error.Validation("user.current_password_wrong", "The current password is not correct, or changing it is temporarily locked.");

    public async Task<Result> ChangeAsync(Guid organizationId, Guid userId, Guid keepSessionId, string? currentPassword, string? newPassword, string? browser, CancellationToken cancellationToken)
    {
        var now = time.GetUtcNow();
        var checkedPassword = await CurrentPassword.CheckAsync(store, logins, hasher, organizationId, userId, currentPassword, browser, now, cancellationToken);
        if (checkedPassword is not { PasswordHash: not null } target)
        {
            return Result.Failure(Wrong);
        }

        // The rules come after the current password, so that nobody without it learns anything from them.
        var rules = await passwords.RulesAsync(organizationId, cancellationToken);
        var policy = await newPasswords.CheckAsync(newPassword, target.Identifier, rules, cancellationToken);
        if (policy.IsFailure)
        {
            return policy;
        }

        foreach (var earlier in await history.RecentPasswordHashesAsync(organizationId, userId, rules.HistoryCount, cancellationToken))
        {
            if (await hasher.VerifyAsync(earlier, newPassword!, cancellationToken))
            {
                return Result.Failure(Error.Validation("user.password_reused", $"You have used this password recently. Choose one that is not among your last {rules.HistoryCount} passwords."));
            }
        }

        var hash = await hasher.HashAsync(newPassword!, cancellationToken);
        // First pass: should saving fail, the user is only signed out elsewhere.
        await EndOthersAsync(organizationId, userId, keepSessionId, cancellationToken);
        if (!await store.ReplaceAsync(organizationId, userId, target.PasswordHash, hash, hasher.Algorithm, rules.HistoryCount, now, correlation.Id, cancellationToken))
        {
            return Result.Failure(Wrong);
        }

        // Second pass: whatever was started with the old password since the first. The password is saved, so a closed connection must not stop it.
        await EndOthersAsync(organizationId, userId, keepSessionId, CancellationToken.None);
        return Result.Success();
    }

    private async Task EndOthersAsync(Guid organizationId, Guid userId, Guid keepSessionId, CancellationToken cancellationToken)
    {
        await sessions.RevokeOthersForUserAsync(organizationId, userId, keepSessionId, cancellationToken);
        await tokens.RevokeForUserExceptSessionAsync(organizationId, userId, keepSessionId, cancellationToken);
    }
}

/// <summary>AS-USR-35: tells the user their password was changed. Built from <c>user.password_changed</c>, which is recorded in the transaction that saves the password.</summary>
public sealed class PasswordChangedNoticeConsumer(IUserContactStore contacts, INotificationSender notifications) : IIntegrationEventConsumer
{
    /// <summary>The system template ends it with " at {time}.".</summary>
    private const string Text =
        "The password of your account was changed by someone who was signed in to it, and your other sessions were ended. If you did not do this, reset your password from the sign-in page now " +
        "and tell your administrator. The password was changed";

    /// <summary>The forced change ends no session itself, so its text does not say that sessions ended (owner decision 2026-12-01).</summary>
    private const string AtSignInText =
        "A new password was set for your account during a sign-in that required one. If you did not do this, reset your password from the sign-in page now and tell your administrator. " +
        "The password was changed";

    public string Consumer => "users.password-changed-notice";

    public string EventType => UserEventTypes.PasswordChanged;

    public async Task HandleAsync(EventMessage message, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(message);
        var organization = message.OrganizationId ?? throw new InvalidOperationException(message.Type + " without an organization");
        var data = message.Data.Deserialize<UserPasswordChanged>(JsonSerializerOptions.Web) ?? throw new InvalidOperationException(message.Type + " without data");
        if (await contacts.FindAsync(organization, data.UserId, cancellationToken) is not { } contact)
        {
            return;
        }

        // Keyed by the event, so a repeat after a failure queues the email once.
        await notifications.EnqueueAsync(
            new NotificationRequest(organization, TemplateKeys.SecurityAlert, contact.Locale ?? "en", contact.Email, "password-changed:" + message.Id.ToString("N"), new Dictionary<string, string>
            {
                ["event"] = data.AtSignIn ? AtSignInText : Text,
                ["time"] = message.OccurredAt.ToString("u", CultureInfo.InvariantCulture),
            }),
            cancellationToken);
    }
}
