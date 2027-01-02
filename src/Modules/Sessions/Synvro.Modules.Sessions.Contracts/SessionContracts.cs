namespace Synvro.Modules.Sessions.Contracts;

/// <summary>A valid session. <c>AuthTime</c> is when the user authenticated (becomes <c>auth_time</c>), <c>Amr</c> the methods used (<c>pwd</c>, <c>otp</c>, ...).</summary>
public sealed record SessionInfo(Guid SessionId, Guid UserId, DateTimeOffset AuthTime, IReadOnlyList<string> Amr);

/// <summary>The opaque token is shown once, to be set as the session cookie; only its hash is stored.</summary>
public sealed record CreatedSession(string Token, SessionInfo Session);

/// <summary>
/// Server-side SSO sessions (module 011, FR-SES-001/002) for module 009 (login, logout) and module 007 (revocation checks). Every operation is scoped to one organization: a token of
/// one organization is never valid in another.
/// </summary>
/// <summary>The answer to a sign-in that is about to start a session (FR-SES-002, AS-SES-03). <see cref="Ended"/> are the sessions the organization's limit ended to make room; the caller revokes their tokens.</summary>
public sealed record SessionAdmission(bool Allowed, IReadOnlyList<Guid> Ended)
{
    public static SessionAdmission Open { get; } = new(true, []);
}

public interface ISessionService
{
    /// <summary>
    /// Asked just before <see cref="CreateAsync"/>: with the organization's concurrent-session limit reached, either ends the person's oldest live sessions to make room (evict-oldest) or says
    /// no (block). Without a limit it admits and ends nothing. A default for test doubles; the real service answers.
    /// </summary>
    Task<SessionAdmission> AdmitAsync(Guid organizationId, Guid userId, CancellationToken cancellationToken) => Task.FromResult(SessionAdmission.Open);

    Task<CreatedSession> CreateAsync(Guid organizationId, Guid userId, IReadOnlyList<string> amr, CancellationToken cancellationToken);

    /// <summary>The session when the token is known, not revoked, within its idle timeout and its absolute lifetime; null otherwise. Records activity.</summary>
    /// <summary>A session on a device that has just proven itself (FR-SES-008).</summary>
    Task<CreatedSession> CreateOnDeviceAsync(Guid organizationId, Guid userId, IReadOnlyList<string> amr, Guid? deviceId, CancellationToken cancellationToken) =>
        deviceId is null ? CreateAsync(organizationId, userId, amr, cancellationToken) : throw new NotSupportedException("This session service cannot bind a device.");

    /// <summary>Flags a session just created as unusual (FR-SES-004). A default for test doubles.</summary>
    Task MarkUnusualAsync(Guid organizationId, Guid sessionId, CancellationToken cancellationToken) => Task.CompletedTask;

    Task<SessionInfo?> ValidateAsync(Guid organizationId, string? token, CancellationToken cancellationToken);

    /// <summary>
    /// Whether the session is still inside its absolute lifetime (AS-SES-19), for module 007 when a code or refresh token of it is exchanged. Idle expiry and revocation are not
    /// judged here: a new sign-in revokes the session it replaces, and the paths that end a user's access revoke the tokens themselves. False when unknown or of another organization.
    /// </summary>
    Task<bool> IsWithinLifetimeAsync(Guid organizationId, Guid sessionId, CancellationToken cancellationToken);

    /// <summary>Ends the session (logout). False when the token was unknown or already revoked.</summary>
    Task<bool> RevokeAsync(Guid organizationId, string? token, CancellationToken cancellationToken);

    /// <summary>Ends one session by id (module 007 on refresh-token reuse). False when unknown, of another organization or already ended.</summary>
    Task<bool> RevokeByIdAsync(Guid organizationId, Guid sessionId, CancellationToken cancellationToken);

    /// <summary>Ends every session of a user (suspension, password reset). Returns how many were ended.</summary>
    Task<int> RevokeAllForUserAsync(Guid organizationId, Guid userId, CancellationToken cancellationToken);

    /// <summary>
    /// When the organization last signed everyone out (FR-SES-013): a person who signed in at or before then is not accepted, whatever session or token they hold. Null when never. A
    /// default of null is for test doubles; the real service always answers.
    /// </summary>
    Task<DateTimeOffset?> SignedOutBeforeAsync(Guid organizationId, CancellationToken cancellationToken) => Task.FromResult<DateTimeOffset?>(null);
}

