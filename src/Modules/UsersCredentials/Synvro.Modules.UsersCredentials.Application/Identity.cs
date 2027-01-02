using Synvro.BuildingBlocks.Application;
using Synvro.BuildingBlocks.Application.Commands;
using Synvro.BuildingBlocks.Application.Events;
using Synvro.BuildingBlocks.Domain;
using Synvro.BuildingBlocks.Organizations;
using Synvro.Modules.OrganizationTenancy.Contracts;
using Synvro.Modules.PlatformBootstrap.Contracts;
using Synvro.Modules.Protocol.Contracts;
using Synvro.Modules.Sessions.Contracts;
using Synvro.Modules.UsersCredentials.Contracts;
using Synvro.Modules.UsersCredentials.Domain;

namespace Synvro.Modules.UsersCredentials.Application;

/// <summary>Password hashing (ADR-004). Self-describing strings; verification never throws on malformed input.</summary>
public interface IPasswordHasher
{
    string Algorithm { get; }

    /// <summary>Hashing is deliberately expensive, so only so many run at once: the call waits its turn.</summary>
    Task<string> HashAsync(string password, CancellationToken cancellationToken);

    Task<bool> VerifyAsync(string hash, string password, CancellationToken cancellationToken);

    /// <summary>A hash in the current form that no password matches and that costs nothing to make: verifying against it costs what verifying a real one costs.</summary>
    string UnmatchableHash { get; }

    /// <summary>True when the hash uses weaker parameters than the current configuration (rehash on next successful login).</summary>
    bool NeedsRehash(string hash);
}

/// <summary><c>Email</c> and <c>EmailNormalized</c> are null for an account without an email address (username only).</summary>
public sealed record NewUser(User User, string? Email, string? EmailNormalized, bool EmailVerified, string? PasswordHash, string? PasswordAlgorithm, string? Locale = null, string AttributesJson = "{}", bool MustChangePassword = false);

/// <summary>Persistence port of module 004 (grows with the module).</summary>
public interface IUserStore
{
    /// <summary>Adds the user, its primary email and optional password credential in the current unit of work. False when the username or email is taken in the organization.</summary>
    Task<bool> AddAsync(NewUser user, CancellationToken cancellationToken);

    /// <summary>Same, for the Platform Organization during setup and invitations, where no organization context exists: enters PlatformScope (audited) first.</summary>
    Task<bool> AddInPlatformScopeAsync(NewUser user, CancellationToken cancellationToken);

    /// <summary>The user of the current organization (RLS), or null.</summary>
    Task<User?> FindAsync(Guid userId, CancellationToken cancellationToken);

    Task SetStatusAsync(Guid userId, UserStatus status, string reason, CancellationToken cancellationToken);

    /// <summary>Clears the lock time and the failure counter of a user who is locked now; false when the user is not locked. Bumps the row version.</summary>
    Task<bool> UnlockAsync(Guid userId, string reason, CancellationToken cancellationToken);

    /// <summary>Replaces the profile fields when the row still has <paramref name="expectedVersion"/> (and bumps it); false when it changed meanwhile.</summary>
    Task<bool> UpdateProfileAsync(Guid userId, int expectedVersion, string? displayName, string? locale, string? timezone, string attributesJson, CancellationToken cancellationToken);

    Task<bool> HasPasswordAsync(Guid userId, CancellationToken cancellationToken);

    /// <summary>A confirmed self-registration that an administrator has not activated yet.</summary>
    Task<bool> IsAwaitingApprovalAsync(Guid userId, CancellationToken cancellationToken);

    /// <summary>Marks the password for replacement at the next sign-in; true also when it is marked already, false without a password.</summary>
    Task<bool> RequirePasswordChangeAsync(Guid userId, CancellationToken cancellationToken);
}

