namespace Synvro.Modules.MfaTotp.Contracts;

/// <summary>What the user needs to enrol an authenticator app. The secret is shown once and never again (AS-MFA-01); <c>OtpAuthUri</c> is the content of the QR code.</summary>
public sealed record TotpEnrollment(string Secret, string OtpAuthUri);

/// <summary>Result of presenting a code. Callers show the same message for every failure; the distinction is for audit and for the login flow.</summary>
public enum MfaOutcome
{
    Success,
    Invalid,

    /// <summary>The code was valid but its time-step was already used (FR-MFA-002).</summary>
    Replay,

    /// <summary>Too many consecutive wrong codes; no code is checked until the lock ends, which happens by itself (progressive: 15 minutes, doubling per five failures, at most 24 hours).</summary>
    Locked,
    NotEnrolled,

    /// <summary>The login challenge is unknown, expired or already used: the user must start again with the password.</summary>
    ChallengeInvalid,
}

/// <summary>On success <c>UserId</c> is the user the challenge was issued for and <c>Amr</c> the RFC 8176 values to record in the session (<c>otp</c> and <c>mfa</c> for an app code, <c>mfa</c> for a recovery code).</summary>
public sealed record LoginChallengeResult(MfaOutcome Outcome, Guid? UserId, IReadOnlyList<string> Amr);

/// <summary>
/// TOTP second factor (module 010, FR-MFA-001/002) for module 009's login step and for the account pages. Every operation is scoped to one organization.
/// A code is only ever checked after the password was authenticated: the caller (module 009) must hold a successful first factor for this user before it calls
/// <see cref="VerifyTotpAsync"/> or <see cref="VerifyRecoveryCodeAsync"/>; there is no sign-in by code alone.
/// </summary>
public interface IMfaService
{
    /// <summary>Starts (or restarts, while still unconfirmed) enrolment. Null when the user already has an active authenticator: removal comes first.</summary>
    Task<TotpEnrollment?> BeginTotpEnrollmentAsync(Guid organizationId, Guid userId, string issuer, string accountName, CancellationToken cancellationToken);

    /// <summary>Activates the factor when the code is valid; until then it is not active.</summary>
    Task<MfaOutcome> ConfirmTotpEnrollmentAsync(Guid organizationId, Guid userId, string? code, CancellationToken cancellationToken);

    Task<MfaOutcome> VerifyTotpAsync(Guid organizationId, Guid userId, string? code, CancellationToken cancellationToken);

    Task<bool> HasActiveTotpAsync(Guid organizationId, Guid userId, CancellationToken cancellationToken);

    /// <summary>
    /// Creates 10 single-use recovery codes, shown once (FR-MFA-003); any earlier set stops working. Null when the user has no active authenticator.
    /// Codes look like <c>ABCD-EFGH-JKLM-NPQR</c> (80 bits).
    /// </summary>
    Task<IReadOnlyList<string>?> RegenerateRecoveryCodesAsync(Guid organizationId, Guid userId, CancellationToken cancellationToken);

    /// <summary>Consumes one recovery code. Wrong codes count towards the same lock as wrong TOTP codes (AS-MFA-03).</summary>
    Task<MfaOutcome> VerifyRecoveryCodeAsync(Guid organizationId, Guid userId, string? code, CancellationToken cancellationToken);

    Task<int> RemainingRecoveryCodesAsync(Guid organizationId, Guid userId, CancellationToken cancellationToken);

    /// <summary>
    /// The second step of a sign-in. Module 009 calls this only after the password was authenticated, and keeps the returned opaque token in a browser-bound cookie. The token lives 5 minutes,
    /// is stored only as a hash and works for one successful verification; wrong codes leave it usable (the account lock of AS-MFA-03 limits attempts).
    /// </summary>
    Task<string> CreateLoginChallengeAsync(Guid organizationId, Guid userId, CancellationToken cancellationToken);

    /// <summary>Checks an app code (six digits) or a recovery code against the challenge's user. Never takes a user id from the caller: the challenge decides who is being verified.</summary>
    /// <summary>
    /// Module 009's enrol-at-login step (FR-MFA-004, organization requires MFA): the user the challenge was issued for, provided the challenge is valid and that user has no active authenticator yet; otherwise null.
    /// Does not consume the challenge.
    /// </summary>
    Task<Guid?> ResolveEnrollmentChallengeAsync(Guid organizationId, string? challengeToken, CancellationToken cancellationToken);

    /// <summary>Uses up the challenge once the enrolment was confirmed. False when it was already used (of two concurrent submissions only one gets the session).</summary>
    Task<bool> CompleteEnrollmentChallengeAsync(Guid organizationId, string? challengeToken, CancellationToken cancellationToken);

    /// <summary>
    /// The user a valid second-step challenge was issued for, without using it up (FR-MFA-008: module 009 then checks the response with the person's enrolled authenticators). Null when it is unknown, expired or used.
    /// The caller never takes a user id from the request.
    /// </summary>
    Task<Guid?> ResolveLoginChallengeAsync(Guid organizationId, string? challengeToken, CancellationToken cancellationToken);

    /// <summary>Uses the challenge up after the response was right. False when it was already used (of two concurrent correct submissions only one gets the session).</summary>
    Task<bool> ConsumeLoginChallengeAsync(Guid organizationId, string? challengeToken, CancellationToken cancellationToken);

    Task<LoginChallengeResult> VerifyLoginChallengeAsync(Guid organizationId, string? challengeToken, string? code, CancellationToken cancellationToken);

    /// <summary>
    /// Removes the user's own authenticator and recovery codes (FR-MFA-004, AS-MFA-06). Re-authentication is the code itself: a current app code or an unused recovery code must be presented now,
    /// under the same replay protection and lock as a sign-in. The caller must also hold a session that passed the second step. Administrator reset is a separate, audited command.
    /// </summary>
    Task<MfaOutcome> RemoveTotpAsync(Guid organizationId, Guid userId, string? code, CancellationToken cancellationToken);
}

public static class MfaEventTypes
{
    public const string Reset = "mfa.reset";

    public const string RecoveryCodeUsed = "mfa.recovery_code_used";

    public const string Locked = "mfa.locked";
}

/// <summary>Ids only. Written in the same transaction that consumes the code (FR-MFA-003, AS-MFA-04).</summary>
public sealed record MfaRecoveryCodeUsed(Guid UserId);

/// <summary>Ids only; a notification to the user (module 003) is built from this event once it exists.</summary>
public sealed record MfaReset(Guid UserId);

/// <summary>The second step's temporary lock started (FR-USR-004, AS-USR-27). Ids only.</summary>
public sealed record MfaLocked(Guid UserId);

public sealed record MfaResetDto(Guid UserId);

/// <summary>One MFA event of a user (FR-MFA-007). <paramref name="Event"/> is <c>enrolled</c>, <c>removed</c>, <c>reset</c>, <c>challenge_failed</c> or <c>recovery_code_used</c>; <paramref name="Actor"/> is
/// who did it and is absent for a refused code, which has no signed-in actor. No secret, code or client address is part of it.</summary>
public sealed record MfaHistoryItem(DateTimeOffset At, string Event, string MethodId, [property: System.Text.Json.Serialization.JsonIgnore(Condition = System.Text.Json.Serialization.JsonIgnoreCondition.WhenWritingNull)] Guid? Actor);

public sealed record MfaHistoryPage(IReadOnlyList<MfaHistoryItem> Items, [property: System.Text.Json.Serialization.JsonIgnore(Condition = System.Text.Json.Serialization.JsonIgnoreCondition.WhenWritingNull)] string? NextCursor);
