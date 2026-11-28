using System.Security.Cryptography;
using Synvro.BuildingBlocks.Application;
using Synvro.BuildingBlocks.Domain;
using Synvro.Modules.Notifications.Contracts;
using Synvro.Modules.OrganizationTenancy.Contracts;
using Synvro.Modules.Protocol.Contracts;
using Synvro.Modules.Sessions.Contracts;
using Synvro.Modules.UsersCredentials.Domain;

namespace Synvro.Modules.UsersCredentials.Application;

/// <summary>The user a valid reset token belongs to.</summary>
public sealed record ResetTarget(Guid UserId, string Email, string EmailNormalized, string? Locale);

/// <summary>Persistence of password resets (FR-USR-003). Each call is its own transaction in one organization; only the SHA-256 of a token is ever stored.</summary>
public interface IPasswordResetStore
{
    /// <summary>An Active user with this verified email, or null.</summary>
    Task<ResetTarget?> FindUserAsync(Guid organizationId, string emailNormalized, CancellationToken cancellationToken);

    /// <summary>How many reset tokens were issued for the user since <paramref name="since"/> (used or not).</summary>
    Task<int> CountIssuedSinceAsync(Guid organizationId, Guid userId, DateTimeOffset since, CancellationToken cancellationToken);

    /// <summary>Ends the user's earlier unused tokens and stores the new one. Returns the token row id.</summary>
    Task<Guid> StoreTokenAsync(Guid organizationId, Guid userId, byte[] tokenHash, DateTimeOffset now, DateTimeOffset expiresAt, CancellationToken cancellationToken);

    /// <summary>The user of a token that is unused and not expired, when that user is Active; null otherwise. Changes nothing.</summary>
    Task<ResetTarget?> PeekAsync(Guid organizationId, byte[] tokenHash, DateTimeOffset now, CancellationToken cancellationToken);

    /// <summary>The hashes of the user's latest passwords, at most <paramref name="count"/>: the current one and those before it, newest first.</summary>
    Task<IReadOnlyList<string>> RecentPasswordHashesAsync(Guid organizationId, Guid userId, int count, CancellationToken cancellationToken);

    /// <summary>
    /// In one transaction: uses the token (atomically, so two requests with one token cannot both win), keeps the replaced password's hash among the <paramref name="historyCount"/> latest (the
    /// new one included) and deletes older ones, stores the new password, clears the failure counter and any lockout, ends the user's other tokens and writes the audit event. False when the
    /// token is no longer valid.
    /// </summary>
    Task<bool> CompleteAsync(Guid organizationId, byte[] tokenHash, string newPasswordHash, string algorithm, int historyCount, DateTimeOffset now, string correlationId, CancellationToken cancellationToken);
}

public sealed record PasswordResetOptions
{
    public static readonly TimeSpan Lifetime = TimeSpan.FromHours(1);

    /// <summary>Reset emails per account per window (AB-09); further requests get the same uniform answer and send nothing.</summary>
    public int MaxRequestsPerWindow { get; init; } = 5;

    public TimeSpan RateWindow { get; init; } = TimeSpan.FromHours(1);

    /// <summary>Path of the reset page on the organization's host (module 009).</summary>
    public string ResetPath { get; init; } = "auth/reset-password";
}

