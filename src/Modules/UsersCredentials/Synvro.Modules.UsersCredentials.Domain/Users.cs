using System.Text;
using Synvro.BuildingBlocks.Domain;

namespace Synvro.Modules.UsersCredentials.Domain;

/// <summary>User states, named as in <c>docs/architecture/state-machines.md</c>.</summary>
public enum UserStatus
{
    Pending,
    Active,
    Inactive,
    Locked,
    Suspended,
    Archived,
    Deleted,
}

/// <summary>An email address with its normalised form (NFKC, lower-case, trimmed) used for uniqueness.</summary>
public sealed record EmailAddress(string Value, string Normalized)
{
    public const int MaxLength = 254;

    public static Result<EmailAddress> Parse(string? input)
    {
        var trimmed = input?.Trim();
        if (string.IsNullOrEmpty(trimmed) || trimmed.Length > MaxLength)
        {
            return Result.Failure<EmailAddress>(Error.Validation("user.email_invalid", "A valid email address is required."));
        }

        var at = trimmed.IndexOf('@', StringComparison.Ordinal);
        if (at <= 0 || at != trimmed.LastIndexOf('@') || at == trimmed.Length - 1 || trimmed.Any(char.IsWhiteSpace))
        {
            return Result.Failure<EmailAddress>(Error.Validation("user.email_invalid", "A valid email address is required."));
        }

        return Result.Success(new EmailAddress(trimmed, trimmed.Normalize(NormalizationForm.FormKC).ToLowerInvariant()));
    }
}

/// <summary>
/// Baseline password policy (F7): length and no username. <c>minimumLength</c> is the organization's rule (<c>IOrganizationPasswordPolicy</c>); it can only raise <see cref="MinLength"/>.
/// A password being chosen is also checked against the breached list (<c>NewPasswordPolicy</c>, which is what callers use). History and expiry arrive with the rest of FR-USR-003.
/// </summary>
public static class PasswordPolicy
{
    public const int MinLength = 12;
    public const int MaxLength = 128;

    /// <param name="identifier">The normalised email address, or the username of a user without one.</param>
    public static Result Check(string? password, string identifier, int minimumLength, IReadOnlyList<string>? organizationNames = null)
    {
        var required = Math.Max(MinLength, minimumLength);
        if (password is null || password.Length < required)
        {
            return Result.Failure(Error.Validation("user.password_too_short", $"The password must have at least {required} characters."));
        }

        if (password.Length > MaxLength)
        {
            return Result.Failure(Error.Validation("user.password_too_long", $"The password may have at most {MaxLength} characters."));
        }

        if (organizationNames?.Any(name => Contains(password, name)) == true)
        {
            return Result.Failure(Error.Validation("user.password_contains_organization_name", "The password must not contain the name of your organization."));
        }

        var local = identifier.Split('@')[0];
        // A very short local part ("o", "jo") would reject far too many passwords, so it is only checked from 4 characters.
        // A short identifier that is the whole username is skipped like a short local part.
        return (identifier.Contains('@', StringComparison.Ordinal) && password.Contains(identifier, StringComparison.OrdinalIgnoreCase)) || (local.Length >= 4 && password.Contains(local, StringComparison.OrdinalIgnoreCase))
            ? Result.Failure(Error.Validation("user.password_contains_username", "The password must not contain your username or email."))
            : Result.Success();
    }

    // The slug or the name as a whole, as written and without its spaces, in any letter case; not its single words (owner decision 2026-11-28). Under 4 characters it would refuse too much.
    private static bool Contains(string password, string name)
    {
        string[] forms = [name.Trim(), string.Concat(name.Where(c => !char.IsWhiteSpace(c)))];
        return forms.Any(form => form.Length >= 4 && password.Contains(form, StringComparison.OrdinalIgnoreCase));
    }
}

/// <summary>
/// Custom profile attributes (FR-USR-005, first slice): a flat object of at most 50 keys; a key is lower-case <c>[a-z][a-z0-9_.-]{0,63}</c>; a value is a string (at most 1024 characters), a number or
/// a boolean; at most 16 KB in all. Attributes are data only: nothing in authorization reads them, and they reach tokens only through the claim mappings of a scope (FR-APP-005). The organization-defined
/// schema (types, required, visibility) comes later.
/// </summary>
public static class UserAttributes
{
    public const int MaxKeys = 50;

    public const int MaxBytes = 16 * 1024;

    public static Result<string> Validate(IReadOnlyDictionary<string, System.Text.Json.JsonElement>? attributes)
    {
        if (attributes is null or { Count: 0 })
        {
            return Result.Success("{}");
        }

        if (attributes.Count > MaxKeys)
        {
            return Result.Failure<string>(Error.Validation("user.attributes_invalid", $"At most {MaxKeys} attributes."));
        }

        foreach (var (key, value) in attributes)
        {
            var valid = key.Length is >= 1 and <= 64 && key[0] is >= 'a' and <= 'z' && key.All(c => c is (>= 'a' and <= 'z') or (>= '0' and <= '9') or '_' or '.' or '-')
                && (value.ValueKind is System.Text.Json.JsonValueKind.Number or System.Text.Json.JsonValueKind.True or System.Text.Json.JsonValueKind.False
                    || (value.ValueKind == System.Text.Json.JsonValueKind.String && value.GetString()!.Length <= 1024));
            if (!valid)
            {
                return Result.Failure<string>(Error.Validation("user.attributes_invalid", "An attribute key is lower-case letters, digits, '_', '.' or '-' (up to 64, starting with a letter); a value is a short string, a number or a boolean."));
            }
        }

        var json = System.Text.Json.JsonSerializer.Serialize(attributes);
        return System.Text.Encoding.UTF8.GetByteCount(json) > MaxBytes ? Result.Failure<string>(Error.Validation("user.attributes_invalid", "The attributes are too large.")) : Result.Success(json);
    }
}

