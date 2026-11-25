namespace Synvro.Modules.UsersCredentials.Contracts;

public static class UserEventTypes
{
    public const string UserCreated = "user.created";
    public const string UserUpdated = "user.updated";
}

/// <summary>Event data carries ids and the status only; never the email, name or any credential (Constitution IV).</summary>
public sealed record UserCreated(Guid UserId, string Status);

public sealed record UserUpdated(Guid UserId, string Status, IReadOnlyList<string>? Fields = null);

/// <summary>A user as the admin API shows it (FR-USR-001). Never a credential.</summary>
public sealed record UserDto(Guid Id, string Username, string Status, string? Email, bool EmailVerified, string? DisplayName, string? Locale, string? Timezone, DateTimeOffset CreatedAt, IReadOnlyDictionary<string, System.Text.Json.JsonElement>? Attributes = null, [property: System.Text.Json.Serialization.JsonIgnore] int RowVersion = 0);

public sealed record UserPage(IReadOnlyList<UserDto> Items, string? NextCursor);

public sealed record UserStatusDto(Guid UserId, string Status);

public sealed record AuthenticatedUser(Guid UserId, string Username, string? DisplayName);

/// <summary>
/// Primary authentication by username or email and password (FR-AUT-001), for module 009. Every failure (unknown user, wrong password, inactive, locked, blank input) is the same
/// <c>authn.invalid_credentials</c> error with the same hashing work, so it reveals nothing about which accounts exist (AS-AUT-01).
/// </summary>
public interface IPasswordAuthenticator
{
    Task<Synvro.BuildingBlocks.Domain.Result<AuthenticatedUser>> AuthenticateAsync(Guid organizationId, string? identifier, string? password, CancellationToken cancellationToken);
}

/// <summary>The attributes a token or userinfo response may carry, by scope (FR-OID-004). The email is the primary one and only counts as verified when it is.</summary>
public sealed record UserProfile(Guid UserId, string Username, string? DisplayName, string? Locale, string? TimeZone, string? Email, bool EmailVerified);

/// <summary>Read side of module 004 for module 007. Returns <c>null</c> for an unknown user, one of another organization, or one who is not Active, so nothing is issued for them.</summary>
public interface IUserProfileReader
{
    Task<UserProfile?> FindAsync(Guid organizationId, Guid userId, CancellationToken cancellationToken);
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
}

/// <summary>Which users may sign in. Reads committed data on its own connection, scoped to the given organization: call it after taking <c>IOwnershipLock</c>.</summary>
public interface IActiveUserDirectory
{
    Task<IReadOnlySet<Guid>> ActiveAmongAsync(Guid organizationId, IReadOnlyCollection<Guid> userIds, CancellationToken cancellationToken);
}