/// <summary>
/// What module 002 needs from the identity module: users of the Platform Organization (FR-PLT-002, FR-PLT-003). Registered by module 004, so setup and invitations stop failing closed
/// with 503 once it is present.
/// </summary>
public sealed class PlatformIdentityService(
    IUserStore store,
    IUserReader reader,
    IPasswordHasher hasher,
    IOrganizationPasswordPolicy passwords,
    NewPasswordPolicy newPasswords,
    IEventOutbox outbox,
    IClock clock,
    ICurrentActor actor,
    ICorrelationContext correlation) : IPlatformIdentityPort
{
    public async Task<Result<Guid>> CreateOwnerAsync(Guid platformOrganizationId, string email, string displayName, string password, IReadOnlyList<string> organizationNames, CancellationToken cancellationToken)
    {
        var parsed = EmailAddress.Parse(email);
        if (parsed.IsFailure)
        {
            return Result.Failure<Guid>(parsed.Error);
        }

        // The platform minimum and the names setup gives: during setup the Platform Organization is not committed yet, and it has no settings of its own.
        var rules = new OrganizationPasswordRules(passwords.PlatformMinimumLength, IOrganizationPasswordPolicy.HistoryFloor, organizationNames);
        var policy = await newPasswords.CheckAsync(password, parsed.Value.Normalized, rules, cancellationToken);
        if (policy.IsFailure)
        {
            return Result.Failure<Guid>(policy.Error);
        }

        var user = User.CreateActive(platformOrganizationId, parsed.Value, displayName);
        return await AddAsync(new NewUser(user, parsed.Value.Value, parsed.Value.Normalized, EmailVerified: true, await hasher.HashAsync(password, cancellationToken), hasher.Algorithm), cancellationToken);
    }

    public async Task<IReadOnlyDictionary<Guid, string>> EmailsAsync(IReadOnlyList<Guid> userRefs, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(userRefs);
        var emails = new Dictionary<Guid, string>();
        foreach (var id in userRefs)
        {
            if (await reader.GetAsync(id, cancellationToken) is { Email: { } email })
            {
                emails[id] = email;
            }
        }

        return emails;
    }

    public async Task<Result<Guid>> InviteAsync(Guid platformOrganizationId, string email, CancellationToken cancellationToken)
    {
        var parsed = EmailAddress.Parse(email);
        if (parsed.IsFailure)
        {
            return Result.Failure<Guid>(parsed.Error);
        }

        var user = User.Invite(platformOrganizationId, parsed.Value);
        return await AddAsync(new NewUser(user, parsed.Value.Value, parsed.Value.Normalized, EmailVerified: false, PasswordHash: null, PasswordAlgorithm: null), cancellationToken);
    }

    private async Task<Result<Guid>> AddAsync(NewUser user, CancellationToken cancellationToken)
    {
        if (!await store.AddInPlatformScopeAsync(user, cancellationToken))
        {
            return Result.Failure<Guid>(Error.Conflict("user.email_taken", "A user with this email already exists."));
        }

        await outbox.EnqueueAsync(
            EventEnvelope.Create(UserEventTypes.UserCreated, new OrganizationId(user.User.OrganizationId), correlation.Id, actor.Actor, new UserCreated(user.User.Id, user.User.Status.ToString()), clock),
            cancellationToken);
        return Result.Success(user.User.Id);
    }
}

/// <summary>What the login needs to know about a user. <c>PasswordHash</c> is null when the user has no password credential.</summary>
public sealed record LoginRecord(Guid UserId, string Username, string? DisplayName, UserStatus Status, string? PasswordHash, int FailedAttempts, DateTimeOffset? LockedUntil, KnownBrowser? Browser = null);

/// <summary>The cookie of a known browser: one random value for each account it is known for, newest first, separated by dots. Only hashes of the values are stored.</summary>
public static class KnownBrowserCookie
{
    public const int MaxAccounts = 5;
    public const int MaxBrowsersPerAccount = 20;

    /// <summary>32 random bytes in base64url.</summary>
    private const int ValueLength = 43;

    public static string NewValue() => Convert.ToBase64String(System.Security.Cryptography.RandomNumberGenerator.GetBytes(32)).TrimEnd('=').Replace('+', '-').Replace('/', '_');

    /// <summary>The values of a cookie as the browser sent it. Anything that is not one is left out: the cookie is input like any other.</summary>
    public static IReadOnlyList<string> Values(string? cookie) =>
        string.IsNullOrEmpty(cookie) || cookie.Length > MaxAccounts * (ValueLength + 1)
            ? []
            : [.. cookie.Split('.').Where(v => v.Length == ValueLength).Take(MaxAccounts)];

    public static byte[] Hash(string value) => System.Security.Cryptography.SHA256.HashData(System.Text.Encoding.UTF8.GetBytes(value));
}

/// <summary>The signing-in browser, when it is known for this account (AS-USR-24): its own failure count and lock, which take the place of the account's.</summary>
public sealed record KnownBrowser(byte[] TokenHash, int FailedAttempts, DateTimeOffset? LockedUntil);

/// <summary>Persistence port of the login. Lookup is by normalised username or verified email within the organization; counters are updated atomically with the row locked.</summary>
public interface ILoginStore
{
    /// <summary>Audits a sign-in refused without counting a failed password: no such account, or one that may not sign in now. <paramref name="reason"/> is a constant, never input.</summary>
    Task RecordRejectedAsync(Guid organizationId, Guid? userId, string reason, CancellationToken cancellationToken);

    /// <summary><c>Browser</c> is filled when one of <paramref name="browsers"/> (hashes) is known for the user and has not lapsed at <paramref name="now"/>.</summary>
    Task<LoginRecord?> FindAsync(Guid organizationId, string identifier, IReadOnlyList<byte[]> browsers, DateTimeOffset now, CancellationToken cancellationToken);

    /// <summary>Counts a wrong password against the known browser <paramref name="browser"/> when given, and otherwise against the account.</summary>
    Task RecordFailureAsync(Guid organizationId, Guid userId, byte[]? browser, int attempts, DateTimeOffset? lockedUntil, CancellationToken cancellationToken);

    /// <summary>Resets the counters, of the known browser too when given, but leaves an account lock that is in force and its count as they are; stamps the last login and, when given, stores the rehashed password, but only in place of the hash it was made from.</summary>
    Task RecordSuccessAsync(Guid organizationId, Guid userId, byte[]? browser, PasswordRehash? rehash, DateTimeOffset now, CancellationToken cancellationToken);
}

/// <summary>The same password hashed anew. <c>PreviousHash</c> is what the login verified: if the stored hash is no longer that one, the password was changed meanwhile and nothing replaces it.</summary>
public sealed record PasswordRehash(string PreviousHash, string Hash, string Algorithm);

