namespace Synvro.Modules.AuthFlows.Api;

// What the account API answers with. Named so that each route can declare its type (FR-API-001).
public sealed record OwnConsentItem(Guid Id, Guid ApplicationId, string ApplicationName, IReadOnlyList<string> GrantedScopes, DateTimeOffset GrantedAt, DateTimeOffset? ExpiresAt);

public sealed record OwnSessionItem(Guid Id, DateTimeOffset CreatedAt, DateTimeOffset LastSeenAt, DateTimeOffset IdleExpiresAt, DateTimeOffset AbsoluteExpiresAt, string Status, bool Current, bool Unusual = false);

public sealed record LoginHistoryItem(DateTimeOffset At, string Outcome, IReadOnlyList<string> Methods, string? Failure);

public sealed record DeviceChallengeResponse(Guid ChallengeId, string Nonce, DateTimeOffset ExpiresAt);

public sealed record MfaStatusResponse(bool TotpEnabled, int RecoveryCodesRemaining, bool SecondStepPassed, IReadOnlyList<SecondStepMethodItem> Methods);

public sealed record SecondStepMethodItem(string MethodId, string Role);

public sealed record TotpEnrollmentResponse(string Secret, string SecretUri);

public sealed record RecoveryCodesResponse(IReadOnlyList<string> Codes, DateTimeOffset GeneratedAt);

public sealed record DataExportResponse(Guid JobId, string Status);

public sealed record OwnProfileResponse(string Username, string? DisplayName, string? Locale, string? Timezone, string? Email, bool EmailVerified);