/// <summary>Profile locale: a BCP 47 style tag such as <c>en</c> or <c>pt-BR</c>.</summary>
public static class UserLocale
{
    public static Result<string?> Validate(string? locale) =>
        string.IsNullOrWhiteSpace(locale) ? Result.Success<string?>(null)
        : System.Text.RegularExpressions.Regex.IsMatch(locale.Trim(), "^[A-Za-z]{2,3}(-[A-Za-z0-9]{2,8}){0,3}$", System.Text.RegularExpressions.RegexOptions.None, TimeSpan.FromMilliseconds(50))
            ? Result.Success<string?>(locale.Trim())
            : Result.Failure<string?>(Error.Validation("user.locale_invalid", "The locale must be a language tag such as 'en' or 'pt-BR'."));
}

/// <summary>A user of one organization. Username defaults to the normalised email.</summary>
public sealed record User(Guid Id, Guid OrganizationId, string Username, string? DisplayName, UserStatus Status)
{
    public static User CreateActive(Guid organizationId, EmailAddress email, string? displayName) =>
        new(Guid.CreateVersion7(), organizationId, email.Normalized, displayName, UserStatus.Active);

    /// <summary>Active → Suspended (state-machines.md). Any other state is refused; Suspended needs an administrator to leave.</summary>
    public Result<User> Suspend() =>
        Status == UserStatus.Active
            ? Result.Success(this with { Status = UserStatus.Suspended })
            : Result.Failure<User>(Error.Conflict("user.invalid_transition", $"A user who is {Status} cannot be suspended."));

    /// <summary>Suspended or Inactive → Active (both need an administrator to leave).</summary>
    public Result<User> Reactivate() =>
        Status is UserStatus.Suspended or UserStatus.Inactive
            ? Result.Success(this with { Status = UserStatus.Active })
            : Result.Failure<User>(Error.Conflict("user.invalid_transition", $"A user who is {Status} cannot be reactivated here."));

    /// <summary>Pending → Active, for a confirmed registration that waits for an administrator (FR-USR-002).</summary>
    public Result<User> Approve() =>
        Status == UserStatus.Pending
            ? Result.Success(this with { Status = UserStatus.Active })
            : Result.Failure<User>(Error.Conflict("user.invalid_transition", $"A user who is {Status} has no registration to approve."));

    /// <summary>Active → Inactive.</summary>
    public Result<User> Deactivate() =>
        Status == UserStatus.Active
            ? Result.Success(this with { Status = UserStatus.Inactive })
            : Result.Failure<User>(Error.Conflict("user.invalid_transition", $"A user who is {Status} cannot be deactivated."));

    /// <summary>Any state except Archived and Deleted → Archived.</summary>
    public Result<User> Archive() =>
        Status is UserStatus.Archived or UserStatus.Deleted
            ? Result.Failure<User>(Error.Conflict("user.invalid_transition", $"A user who is {Status} cannot be archived."))
            : Result.Success(this with { Status = UserStatus.Archived });

    /// <summary>Archived → Inactive: the archived account is back but cannot sign in until an administrator activates it (the state machine does not say where restore leads; the cautious state was chosen).</summary>
    public Result<User> Restore() =>
        Status == UserStatus.Archived
            ? Result.Success(this with { Status = UserStatus.Inactive })
            : Result.Failure<User>(Error.Conflict("user.invalid_transition", $"A user who is {Status} cannot be restored."));

    /// <summary>An administrator-created user: <c>Active</c> when it has a password, otherwise <c>Pending</c> until the person sets one. The username is the trimmed, lower-cased input.</summary>
    public static Result<User> Create(Guid organizationId, string? username, string? displayName, bool hasPassword)
    {
        var name = username?.Trim().Normalize(System.Text.NormalizationForm.FormKC).ToLowerInvariant();
        return string.IsNullOrEmpty(name) || name.Length > 254 || name.Any(char.IsControl) || name.Any(char.IsWhiteSpace)
            ? Result.Failure<User>(Error.Validation("user.username_invalid", "A username is 1 to 254 characters without spaces."))
            : Result.Success(new User(Guid.CreateVersion7(), organizationId, name, string.IsNullOrWhiteSpace(displayName) ? null : displayName.Trim(), hasPassword ? UserStatus.Active : UserStatus.Pending));
    }

    public static User Invite(Guid organizationId, EmailAddress email) =>
        new(Guid.CreateVersion7(), organizationId, email.Normalized, null, UserStatus.Pending);
}

/// <summary>
/// Progressive lockout (plan section 5): from the fifth consecutive failure the account is locked for 15 minutes, doubling with every further five failures, up to 24 hours.
/// The per-IP counters of ADR-009 (Valkey) come with module 009's rate limiting.
/// </summary>
public static class LockoutPolicy
{
    public const int Threshold = 5;
    private const int BaseMinutes = 15;
    private const int MaxMinutes = 24 * 60;

    public static DateTimeOffset? LockedUntil(int consecutiveFailures, DateTimeOffset now)
    {
        if (consecutiveFailures < Threshold)
        {
            return null;
        }

        var doublings = Math.Min((consecutiveFailures - Threshold) / Threshold, 10);
        return now.AddMinutes(Math.Min(BaseMinutes * (1 << doublings), MaxMinutes));
    }
}