/// <inheritdoc cref="IPasswordAuthenticator"/>
public sealed class PasswordAuthenticator(ILoginStore store, IPasswordHasher hasher, TimeProvider time) : IPasswordAuthenticator
{
    private static readonly Error Invalid = Error.Unauthorized("authn.invalid_credentials", "The username or password is incorrect.");
    private static readonly System.Diagnostics.Metrics.Meter Meter = new("Synvro.Authentication");

    // FR-OPS-003: for the failure spike alert. The outcome is the only label: no organization, user or reason.
    private static readonly System.Diagnostics.Metrics.Counter<long> SignIns = Meter.CreateCounter<long>("synvro.auth.password.total", description: "Password sign-in attempts by outcome");

    public async Task<Result<AuthenticatedUser>> AuthenticateAsync(Guid organizationId, string? identifier, string? password, string? browser, CancellationToken cancellationToken)
    {
        var result = await VerifyAsync(organizationId, identifier, password, browser, cancellationToken);
        SignIns.Add(1, new KeyValuePair<string, object?>("outcome", result.IsSuccess ? "success" : "failure"));
        return result;
    }

    private async Task<Result<AuthenticatedUser>> VerifyAsync(Guid organizationId, string? identifier, string? password, string? browser, CancellationToken cancellationToken)
    {
        if (string.IsNullOrWhiteSpace(identifier) || string.IsNullOrEmpty(password) || password.Length > PasswordPolicy.MaxLength || identifier.Length > EmailAddress.MaxLength)
        {
            await store.RecordRejectedAsync(organizationId, null, "invalid_input", cancellationToken);
            return Result.Failure<AuthenticatedUser>(Invalid);
        }

        var normalized = identifier.Trim().Normalize(System.Text.NormalizationForm.FormKC).ToLowerInvariant();
        var record = await store.FindAsync(organizationId, normalized, [.. KnownBrowserCookie.Values(browser).Select(KnownBrowserCookie.Hash)], time.GetUtcNow(), cancellationToken);
        // An unknown user costs one verification and nothing else, as a known one does (AS-AUT-01).
        var verified = await hasher.VerifyAsync(record?.PasswordHash ?? hasher.UnmatchableHash, password, cancellationToken);
        if (record?.PasswordHash is null)
        {
            await store.RecordRejectedAsync(organizationId, record?.UserId, record is null ? "unknown_user" : "no_password", cancellationToken);
            return Result.Failure<AuthenticatedUser>(Invalid);
        }

        var now = time.GetUtcNow();
        // A known browser is held by its own count and lock instead of the account's, never by neither, and gets no second try through the other (AS-USR-24, AS-USR-25).
        var known = record.Browser;
        var lockedUntil = known is null ? record.LockedUntil : known.LockedUntil;
        if (record.Status != UserStatus.Active || lockedUntil > now)
        {
            await store.RecordRejectedAsync(organizationId, record.UserId, record.Status != UserStatus.Active ? "not_active" : "locked", cancellationToken);
            return Result.Failure<AuthenticatedUser>(Invalid);
        }

        if (!verified)
        {
            var attempts = (known?.FailedAttempts ?? record.FailedAttempts) + 1;
            await store.RecordFailureAsync(organizationId, record.UserId, known?.TokenHash, attempts, LockoutPolicy.LockedUntil(attempts, now), cancellationToken);
            return Result.Failure<AuthenticatedUser>(Invalid);
        }

        var rehash = hasher.NeedsRehash(record.PasswordHash) ? new PasswordRehash(record.PasswordHash, await hasher.HashAsync(password, cancellationToken), hasher.Algorithm) : null;
        await store.RecordSuccessAsync(organizationId, record.UserId, known?.TokenHash, rehash, now, cancellationToken);
        return Result.Success(new AuthenticatedUser(record.UserId, record.Username, record.DisplayName));
    }
}


/// <summary>
/// FR-USR-001: an administrator creates a user. With <c>InitialPassword</c> (checked against the password policy) the user is <c>Active</c>; without one, <c>Pending</c>. That password
/// is marked: the user replaces it at the first sign-in (FR-USR-003). The email is not
/// verified. The password is never part of the idempotency fingerprint, the audit event or the response.
/// </summary>
public sealed record CreateUserCommand(
    string? Username,
    string? Email,
    string? DisplayName,
    [property: System.Text.Json.Serialization.JsonIgnore] string? InitialPassword,
    string? IdempotencyKey,
    string? Locale = null,
    IReadOnlyDictionary<string, System.Text.Json.JsonElement>? Attributes = null)
    : ICommand<UserDto>, IOrganizationScopedCommand, IPermissionGuarded, IAuditedCommand<UserDto>, IIdempotentCommand
{
    string IPermissionGuarded.Permission => "user.create";

    string IAuditedCommand.AuditAction => "user.create";

    AuditDetails IAuditedCommand<UserDto>.Audit(UserDto response, OrganizationId? organization) => AuditDetails.On("user", response.Id);

    AuditDetails IAuditedCommand.Attempted(OrganizationId? organization) => AuditDetails.NoTarget;
}

