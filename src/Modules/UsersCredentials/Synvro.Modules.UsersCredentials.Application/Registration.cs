using System.Security.Cryptography;
using Synvro.BuildingBlocks.Application;
using Synvro.BuildingBlocks.Domain;
using Synvro.Modules.Notifications.Contracts;
using Synvro.Modules.OrganizationTenancy.Contracts;
using Synvro.Modules.UsersCredentials.Contracts;
using Synvro.Modules.UsersCredentials.Domain;

namespace Synvro.Modules.UsersCredentials.Application;

/// <summary>Persistence of self-registration. Each call is its own transaction in one organization; only the SHA-256 of a token is ever stored.</summary>
public interface IRegistrationStore
{
    /// <summary>
    /// In one transaction, serialised per address: creates the <c>Pending</c> user of a new address, or takes the unfinished self-registration of a known one; ends its earlier links, stores the
    /// new token and writes the audit event. Null when nothing may happen: the address belongs to someone else, or too many links were issued since <paramref name="since"/>.
    /// </summary>
    Task<Guid?> PrepareAsync(Guid organizationId, EmailAddress email, string? displayName, byte[] tokenHash, DateTimeOffset now, DateTimeOffset expiresAt, DateTimeOffset since, int maxSince, string correlationId, CancellationToken cancellationToken);

    /// <summary>The normalised address of a token that can still be used, or null. Changes nothing.</summary>
    Task<string?> PeekAsync(Guid organizationId, byte[] tokenHash, DateTimeOffset now, CancellationToken cancellationToken);

    /// <summary>
    /// In one transaction: uses the token, stores the password, verifies the address, makes the user <c>Active</c> (with <paramref name="awaitApproval"/> the user stays <c>Pending</c> for an
    /// administrator), ends the other links and writes the audit event. False when that is no longer possible.
    /// </summary>
    Task<bool> CompleteAsync(Guid organizationId, byte[] tokenHash, string passwordHash, string algorithm, bool awaitApproval, DateTimeOffset now, string correlationId, CancellationToken cancellationToken);
}

/// <summary>
/// FR-USR-002: self-registration where the organization allows it. The form takes no password: it is chosen on the verification page, by whoever can read the mailbox, so nobody can set the
/// password of an account made with somebody else's address. The username is the address.
/// </summary>
public sealed class RegistrationService(
    IRegistrationStore store,
    IOrganizationRegistrationPolicy policy,
    IPasswordHasher hasher,
    IOrganizationPasswordPolicy passwords,
    NewPasswordPolicy newPasswords,
    INotificationSender notifications,
    TimeProvider time,
    ICorrelationContext correlation) : IRegistrationPort
{
    public static readonly TimeSpan Lifetime = TimeSpan.FromHours(24);

    public const int MaxMailsPerHour = 3;

    public const int MaxDisplayName = 200;

    public const string VerifyPath = "auth/verify-email";

    public static readonly Error InvalidToken = Error.Validation("registration.invalid_token", "The link is invalid or has expired.");

    public Task<bool> IsOpenAsync(Guid organizationId, CancellationToken cancellationToken) => policy.SelfRegistrationAsync(organizationId, cancellationToken);

    public async Task RequestAsync(Guid organizationId, Uri organizationBaseUri, string? email, string? displayName, string correlationId, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(organizationBaseUri);
        var parsed = EmailAddress.Parse(email);
        var name = displayName?.Trim();
        if (parsed.IsFailure || name is { Length: > MaxDisplayName } || name?.Any(char.IsControl) == true || !await policy.SelfRegistrationAsync(organizationId, cancellationToken))
        {
            return;
        }

        var now = time.GetUtcNow();
        var token = Convert.ToBase64String(RandomNumberGenerator.GetBytes(32)).TrimEnd('=').Replace('+', '-').Replace('/', '_');
        if (await store.PrepareAsync(organizationId, parsed.Value, string.IsNullOrEmpty(name) ? null : name, Hash(token), now, now + Lifetime, now - TimeSpan.FromHours(1), MaxMailsPerHour, correlationId, cancellationToken) is not { } tokenId)
        {
            return;
        }

        // Nothing typed into the form goes into the mail except the address it is sent to: otherwise anyone could use it to send their own text to anyone.
        await notifications.EnqueueAsync(
            new NotificationRequest(organizationId, TemplateKeys.Verification, "en", parsed.Value.Value, "register:" + tokenId.ToString("N"), new Dictionary<string, string>
            {
                ["user.display_name"] = parsed.Value.Value,
                ["link"] = new Uri(organizationBaseUri, VerifyPath + "?token=" + token).ToString(),
                ["expires_in_minutes"] = ((int)Lifetime.TotalMinutes).ToString(System.Globalization.CultureInfo.InvariantCulture),
            }),
            cancellationToken);
    }

    public async Task<Result<bool>> CompleteAsync(Guid organizationId, string? token, string? password, CancellationToken cancellationToken)
    {
        if (string.IsNullOrWhiteSpace(token) || token.Length > 128 || !await policy.SelfRegistrationAsync(organizationId, cancellationToken))
        {
            return Result.Failure<bool>(InvalidToken);
        }

        var hash = Hash(token);
        var now = time.GetUtcNow();
        if (await store.PeekAsync(organizationId, hash, now, cancellationToken) is not { } address)
        {
            return Result.Failure<bool>(InvalidToken);
        }

        // Checked before the token is used, so a weak password does not spend the link.
        var check = await newPasswords.CheckAsync(password, address, await passwords.RulesAsync(organizationId, cancellationToken), cancellationToken);
        if (check.IsFailure)
        {
            return Result.Failure<bool>(check.Error);
        }

        var awaitApproval = await policy.RequiresApprovalAsync(organizationId, cancellationToken);
        return await store.CompleteAsync(organizationId, hash, await hasher.HashAsync(password!, cancellationToken), hasher.Algorithm, awaitApproval, now, correlation.Id, cancellationToken)
            ? Result.Success(awaitApproval)
            : Result.Failure<bool>(InvalidToken);
    }

    private static byte[] Hash(string token) => SHA256.HashData(System.Text.Encoding.UTF8.GetBytes(token));
}
