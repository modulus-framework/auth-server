namespace Synvro.Modules.UsersCredentials.Contracts;

public static class UserEventTypes
{
    public const string UserCreated = "user.created";
    public const string UserUpdated = "user.updated";

    public const string UnusualSignIn = "user.unusual_sign_in";

    public const string UserLocked = "user.locked";

    public const string RegistrationWaiting = "user.registration_waiting";

    public const string RegistrationApproved = "user.registration_approved";

    public const string PasswordChanged = "user.password_changed";
    public const string DeletionRequested = "user.deletion_requested";
    public const string Deleted = "user.deleted";
}

/// <summary>A user chose a new password while signed in (<c>AtSignIn</c> false), or before a sign-in could complete. The id and that only.</summary>
public sealed record UserPasswordChanged(Guid UserId, bool AtSignIn = false);

public static class ForcedPasswordChangeErrors
{
    /// <summary>The step cannot be used: sign in again.</summary>
    public const string Over = "user.password_change_over";
}

/// <summary>The sign-in that was held back, once the new password is saved: whose it is and how they authenticated.</summary>
public sealed record ForcedPasswordChanged(Guid UserId, IReadOnlyList<string> Amr);

/// <summary>
/// A password that must be replaced before a sign-in completes (FR-USR-003, "forced change"), for module 009. Call <see cref="BeginAsync"/> after every other step of a password sign-in
/// and before any session exists.
/// </summary>
public interface IForcedPasswordChange
{
    /// <summary>How long the step stays open.</summary>
    static readonly TimeSpan Lifetime = TimeSpan.FromMinutes(5);

    /// <summary>
    /// Null when the sign-in may complete. Otherwise the one-time value the browser keeps while it chooses a new password: no session may be created. The value is a secret: set it
    /// HttpOnly and Secure, and never log it.
    /// </summary>
    Task<string?> BeginAsync(Guid organizationId, Guid userId, IReadOnlyList<string> amr, CancellationToken cancellationToken);

    /// <summary>Whether the value still opens a step in this organization.</summary>
    Task<bool> IsOpenAsync(Guid organizationId, string? challenge, CancellationToken cancellationToken);

    /// <summary>Saves the new password and ends the step. <see cref="ForcedPasswordChangeErrors.Over"/> when the step cannot be used; a policy error (message safe to show) keeps it open.</summary>
    Task<Synvro.BuildingBlocks.Domain.Result<ForcedPasswordChanged>> CompleteAsync(Guid organizationId, string? challenge, string? newPassword, CancellationToken cancellationToken);
}

/// <summary>Event data carries ids and the status only; never the email, name or any credential (Constitution IV).</summary>
public sealed record UserCreated(Guid UserId, string Status);

/// <summary>The values of <see cref="UserLocked.Lock"/>.</summary>
public static class UserLockTypes
{
    public const string AccountPassword = "account_password";

    public const string KnownBrowserPassword = "known_browser_password";
}

/// <summary>A registration started to wait for approval, or was approved (FR-USR-002). The id only.</summary>
public sealed record UserRegistrationStep(Guid UserId);

/// <summary>A temporary password lock started (FR-USR-004). Ids and the type only.</summary>
/// <summary>A sign-in from a browser or network not used for the account before (FR-AUT-006).</summary>
public sealed record UnusualSignIn(Guid UserId);

public sealed record UserLocked(Guid UserId, string Lock);

public sealed record UserUpdated(Guid UserId, string Status, IReadOnlyList<string>? Fields = null);

/// <summary>A user as the admin API shows it (FR-USR-001). Never a credential.</summary>
public sealed record UserDto(Guid Id, string Username, string Status, string? Email, bool EmailVerified, string? DisplayName, string? Locale, string? Timezone, DateTimeOffset CreatedAt, IReadOnlyDictionary<string, System.Text.Json.JsonElement>? Attributes = null, [property: System.Text.Json.Serialization.JsonIgnore] int RowVersion = 0, bool MustChangePassword = false, bool AwaitingApproval = false);

public sealed record UserPage(IReadOnlyList<UserDto> Items, string? NextCursor);

public sealed record UserStatusDto(Guid UserId, string Status);

/// <summary>The answer of requiring a password change: the HTTP operation has no body.</summary>
public sealed record PasswordChangeRequiredDto(Guid UserId);

public sealed record AuthenticatedUser(Guid UserId, string Username, string? DisplayName);

/// <summary>
/// Primary authentication by username or email and password (FR-AUT-001), for module 009. Every failure (unknown user, wrong password, inactive, locked, blank input) is the same
/// <c>authn.invalid_credentials</c> error with the same hashing work, so it reveals nothing about which accounts exist (AS-AUT-01).
/// </summary>
public interface IPasswordAuthenticator
{
    /// <param name="browser">The cookie of <see cref="IKnownBrowsers"/> as the browser sent it, if it sent one.</param>
    Task<Synvro.BuildingBlocks.Domain.Result<AuthenticatedUser>> AuthenticateAsync(Guid organizationId, string? identifier, string? password, string? browser, CancellationToken cancellationToken);
}