public sealed class CreateUserHandler(
    IUserStore store,
    IPasswordHasher hasher,
    IOrganizationContextAccessor context,
    IEventOutbox outbox,
    IClock clock,
    ICurrentActor actor,
    ICorrelationContext correlation,
    IOrganizationPasswordPolicy passwords,
    NewPasswordPolicy newPasswords) : ICommandHandler<CreateUserCommand, UserDto>
{
    public async Task<Result<UserDto>> HandleAsync(CreateUserCommand command, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(command);
        var organization = (context.Current ?? throw new OrganizationContextMissingException()).OrganizationId.Value;
        // The username is enough to create an account; an email is optional here (policy-driven requirement comes with the organization policies).
        var email = string.IsNullOrWhiteSpace(command.Email) ? null : EmailAddress.Parse(command.Email);
        if (email is { IsFailure: true })
        {
            return Result.Failure<UserDto>(email.Error);
        }

        var locale = UserLocale.Validate(command.Locale);
        if (locale.IsFailure)
        {
            return Result.Failure<UserDto>(locale.Error);
        }

        var attributes = UserAttributes.Validate(command.Attributes);
        if (attributes.IsFailure)
        {
            return Result.Failure<UserDto>(attributes.Error);
        }

        var hasPassword = !string.IsNullOrEmpty(command.InitialPassword);
        var user = User.Create(organization, command.Username, command.DisplayName, hasPassword);
        if (user.IsFailure)
        {
            return Result.Failure<UserDto>(user.Error);
        }

        if (hasPassword && await newPasswords.CheckAsync(command.InitialPassword, email?.Value.Normalized ?? user.Value.Username, await passwords.RulesAsync(organization, cancellationToken), cancellationToken) is { IsFailure: true } weak)
        {
            return Result.Failure<UserDto>(weak.Error);
        }

        var added = await store.AddAsync(new NewUser(user.Value, email?.Value.Value, email?.Value.Normalized, EmailVerified: false, hasPassword ? await hasher.HashAsync(command.InitialPassword!, cancellationToken) : null, hasPassword ? hasher.Algorithm : null, locale.Value, attributes.Value, MustChangePassword: hasPassword), cancellationToken);
        if (!added)
        {
            return Result.Failure<UserDto>(Error.Conflict("user.already_exists", "A user with this username or email already exists."));
        }

        await outbox.EnqueueAsync(
            EventEnvelope.Create(UserEventTypes.UserCreated, new OrganizationId(organization), correlation.Id, actor.Actor, new UserCreated(user.Value.Id, user.Value.Status.ToString()), clock),
            cancellationToken);
        return Result.Success(new UserDto(user.Value.Id, user.Value.Username, user.Value.Status.ToString(), email?.Value.Value, false, user.Value.DisplayName, locale.Value, null, clock.UtcNow, CreateUserHandler.ParseAttributes(attributes.Value), MustChangePassword: hasPassword));
    }

    internal static IReadOnlyDictionary<string, System.Text.Json.JsonElement> ParseAttributes(string json) =>
        System.Text.Json.JsonSerializer.Deserialize<Dictionary<string, System.Text.Json.JsonElement>>(json) ?? [];
}

/// <summary>
/// FR-USR-001 (AS-USR-02): change the profile of a user with optimistic concurrency. <c>IfMatch</c> is the row version the caller read (the ETag); a stale value is 409. Absent fields stay;
/// an empty string clears display name, locale or timezone; attributes are merged (a <c>null</c> value removes the key). Email and phone changes need a verification flow and are refused.
/// </summary>
public sealed record PatchUserCommand(
    Guid UserId,
    int? IfMatch,
    string? DisplayName,
    string? Locale,
    string? Timezone,
    IReadOnlyDictionary<string, System.Text.Json.JsonElement>? Attributes,
    bool EmailOrPhoneGiven) : ICommand<UserDto>, IOrganizationScopedCommand, IPermissionGuarded, IAuditedCommand<UserDto>
{
    string IPermissionGuarded.Permission => "user.update";

    string IAuditedCommand.AuditAction => "user.update";

    AuditDetails IAuditedCommand<UserDto>.Audit(UserDto response, OrganizationId? organization) => AuditDetails.On("user", UserId);

    AuditDetails IAuditedCommand.Attempted(OrganizationId? organization) => AuditDetails.On("user", UserId);
}

/// <summary>
/// A person edits their own display name, locale and time zone (FR-ACC-001). There is no permission: the user is the caller, set by the endpoint from the token and never from the request.
/// Audited as the person (<c>user.profile.update</c>).
/// </summary>
public sealed record UpdateOwnProfileCommand(Guid UserId, string? DisplayName, string? Locale, string? Timezone) : ICommand<UserDto>, IOrganizationScopedCommand, IAuditedCommand<UserDto>
{
    string IAuditedCommand.AuditAction => "user.profile.update";

    AuditDetails IAuditedCommand<UserDto>.Audit(UserDto response, OrganizationId? organization) => AuditDetails.On("user", UserId);

    AuditDetails IAuditedCommand.Attempted(OrganizationId? organization) => AuditDetails.On("user", UserId);
}