/// <summary>Signs everyone out of one organization at once (FR-SES-013).</summary>
public interface IOrganizationSessionSignOut
{
    /// <summary>From now on nothing signed in before is accepted, and every open session ends. Returns how many sessions were open.</summary>
    Task<int> SignOutAllAsync(Guid organizationId, CancellationToken cancellationToken);
}

/// <summary>For a user who changes their own password and stays signed in where they did it (FR-USR-003).</summary>
public interface ISessionRotation
{
    /// <summary>
    /// The session by id while it is live: not ended, not idle too long and within its lifetime; null otherwise, and for one of another organization. For a token that was issued under
    /// it (the account API). It does not count as use of the session.
    /// </summary>
    Task<SessionInfo?> FindLiveAsync(Guid organizationId, Guid sessionId, CancellationToken cancellationToken);

    /// <summary>Ends every session of the user but <paramref name="keepSessionId"/>. Returns how many were ended.</summary>
    Task<int> RevokeOthersForUserAsync(Guid organizationId, Guid userId, Guid keepSessionId, CancellationToken cancellationToken);

    /// <summary>Gives a live session a new token; the old one stops working. The session keeps its id, times and methods. Null when it is unknown or ended.</summary>
    Task<string?> RotateAsync(Guid organizationId, Guid sessionId, CancellationToken cancellationToken);
}

/// <summary>One of a person's own live sessions (FR-SES-003). Nothing about the device or the place is stored yet, so none is given.</summary>
public sealed record OwnSession(Guid Id, DateTimeOffset CreatedAt, DateTimeOffset LastSeenAt, DateTimeOffset IdleExpiresAt, DateTimeOffset AbsoluteExpiresAt, bool Current, bool Unusual = false);

/// <summary>A person's own sessions, for the account API (FR-SES-003). Every call names the person: a session of anyone else is never listed or ended.</summary>
public interface IAccountSessions
{
    /// <summary>The person's live sessions, newest first; the one with <paramref name="currentSessionId"/> is marked.</summary>
    Task<IReadOnlyList<OwnSession>> ListAsync(Guid organizationId, Guid userId, Guid currentSessionId, CancellationToken cancellationToken);

    /// <summary>Ends one of the person's own live sessions, as them. False when it is unknown, ended, of someone else or of another organization.</summary>
    Task<bool> EndAsync(Guid organizationId, Guid userId, Guid sessionId, CancellationToken cancellationToken);

    /// <summary>Ends every live session of the person but <paramref name="keepSessionId"/>, as them; returns the ids ended.</summary>
    Task<IReadOnlyList<Guid>> EndOthersAsync(Guid organizationId, Guid userId, Guid keepSessionId, CancellationToken cancellationToken);
}

/// <summary>A live session of some user, as an administrator sees it (FR-SES-003). No token, hash, device or place.</summary>
public sealed record UserSession(Guid Id, DateTimeOffset CreatedAt, DateTimeOffset LastSeenAt, DateTimeOffset IdleExpiresAt, DateTimeOffset AbsoluteExpiresAt, bool Unusual = false);

/// <summary>Another user's sessions, for the admin API. The caller is authorized by whoever uses this; every call is scoped to one organization and one user.</summary>
public interface IUserSessionAdministration
{
    /// <summary>Up to <paramref name="limit"/> live sessions of the user, newest first, with ids below <paramref name="beforeId"/> when given (ids are UUIDv7, so id order is age order).</summary>
    Task<IReadOnlyList<UserSession>> ListLiveAsync(Guid organizationId, Guid userId, Guid? beforeId, int limit, CancellationToken cancellationToken);

    /// <summary>Ends the session if it is the user's and still open. False when it is unknown, of someone else or of another organization; true for the user's session also when it had already ended.</summary>
    Task<bool> EndForUserAsync(Guid organizationId, Guid userId, Guid sessionId, CancellationToken cancellationToken);
}

public static class SessionCookies
{
    /// <summary>The SSO session cookie. <c>__Host-</c> forces Secure, no Domain and Path=/ (AS-AUT-11).</summary>
    public const string Name = "__Host-synvro_session";
}