/// <summary>
/// Browsers that completed a sign-in to an account (FR-USR-004, AS-USR-24): such a browser has its own failure count, and wrong passwords from other browsers cannot lock it out.
/// </summary>
public interface IKnownBrowsers
{
    /// <summary>How long a browser stays known after its last completed sign-in to the account.</summary>
    static readonly TimeSpan Lifetime = TimeSpan.FromDays(90);

    /// <summary>
    /// Call once every step of a sign-in has succeeded. Returns the cookie value the browser is to keep: a new value for this account, in place of any it had, beside those of other
    /// accounts. The value is a secret: set it HttpOnly and Secure, and never log it.
    /// </summary>
    Task<string> RememberAsync(Guid organizationId, Guid userId, string? browser, CancellationToken cancellationToken);

    /// <summary>
    /// <see cref="RememberAsync"/> for a sign-in from <paramref name="address"/>, which also says whether it came from a browser or network the account has not used before (FR-AUT-006). When it
    /// did, the audit record and the event that tells the person are written with it. An account's first sign-in is never unusual. A default for test doubles.
    /// </summary>
    async Task<SignInMemory> CompleteSignInAsync(Guid organizationId, Guid userId, string? browser, System.Net.IPAddress? address, CancellationToken cancellationToken) =>
        new(await RememberAsync(organizationId, userId, browser, cancellationToken), Unusual: false);
}

/// <summary>The cookie the browser is to keep, and whether the sign-in was unusual.</summary>
public sealed record SignInMemory(string Cookie, bool Unusual);

/// <summary>Whether the organization has this user, whatever their status: for another module's admin operations on a user.</summary>
public interface IUserDirectory
{
    Task<bool> ExistsAsync(Guid organizationId, Guid userId, CancellationToken cancellationToken);
}

/// <summary>A person as a report names them.</summary>
public sealed record RosterUser(Guid UserId, string Username);

/// <summary><paramref name="Total"/> counts everyone who matches, also beyond those given.</summary>
public sealed record RosterPage(IReadOnlyList<RosterUser> Users, int Total);

/// <summary>The people who can sign in to an organization, for reports of other modules.</summary>
public interface IUserRoster
{
    /// <summary>Active users other than <paramref name="except"/>, by username, at most <paramref name="limit"/> of them.</summary>
    Task<RosterPage> ActiveExceptAsync(Guid organizationId, IReadOnlyCollection<Guid> except, int limit, CancellationToken cancellationToken);
}

/// <summary>The attributes a token or userinfo response may carry, by scope (FR-OID-004). The email is the primary one and only counts as verified when it is.</summary>
public sealed record UserProfile(Guid UserId, string Username, string? DisplayName, string? Locale, string? TimeZone, string? Email, bool EmailVerified);

/// <summary>Read side of module 004 for module 007. Returns <c>null</c> for an unknown user, one of another organization, or one who is not Active, so nothing is issued for them.</summary>
public interface IUserProfileReader
{
    Task<UserProfile?> FindAsync(Guid organizationId, Guid userId, CancellationToken cancellationToken);
}

/// <summary>
/// A person's custom attributes, for the claim mappings of scopes (FR-USR-005, FR-APP-005). Empty for an unknown user, one of another organization, or one who is not Active.
/// </summary>
public interface IUserAttributeReader
{
    Task<IReadOnlyDictionary<string, System.Text.Json.JsonElement>> ReadAsync(Guid organizationId, Guid userId, CancellationToken cancellationToken);
}

/// <summary>A person's own profile as the Account Portal shows it. The username and the email address are shown and cannot be changed here.</summary>
public sealed record OwnProfile(string Username, string? DisplayName, string? Locale, string? Timezone, string? Email, bool EmailVerified);

/// <summary>
/// A signed-in user reads and edits their own profile (FR-ACC-001): display name, locale and time zone only. Both calls name no user other than the caller, who is the one the token says;
/// the organization comes from the request's context. Editing is audited as the person, in the transaction that saves it.
/// </summary>
public interface IOwnProfilePort
{
    Task<OwnProfile?> GetAsync(Guid userId, CancellationToken cancellationToken);

    /// <summary>A null field stays as it is; an empty one clears it. A value that breaks a rule gives <c>user.locale_invalid</c> or <c>user.timezone_invalid</c>.</summary>
    Task<Synvro.BuildingBlocks.Domain.Result<OwnProfile>> UpdateAsync(Guid userId, string? displayName, string? locale, string? timezone, CancellationToken cancellationToken);
}