/// <summary>Runs the administrator's profile update on the caller's own row, with the version just read, so a concurrent change gives <c>user.stale_version</c>.</summary>
public sealed class UpdateOwnProfileHandler(IUserReader reader, PatchUserHandler patch) : ICommandHandler<UpdateOwnProfileCommand, UserDto>
{
    public async Task<Result<UserDto>> HandleAsync(UpdateOwnProfileCommand command, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(command);
        if (await reader.GetAsync(command.UserId, cancellationToken) is not { } current)
        {
            return Result.Failure<UserDto>(Error.NotFound("user.not_found", "No such user."));
        }

        return await patch.HandleAsync(new PatchUserCommand(command.UserId, current.RowVersion, command.DisplayName, command.Locale, command.Timezone, null, false), cancellationToken);
    }
}

/// <summary>The profile port of the Account Portal's backend: the read and the command above.</summary>
public sealed class OwnProfileService(IUserReader reader, ICommandBus commands, IUnitOfWork unitOfWork) : IOwnProfilePort
{
    private static OwnProfile Of(UserDto user) => new(user.Username, user.DisplayName, user.Locale, user.Timezone, user.Email, user.EmailVerified);

    public async Task<OwnProfile?> GetAsync(Guid userId, CancellationToken cancellationToken)
    {
        await unitOfWork.BeginAsync(cancellationToken);
        try
        {
            return await reader.GetAsync(userId, cancellationToken) is { } user ? Of(user) : null;
        }
        finally
        {
            await unitOfWork.RollbackAsync(cancellationToken);
        }
    }

    public async Task<Result<OwnProfile>> UpdateAsync(Guid userId, string? displayName, string? locale, string? timezone, CancellationToken cancellationToken)
    {
        var result = await commands.SendAsync(new UpdateOwnProfileCommand(userId, displayName, locale, timezone), cancellationToken);
        return result.IsFailure ? Result.Failure<OwnProfile>(result.Error) : Result.Success(Of(result.Value));
    }
}

public sealed class PatchUserHandler(
    IUserReader reader,
    IUserStore store,
    IOrganizationContextAccessor context,
    IEventOutbox outbox,
    IClock clock,
    ICurrentActor actor,
    ICorrelationContext correlation) : ICommandHandler<PatchUserCommand, UserDto>
{
    public async Task<Result<UserDto>> HandleAsync(PatchUserCommand command, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(command);
        var organization = (context.Current ?? throw new OrganizationContextMissingException()).OrganizationId.Value;
        if (command.IfMatch is not { } expected)
        {
            return Result.Failure<UserDto>(Error.Validation("user.if_match_required", "An If-Match header with the ETag you read is required."));
        }

        if (command.EmailOrPhoneGiven)
        {
            return Result.Failure<UserDto>(Error.Validation("user.field_unsupported", "Email and phone cannot be changed here yet."));
        }

        if (await reader.GetAsync(command.UserId, cancellationToken) is not { } current)
        {
            return Result.Failure<UserDto>(Error.NotFound("user.not_found", "No such user."));
        }

        if (current.Status is "Archived" or "Deleted")
        {
            return Result.Failure<UserDto>(Error.Conflict("user.not_editable", $"A user who is {current.Status} cannot be edited."));
        }

        if (current.RowVersion != expected)
        {
            return Result.Failure<UserDto>(Error.Conflict("user.stale_version", "The user was changed by someone else; reload and retry."));
        }

        var fields = new List<string>();
        var displayName = Pick(command.DisplayName, current.DisplayName, "displayName", fields);
        var locale = UserLocale.Validate(Pick(command.Locale, current.Locale, "locale", fields));
        if (locale.IsFailure)
        {
            return Result.Failure<UserDto>(locale.Error);
        }

        var timezone = Pick(command.Timezone, current.Timezone, "timezone", fields);
        if (timezone is not null && (timezone.Length > 64 || !TimeZoneInfo.TryFindSystemTimeZoneById(timezone, out _)))
        {
            return Result.Failure<UserDto>(Error.Validation("user.timezone_invalid", "The timezone must be an IANA name such as 'Europe/Berlin'."));
        }

        var attributes = new Dictionary<string, System.Text.Json.JsonElement>(current.Attributes ?? new Dictionary<string, System.Text.Json.JsonElement>());
        foreach (var (key, value) in command.Attributes ?? new Dictionary<string, System.Text.Json.JsonElement>())
        {
            if (value.ValueKind == System.Text.Json.JsonValueKind.Null)
            {
                attributes.Remove(key);
            }
            else
            {
                attributes[key] = value;
            }

            fields.Add("attributes." + key);
        }

        var validated = UserAttributes.Validate(attributes);
        if (validated.IsFailure)
        {
            return Result.Failure<UserDto>(validated.Error);
        }

        if (fields.Count > 0 && !await store.UpdateProfileAsync(command.UserId, expected, displayName, locale.Value, timezone, validated.Value, cancellationToken))
        {
            return Result.Failure<UserDto>(Error.Conflict("user.stale_version", "The user was changed by someone else; reload and retry."));
        }

        if (fields.Count > 0)
        {
            await outbox.EnqueueAsync(
                EventEnvelope.Create(UserEventTypes.UserUpdated, new OrganizationId(organization), correlation.Id, actor.Actor, new UserUpdated(command.UserId, current.Status, fields), clock),
                cancellationToken);
        }

        return Result.Success(current with
        {
            DisplayName = displayName,
            Locale = locale.Value,
            Timezone = timezone,
            Attributes = CreateUserHandler.ParseAttributes(validated.Value),
            RowVersion = fields.Count > 0 ? expected + 1 : expected,
        });
    }

    private static string? Pick(string? given, string? existing, string name, List<string> fields)
    {
        if (given is null)
        {
            return existing;
        }

        fields.Add(name);
        return string.IsNullOrWhiteSpace(given) ? null : given.Trim();
    }
}