/// <summary>
/// FR-USR-003 password reset by an emailed single-use token (1 hour, only its hash stored). A request answers the same for every address (AB-09); the email is queued only for an Active
/// user with that verified address. Completing it applies the password policy, sets the password, ends every session and token family of the user and sends a security notice.
/// </summary>
public sealed class PasswordResetService(
    IPasswordResetStore store,
    IPasswordHasher hasher,
    IOrganizationPasswordPolicy passwords,
    NewPasswordPolicy newPasswords,
    INotificationSender notifications,
    TimeProvider time,
    ICorrelationContext correlation,
    ISessionService? sessions = null,
    IUserTokenRevoker? tokens = null,
    PasswordResetOptions? options = null) : Synvro.Modules.UsersCredentials.Contracts.IPasswordResetPort
{
    /// <summary>The text of the notice of AS-USR-08. The system template ends it with " at {time}.".</summary>
    private const string ChangedNotice =
        "The password of your account was changed using a password reset link sent by email. If you did not do this, someone may be able to read your email: " +
        "secure your mailbox, reset your password again from the sign-in page and tell your administrator. The password was changed";

    public static readonly Error InvalidToken = Error.Validation("password_reset.invalid_token", "The reset link is invalid or has expired.");

    /// <summary>Always completes the same way. <paramref name="organizationBaseUri"/> is the organization's own issuer (never taken from a request body).</summary>
    public async Task RequestAsync(Guid organizationId, Uri organizationBaseUri, string? email, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(organizationBaseUri);
        var parsed = EmailAddress.Parse(email);
        var now = time.GetUtcNow();
        if (parsed.IsFailure || await store.FindUserAsync(organizationId, parsed.Value.Normalized, cancellationToken) is not { } target)
        {
            // Unknown or unusable address: the same answer, nothing stored, nothing sent. Known limit (AS-USR-07): the known path also does database writes and queues the email, so response
            // time is not identical; the HTTP endpoint (module 009) must hand that work to the background or pad the response before this is exposed.
            return;
        }

        var limits = options ?? new PasswordResetOptions();
        if (await store.CountIssuedSinceAsync(organizationId, target.UserId, now - limits.RateWindow, cancellationToken) >= limits.MaxRequestsPerWindow)
        {
            return;
        }

        var token = NewToken();
        var tokenId = await store.StoreTokenAsync(organizationId, target.UserId, Hash(token), now, now + PasswordResetOptions.Lifetime, cancellationToken);
        var link = new Uri(organizationBaseUri, (options ?? new PasswordResetOptions()).ResetPath.TrimStart('/') + "?token=" + token).ToString();
        await notifications.EnqueueAsync(
            new NotificationRequest(organizationId, TemplateKeys.Reset, target.Locale ?? "en", target.Email, "reset:" + tokenId.ToString("N"), new Dictionary<string, string>
            {
                ["link"] = link,
                ["expires_in_minutes"] = ((int)PasswordResetOptions.Lifetime.TotalMinutes).ToString(System.Globalization.CultureInfo.InvariantCulture),
            }),
            cancellationToken);
    }

    public async Task<Result> CompleteAsync(Guid organizationId, string? token, string? newPassword, CancellationToken cancellationToken)
    {
        if (string.IsNullOrWhiteSpace(token) || token.Length > 128)
        {
            return Result.Failure(InvalidToken);
        }

        var hash = Hash(token);
        var now = time.GetUtcNow();
        if (await store.PeekAsync(organizationId, hash, now, cancellationToken) is not { } target)
        {
            return Result.Failure(InvalidToken);
        }

        // The policy is checked before the token is used, so a weak password does not burn the link.
        var rules = await passwords.RulesAsync(organizationId, cancellationToken);
        var policy = await newPasswords.CheckAsync(newPassword, target.EmailNormalized, rules, cancellationToken);
        if (policy.IsFailure)
        {
            return policy;
        }

        // Last, because it is the slow part: each earlier password costs one hash to compare (AS-USR-33). This is the only path that replaces a password; the others set an account's first.
        foreach (var earlier in await store.RecentPasswordHashesAsync(organizationId, target.UserId, rules.HistoryCount, cancellationToken))
        {
            if (await hasher.VerifyAsync(earlier, newPassword!, cancellationToken))
            {
                return Result.Failure(Error.Validation("user.password_reused", $"You have used this password recently. Choose one that is not among your last {rules.HistoryCount} passwords."));
            }
        }

        if (!await store.CompleteAsync(organizationId, hash, await hasher.HashAsync(newPassword!, cancellationToken), hasher.Algorithm, rules.HistoryCount, now, correlation.Id, cancellationToken))
        {
            return Result.Failure(InvalidToken);
        }

        // BR-012 style: nothing issued before the reset keeps working.
        if (sessions is not null)
        {
            await sessions.RevokeAllForUserAsync(organizationId, target.UserId, cancellationToken);
        }

        if (tokens is not null)
        {
            await tokens.RevokeForUserAsync(organizationId, target.UserId, cancellationToken);
        }

        await notifications.EnqueueAsync(
            new NotificationRequest(organizationId, TemplateKeys.SecurityAlert, target.Locale ?? "en", target.Email, "reset-done:" + Convert.ToHexString(hash.AsSpan(0, 8)), new Dictionary<string, string>
            {
                ["event"] = ChangedNotice,
                ["time"] = now.ToString("u", System.Globalization.CultureInfo.InvariantCulture),
            }),
            cancellationToken);
        return Result.Success();
    }

    private static string NewToken() => Convert.ToBase64String(RandomNumberGenerator.GetBytes(32)).TrimEnd('=').Replace('+', '-').Replace('/', '_');

    private static byte[] Hash(string token) => SHA256.HashData(System.Text.Encoding.UTF8.GetBytes(token));
}