/// <summary>
/// Password reset for module 009's pages (FR-USR-003). <c>RequestAsync</c> reveals nothing about which addresses exist (AB-09); <c>CompleteAsync</c> gives <c>password_reset.invalid_token</c> for every token
/// that cannot be used and a policy error (message safe to show) for a weak password.
/// </summary>
public interface IPasswordResetPort
{
    Task RequestAsync(Guid organizationId, Uri organizationBaseUri, string? email, CancellationToken cancellationToken);

    Task<Synvro.BuildingBlocks.Domain.Result> CompleteAsync(Guid organizationId, string? token, string? newPassword, CancellationToken cancellationToken);
}

/// <summary>
/// A signed-in user changes their own password (FR-USR-003), for module 009's account page. A wrong current password, a lock and an account that may not sign in are all
/// <c>user.current_password_wrong</c>; a new password that breaks a rule gives a policy error (message safe to show). The caller decides whether the session is strong enough.
/// </summary>
public interface IPasswordChangePort
{
    /// <param name="keepSessionId">The session making the change: every other one ends, and all refresh tokens.</param>
    /// <param name="browser">The cookie of <see cref="IKnownBrowsers"/> as the browser sent it, if it sent one.</param>
    Task<Synvro.BuildingBlocks.Domain.Result> ChangeAsync(Guid organizationId, Guid userId, Guid keepSessionId, string? currentPassword, string? newPassword, string? browser, CancellationToken cancellationToken);
}

/// <summary>Lifecycle of the newest invitation of a user (not the delivery of its email, which is a notification delivery with its own status).</summary>
public static class InvitationStatuses
{
    public const string Pending = "pending";
    public const string Expired = "expired";
    public const string Accepted = "accepted";
    public const string Revoked = "revoked";
}

/// <summary>An invitation as the admin API shows it: never the token or the address. <c>NotificationQueued</c> is set only by a send and says the email was handed to the queue, not that it was delivered.</summary>
public sealed record InvitationDto(string Status, DateTimeOffset IssuedAt, DateTimeOffset ExpiresAt, DateTimeOffset? AcceptedAt, DateTimeOffset? RevokedAt, bool? NotificationQueued);

/// <summary>Invitation lifecycle (T-INV). Sending again replaces the earlier link. The actor is recorded in the audit event.</summary>
public interface IInvitationPort
{
    /// <summary>Issues (or re-issues) an invitation. The invitation exists even when the email could not be queued: <c>NotificationQueued</c> tells which, and sending again retries.</summary>
    Task<Synvro.BuildingBlocks.Domain.Result<InvitationDto>> SendAsync(Guid organizationId, Uri organizationBaseUri, Guid userId, string actorType, Guid actorId, CancellationToken cancellationToken);

    /// <summary>Revokes the open invitation. Idempotent: with none open it returns the newest invitation as it is; <c>invitation.not_found</c> only when the user was never invited.</summary>
    Task<Synvro.BuildingBlocks.Domain.Result<InvitationDto>> RevokeAsync(Guid organizationId, Guid userId, string actorType, Guid actorId, CancellationToken cancellationToken);

    /// <summary>The newest invitation of the user, or <c>invitation.not_found</c>.</summary>
    Task<Synvro.BuildingBlocks.Domain.Result<InvitationDto>> GetAsync(Guid organizationId, Guid userId, CancellationToken cancellationToken);

    /// <summary>Sets the first password, verifies the invited email and activates the user. Policy errors have codes starting <c>user.password_</c>; any other failure is one generic invalid-link error.</summary>
    Task<Synvro.BuildingBlocks.Domain.Result> RedeemAsync(Guid organizationId, string? token, string? newPassword, CancellationToken cancellationToken);

    /// <summary>FR-RLM-009: the <c>Active</c> account an owner recovery link is for, while the link can still be used; null otherwise. Changes nothing.</summary>
    Task<RecoverySignIn?> PeekRecoveryAsync(Guid organizationId, string? token, CancellationToken cancellationToken);

    /// <summary>
    /// FR-RLM-009: makes that account an owner. The caller must have established that <paramref name="userId"/> signed in after the link was issued. Any failure is the generic
    /// invalid-link error.
    /// </summary>
    Task<Synvro.BuildingBlocks.Domain.Result> AcceptRecoveryAsync(Guid organizationId, string? token, Guid userId, CancellationToken cancellationToken);
}

public sealed record RecoverySignIn(Guid UserId, DateTimeOffset LinkIssuedAt);

/// <summary>Which users may sign in. Reads committed data on its own connection, scoped to the given organization: call it after taking <c>IOwnershipLock</c>.</summary>
public interface IActiveUserDirectory
{
    Task<IReadOnlySet<Guid>> ActiveAmongAsync(Guid organizationId, IReadOnlyCollection<Guid> userIds, CancellationToken cancellationToken);
}