/// <summary>
/// FR-USR-001 lifecycle (state-machines.md): every transition needs a reason (1 to 500 characters, kept in <c>status_reason</c>, never in events). Leaving the <c>Active</c> state
/// (suspend, deactivate, archive) ends the user's sessions and token families now (BR-012, AS-USR-16), because only an Active user may authenticate.
/// </summary>
public interface IUserLifecycleCommand
{
    Guid UserId { get; }

    string? Reason { get; }
}

public sealed record SuspendUserCommand(Guid UserId, string? Reason) : ICommand<UserStatusDto>, IUserLifecycleCommand, IOrganizationScopedCommand, IPermissionGuarded, IAuditedCommand<UserStatusDto>, IRequiresStepUp
{
    string IPermissionGuarded.Permission => "user.suspend";

    string IAuditedCommand.AuditAction => "user.suspend";

    AuditDetails IAuditedCommand<UserStatusDto>.Audit(UserStatusDto response, OrganizationId? organization) => AuditDetails.On("user", UserId);

    AuditDetails IAuditedCommand.Attempted(OrganizationId? organization) => AuditDetails.On("user", UserId);
}

/// <summary>Suspended or Inactive → Active. Sessions and tokens ended earlier stay ended.</summary>
public sealed record ReactivateUserCommand(Guid UserId, string? Reason) : ICommand<UserStatusDto>, IUserLifecycleCommand, IOrganizationScopedCommand, IPermissionGuarded, IAuditedCommand<UserStatusDto>
{
    string IPermissionGuarded.Permission => "user.activate";

    string IAuditedCommand.AuditAction => "user.activate";

    AuditDetails IAuditedCommand<UserStatusDto>.Audit(UserStatusDto response, OrganizationId? organization) => AuditDetails.On("user", UserId);

    AuditDetails IAuditedCommand.Attempted(OrganizationId? organization) => AuditDetails.On("user", UserId);
}

public sealed record DeactivateUserCommand(Guid UserId, string? Reason) : ICommand<UserStatusDto>, IUserLifecycleCommand, IOrganizationScopedCommand, IPermissionGuarded, IAuditedCommand<UserStatusDto>, IRequiresStepUp
{
    string IPermissionGuarded.Permission => "user.deactivate";

    string IAuditedCommand.AuditAction => "user.deactivate";

    AuditDetails IAuditedCommand<UserStatusDto>.Audit(UserStatusDto response, OrganizationId? organization) => AuditDetails.On("user", UserId);

    AuditDetails IAuditedCommand.Attempted(OrganizationId? organization) => AuditDetails.On("user", UserId);
}

public sealed record ArchiveUserCommand(Guid UserId, string? Reason) : ICommand<UserStatusDto>, IUserLifecycleCommand, IOrganizationScopedCommand, IPermissionGuarded, IAuditedCommand<UserStatusDto>, IRequiresStepUp
{
    string IPermissionGuarded.Permission => "user.archive";

    string IAuditedCommand.AuditAction => "user.archive";

    AuditDetails IAuditedCommand<UserStatusDto>.Audit(UserStatusDto response, OrganizationId? organization) => AuditDetails.On("user", UserId);

    AuditDetails IAuditedCommand.Attempted(OrganizationId? organization) => AuditDetails.On("user", UserId);
}

/// <summary>Archived → Inactive.</summary>
public sealed record RestoreUserCommand(Guid UserId, string? Reason) : ICommand<UserStatusDto>, IUserLifecycleCommand, IOrganizationScopedCommand, IPermissionGuarded, IAuditedCommand<UserStatusDto>
{
    string IPermissionGuarded.Permission => "user.restore";

    string IAuditedCommand.AuditAction => "user.restore";

    AuditDetails IAuditedCommand<UserStatusDto>.Audit(UserStatusDto response, OrganizationId? organization) => AuditDetails.On("user", UserId);

    AuditDetails IAuditedCommand.Attempted(OrganizationId? organization) => AuditDetails.On("user", UserId);
}

/// <summary>FR-USR-004 / AS-USR-09: an administrator ends a lockout (the failure counter and the lock time). 409 when the user is not locked. The status is not changed.</summary>
public sealed record UnlockUserCommand(Guid UserId, string? Reason) : ICommand<UserStatusDto>, IUserLifecycleCommand, IOrganizationScopedCommand, IPermissionGuarded, IAuditedCommand<UserStatusDto>, IRequiresStepUp
{
    string IPermissionGuarded.Permission => "user.unlock";

    string IAuditedCommand.AuditAction => "user.unlock";

    AuditDetails IAuditedCommand<UserStatusDto>.Audit(UserStatusDto response, OrganizationId? organization) => AuditDetails.On("user", UserId);

    AuditDetails IAuditedCommand.Attempted(OrganizationId? organization) => AuditDetails.On("user", UserId);
}

public sealed class UserStatusHandlers(
    IUserStore store,
    IOrganizationContextAccessor context,
    IEventOutbox outbox,
    IClock clock,
    ICurrentActor actor,
    ICorrelationContext correlation,
    LastOwnerGuard lastOwner,
    ISessionService? sessions = null,
    IUserTokenRevoker? tokens = null) :
    ICommandHandler<SuspendUserCommand, UserStatusDto>,
    ICommandHandler<ReactivateUserCommand, UserStatusDto>,
    ICommandHandler<DeactivateUserCommand, UserStatusDto>,
    ICommandHandler<ArchiveUserCommand, UserStatusDto>,
    ICommandHandler<RestoreUserCommand, UserStatusDto>,
    ICommandHandler<UnlockUserCommand, UserStatusDto>
{
    public const int MaxReasonLength = 500;

    public Task<Result<UserStatusDto>> HandleAsync(SuspendUserCommand command, CancellationToken cancellationToken) => ChangeAsync(command, u => u.Suspend(), endAccess: true, cancellationToken);

    public async Task<Result<UserStatusDto>> HandleAsync(ReactivateUserCommand command, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(command);
        var awaiting = await store.IsAwaitingApprovalAsync(command.UserId, cancellationToken);
        var result = await ChangeAsync(command, u => awaiting ? u.Approve() : u.Reactivate(), endAccess: false, cancellationToken);
        if (awaiting && result.IsSuccess)
        {
            var organization = (context.Current ?? throw new OrganizationContextMissingException()).OrganizationId.Value;
            await outbox.EnqueueAsync(
                EventEnvelope.Create(UserEventTypes.RegistrationApproved, new OrganizationId(organization), correlation.Id, actor.Actor, new UserRegistrationStep(command.UserId), clock),
                default);
        }

        return result;
    }

    public Task<Result<UserStatusDto>> HandleAsync(DeactivateUserCommand command, CancellationToken cancellationToken) => ChangeAsync(command, u => u.Deactivate(), endAccess: true, cancellationToken);

    public Task<Result<UserStatusDto>> HandleAsync(ArchiveUserCommand command, CancellationToken cancellationToken) => ChangeAsync(command, u => u.Archive(), endAccess: true, cancellationToken);

    public Task<Result<UserStatusDto>> HandleAsync(RestoreUserCommand command, CancellationToken cancellationToken) => ChangeAsync(command, u => u.Restore(), endAccess: false, cancellationToken);

    public async Task<Result<UserStatusDto>> HandleAsync(UnlockUserCommand command, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(command);
        if (CheckReason(command) is { } invalid)
        {
            return invalid;
        }

        if (await store.FindAsync(command.UserId, cancellationToken) is not { } user)
        {
            return Result.Failure<UserStatusDto>(Error.NotFound("user.not_found", "No such user."));
        }

        if (!await store.UnlockAsync(command.UserId, command.Reason!.Trim(), cancellationToken))
        {
            return Result.Failure<UserStatusDto>(Error.Conflict("user.not_locked", "The user is not locked."));
        }

        await PublishAsync(command.UserId, user.Status);
        return Result.Success(new UserStatusDto(command.UserId, user.Status.ToString()));
    }

    private static Result<UserStatusDto>? CheckReason(IUserLifecycleCommand command) =>
        string.IsNullOrWhiteSpace(command.Reason) || command.Reason.Trim().Length > MaxReasonLength
            ? Result.Failure<UserStatusDto>(Error.Validation("user.reason_required", $"A reason of 1 to {MaxReasonLength} characters is required."))
            : null;

    private async Task<Result<UserStatusDto>> ChangeAsync(IUserLifecycleCommand command, Func<User, Result<User>> transition, bool endAccess, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(command);
        if (CheckReason(command) is { } invalid)
        {
            return invalid;
        }

        var organization = (context.Current ?? throw new OrganizationContextMissingException()).OrganizationId.Value;
        if (await store.FindAsync(command.UserId, cancellationToken) is not { } user)
        {
            return Result.Failure<UserStatusDto>(Error.NotFound("user.not_found", "No such user."));
        }

        var changed = transition(user);
        if (changed.IsFailure)
        {
            return Result.Failure<UserStatusDto>(changed.Error);
        }

        // Only someone who can sign in now counts as an owner, so only leaving Active can take the last one away.
        if (endAccess && user.Status == UserStatus.Active
            && await lastOwner.EnsureAnotherOwnerAsync(organization, command.UserId, cancellationToken) is { IsFailure: true } refused)
        {
            return Result.Failure<UserStatusDto>(refused.Error);
        }

        await store.SetStatusAsync(command.UserId, changed.Value.Status, command.Reason!.Trim(), cancellationToken);
        if (endAccess)
        {
            // BR-012 / BR-013: end the SSO sessions and every token family of the user, so nothing issued earlier keeps working.
            if (sessions is not null)
            {
                await sessions.RevokeAllForUserAsync(organization, command.UserId, cancellationToken);
            }

            if (tokens is not null)
            {
                await tokens.RevokeForUserAsync(organization, command.UserId, cancellationToken);
            }
        }

        await PublishAsync(command.UserId, changed.Value.Status);
        return Result.Success(new UserStatusDto(command.UserId, changed.Value.Status.ToString()));
    }

    private Task PublishAsync(Guid userId, UserStatus status) =>
        outbox.EnqueueAsync(
            EventEnvelope.Create(
                UserEventTypes.UserUpdated,
                new OrganizationId((context.Current ?? throw new OrganizationContextMissingException()).OrganizationId.Value),
                correlation.Id,
                actor.Actor,
                new UserUpdated(userId, status.ToString()),
                clock),
            default);
}


/// <summary>Read port of module 004 for the admin API: users of the current organization (RLS) with their primary email.</summary>
public interface IUserReader
{
    Task<UserDto?> GetAsync(Guid userId, CancellationToken cancellationToken);

    Task<IReadOnlyList<UserDto>> ListAsync(UserSearch search, int limit, Guid? after, CancellationToken cancellationToken);
}

/// <summary>
/// What the user list is narrowed by (FR-USR-001); everything given must hold. <c>Text</c> is the beginning of a username, display name or email address, <c>Email</c> the beginning of an
/// email address, both without regard to case; <c>Status</c> is a state name of the user lifecycle.
/// </summary>
public sealed record UserSearch(string? Text = null, string? Status = null, string? Email = null)
{
    public const int MaxLength = 100;

    public static readonly UserSearch All = new();

    /// <summary>Blank values mean no restriction; a value that is too long, or a status that is no state name, is refused rather than ignored.</summary>
    public static Result<UserSearch> From(string? text, string? status, string? email)
    {
        static string? Blank(string? value) => string.IsNullOrWhiteSpace(value) ? null : value.Trim();
        var (t, s, e) = (Blank(text), Blank(status), Blank(email));
        if (t is { Length: > MaxLength } || e is { Length: > MaxLength } || (t?.Contains('\0', StringComparison.Ordinal) ?? false) || (e?.Contains('\0', StringComparison.Ordinal) ?? false))
        {
            return Result.Failure<UserSearch>(Error.Validation("user.search_invalid", "A search text has at most 100 characters."));
        }

        return s is not null && !Enum.GetNames<UserStatus>().Contains(s, StringComparer.Ordinal)
            ? Result.Failure<UserSearch>(Error.Validation("user.search_invalid", "Unknown user status."))
            : Result.Success(new UserSearch(t, s, e));
    }
}

/// <summary>Read side of module 004 (permission <c>user.read</c>).</summary>
public sealed class UserQueries(IUserReader reader, IPermissionAuthorizer authorizer, IUnitOfWork unitOfWork)
{
    public const int MaxPageSize = 200;

    public async Task<Result<UserDto>> GetAsync(Guid id, CancellationToken cancellationToken)
    {
        if (!await authorizer.IsAllowedAsync("user.read", cancellationToken))
        {
            return Result.Failure<UserDto>(Error.Forbidden("authz.denied", "You are not allowed to perform this action."));
        }

        await unitOfWork.BeginAsync(cancellationToken);
        try
        {
            return await reader.GetAsync(id, cancellationToken) is { } user ? Result.Success(user) : Result.Failure<UserDto>(Error.NotFound("user.not_found", "No such user."));
        }
        finally
        {
            await unitOfWork.RollbackAsync(cancellationToken);
        }
    }

    public async Task<Result<UserPage>> ListAsync(int? limit, string? cursor, UserSearch search, CancellationToken cancellationToken)
    {
        if (!await authorizer.IsAllowedAsync("user.read", cancellationToken))
        {
            return Result.Failure<UserPage>(Error.Forbidden("authz.denied", "You are not allowed to perform this action."));
        }

        Guid? after = null;
        if (!string.IsNullOrEmpty(cursor))
        {
            if (!TryDecode(cursor, out var decoded))
            {
                return Result.Failure<UserPage>(Error.Validation("request.invalid_cursor", "The cursor is not valid."));
            }

            after = decoded;
        }

        var size = Math.Clamp(limit ?? 50, 1, MaxPageSize);
        await unitOfWork.BeginAsync(cancellationToken);
        try
        {
            var rows = await reader.ListAsync(search, size + 1, after, cancellationToken);
            var items = rows.Take(size).ToList();
            return Result.Success(new UserPage(items, rows.Count > size ? Encode(items[^1].Id) : null));
        }
        finally
        {
            await unitOfWork.RollbackAsync(cancellationToken);
        }
    }

    private static string Encode(Guid id) => Convert.ToBase64String(System.Text.Encoding.UTF8.GetBytes(id.ToString("N"))).TrimEnd('=').Replace('+', '-').Replace('/', '_');

    private static bool TryDecode(string cursor, out Guid id)
    {
        id = default;
        try
        {
            var padded = cursor.Replace('-', '+').Replace('_', '/');
            padded = padded.PadRight(padded.Length + ((4 - (padded.Length % 4)) % 4), '=');
            return Guid.TryParseExact(System.Text.Encoding.UTF8.GetString(Convert.FromBase64String(padded)), "N", out id);
        }
        catch (FormatException)
        {
            return false;
        }
    }
}
