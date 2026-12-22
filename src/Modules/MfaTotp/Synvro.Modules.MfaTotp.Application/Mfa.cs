using System.Security.Cryptography;
using Synvro.Modules.MfaTotp.Contracts;

namespace Synvro.Modules.MfaTotp.Application;

/// <summary>
/// Progressive lockout, the same rule as module 004's password lockout (owner decision): from the fifth consecutive failure the account is locked for 15 minutes, doubling with every
/// further five failures, up to 24 hours. A success resets the counter. A lock always ends by itself; nothing needs an administrator to expire it. One central policy, not customisable
/// per organization yet. The counter is per account (factor); per-IP counters come with the Valkey rate limiting of ADR-009.
/// </summary>
public sealed record MfaPolicy(int Threshold = 5, TimeSpan BaseLock = default, TimeSpan MaxLock = default)
{
    public TimeSpan BaseLock { get; init; } = BaseLock == default ? TimeSpan.FromMinutes(15) : BaseLock;

    /// <summary>How long a login challenge lives *(proposed)*.</summary>
    public TimeSpan ChallengeLifetime { get; init; } = TimeSpan.FromMinutes(5);

    public TimeSpan MaxLock { get; init; } = MaxLock == default ? TimeSpan.FromHours(24) : MaxLock;

    /// <summary>The end of the lock after <paramref name="consecutiveFailures"/> failures, or null below the threshold.</summary>
    public DateTimeOffset? LockedUntil(int consecutiveFailures, DateTimeOffset now)
    {
        if (consecutiveFailures < Threshold)
        {
            return null;
        }

        var doublings = Math.Min((consecutiveFailures - Threshold) / Threshold, 10);
        var duration = TimeSpan.FromTicks(Math.Min(BaseLock.Ticks * (1L << doublings), MaxLock.Ticks));
        return now + duration;
    }
}

public sealed record TotpFactor(Guid Id, Guid UserId, byte[] SecretCipher, bool Active, long? LastStep, DateTimeOffset? LockedUntil);

/// <summary>Seals a secret for storage. The context binds the ciphertext to its owner, so a stolen row cannot be moved to another user.</summary>
public interface ISecretProtector
{
    byte[] Protect(byte[] plain, byte[] context);

    byte[] Unprotect(byte[] sealedValue, byte[] context);
}

/// <summary>Persistence port, scoped to one organization (row-level security in the implementation). The step and failure updates are atomic so concurrent attempts cannot replay a code.</summary>
public interface ITotpStore
{
    Task<TotpFactor?> FindAsync(Guid organizationId, Guid userId, CancellationToken cancellationToken);

    /// <summary>Creates or replaces the pending factor; false when an active one exists.</summary>
    Task<bool> UpsertPendingAsync(Guid organizationId, Guid userId, byte[] secretCipher, CancellationToken cancellationToken);

    /// <summary>Records <paramref name="step"/> as used (and activates when asked) only if it is newer than the last accepted step. False means replay. Clears the failure count.</summary>
    Task<bool> AcceptStepAsync(Guid organizationId, Guid factorId, long step, bool activate, CancellationToken cancellationToken);

    /// <summary>Counts one more consecutive failure and returns the new count (atomic).</summary>
    Task<int> RecordFailureAsync(Guid organizationId, Guid factorId, CancellationToken cancellationToken);

    /// <summary>Audits a code refused without being counted, because the authenticator is locked.</summary>
    Task RecordRejectedAsync(Guid organizationId, Guid userId, CancellationToken cancellationToken);

    /// <summary>Locks until <paramref name="until"/>, never shortening a longer lock that a concurrent attempt set.</summary>
    Task LockAsync(Guid organizationId, Guid factorId, DateTimeOffset until, CancellationToken cancellationToken);

    /// <summary>
    /// Deletes the factor, its recovery codes and any open login challenge of the user, in one transaction. <paramref name="ownRemoval"/>: the user removes their own authenticator, which is audited
    /// (<c>user.mfa.remove</c>, by the user, in that transaction); an administrator's reset is audited by the command that calls this and passes false.
    /// </summary>
    Task RemoveFactorAsync(Guid organizationId, Guid userId, bool ownRemoval, CancellationToken cancellationToken);

    Task AddChallengeAsync(Guid organizationId, Guid userId, byte[] tokenHash, DateTimeOffset expiresAt, CancellationToken cancellationToken);

    /// <summary>The user a live (unused, unexpired) challenge belongs to.</summary>
    Task<Guid?> FindChallengeAsync(Guid organizationId, byte[] tokenHash, DateTimeOffset now, CancellationToken cancellationToken);

    /// <summary>Marks the challenge used; true for exactly one caller.</summary>
    Task<bool> ConsumeChallengeAsync(Guid organizationId, byte[] tokenHash, DateTimeOffset now, CancellationToken cancellationToken);

    /// <summary>A success of another method (recovery code) also clears the counter.</summary>
    Task ResetFailuresAsync(Guid organizationId, Guid factorId, CancellationToken cancellationToken);

    /// <summary>Replaces the whole set of recovery code hashes in one transaction (old codes, used or not, stop working).</summary>
    Task ReplaceRecoveryCodesAsync(Guid organizationId, Guid userId, IReadOnlyList<byte[]> hashes, CancellationToken cancellationToken);

    /// <summary>
    /// Marks the code used if it exists and is unused. Atomic: of two concurrent presentations only one gets true. In the same transaction it writes the audit record and the
    /// <c>mfa.recovery_code_used</c> event, so a code is never used without a record (FR-MFA-003).
    /// </summary>
    Task<bool> ConsumeRecoveryCodeAsync(Guid organizationId, Guid userId, byte[] hash, CancellationToken cancellationToken);

    Task<int> CountRecoveryCodesAsync(Guid organizationId, Guid userId, CancellationToken cancellationToken);
}

/// <summary>Where security events of this module go (module 015 will take them; interim: structured log). Ids only, never codes or secrets.</summary>
public interface IMfaSecurityEvents
{
    void TotpLocked(Guid organizationId, Guid userId, DateTimeOffset lockedUntil);

    /// <summary>Operational signal that a recovery code was used. The audit record and the user notice come from <see cref="ITotpStore.ConsumeRecoveryCodeAsync"/>.</summary>
    void RecoveryCodeUsed(Guid organizationId, Guid userId, int remaining);

    void RecoveryCodesRegenerated(Guid organizationId, Guid userId);

    /// <summary>The user removed their authenticator: audited and, once module 003 exists, notified (FR-MFA-004).</summary>
    void TotpRemoved(Guid organizationId, Guid userId);
}

public sealed class MfaService(ITotpStore store, ISecretProtector protector, TimeProvider time, MfaPolicy policy, IMfaSecurityEvents events) : IMfaService
{
    public async Task<TotpEnrollment?> BeginTotpEnrollmentAsync(Guid organizationId, Guid userId, string issuer, string accountName, CancellationToken cancellationToken)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(issuer);
        ArgumentException.ThrowIfNullOrWhiteSpace(accountName);
        var secret = RandomNumberGenerator.GetBytes(20); // 160 bits, the size RFC 4226 recommends
        if (!await store.UpsertPendingAsync(organizationId, userId, protector.Protect(secret, Context(organizationId, userId)), cancellationToken))
        {
            return null;
        }

        var encoded = Base32.Encode(secret);
        var label = Uri.EscapeDataString(issuer) + ":" + Uri.EscapeDataString(accountName);
        return new TotpEnrollment(encoded, $"otpauth://totp/{label}?secret={encoded}&issuer={Uri.EscapeDataString(issuer)}&algorithm=SHA1&digits={Totp.Digits}&period={Totp.PeriodSeconds}");
    }

    public Task<MfaOutcome> ConfirmTotpEnrollmentAsync(Guid organizationId, Guid userId, string? code, CancellationToken cancellationToken) =>
        CheckAsync(organizationId, userId, code, confirming: true, cancellationToken);

    public Task<MfaOutcome> VerifyTotpAsync(Guid organizationId, Guid userId, string? code, CancellationToken cancellationToken) =>
        CheckAsync(organizationId, userId, code, confirming: false, cancellationToken);

    public async Task<bool> HasActiveTotpAsync(Guid organizationId, Guid userId, CancellationToken cancellationToken) =>
        await store.FindAsync(organizationId, userId, cancellationToken) is { Active: true };

    public async Task<string> CreateLoginChallengeAsync(Guid organizationId, Guid userId, CancellationToken cancellationToken)
    {
        var token = Convert.ToBase64String(RandomNumberGenerator.GetBytes(32)).TrimEnd('=').Replace('+', '-').Replace('/', '_');
        await store.AddChallengeAsync(organizationId, userId, SHA256.HashData(System.Text.Encoding.ASCII.GetBytes(token)), time.GetUtcNow() + policy.ChallengeLifetime, cancellationToken);
        return token;
    }

    public async Task<Guid?> ResolveEnrollmentChallengeAsync(Guid organizationId, string? challengeToken, CancellationToken cancellationToken)
    {
        if (string.IsNullOrEmpty(challengeToken) || challengeToken.Length > 128
            || await store.FindChallengeAsync(organizationId, SHA256.HashData(System.Text.Encoding.ASCII.GetBytes(challengeToken)), time.GetUtcNow(), cancellationToken) is not { } userId)
        {
            return null;
        }

        return await HasActiveTotpAsync(organizationId, userId, cancellationToken) ? null : userId;
    }

    public async Task<bool> CompleteEnrollmentChallengeAsync(Guid organizationId, string? challengeToken, CancellationToken cancellationToken) =>
        !string.IsNullOrEmpty(challengeToken) && challengeToken.Length <= 128
        && await store.ConsumeChallengeAsync(organizationId, SHA256.HashData(System.Text.Encoding.ASCII.GetBytes(challengeToken)), time.GetUtcNow(), cancellationToken);

    public async Task<Guid?> ResolveLoginChallengeAsync(Guid organizationId, string? challengeToken, CancellationToken cancellationToken) =>
        string.IsNullOrEmpty(challengeToken) || challengeToken.Length > 128
            ? null
            : await store.FindChallengeAsync(organizationId, SHA256.HashData(System.Text.Encoding.ASCII.GetBytes(challengeToken)), time.GetUtcNow(), cancellationToken);

    public Task<bool> ConsumeLoginChallengeAsync(Guid organizationId, string? challengeToken, CancellationToken cancellationToken) =>
        CompleteEnrollmentChallengeAsync(organizationId, challengeToken, cancellationToken);

    public async Task<LoginChallengeResult> VerifyLoginChallengeAsync(Guid organizationId, string? challengeToken, string? code, CancellationToken cancellationToken)
    {
        var invalid = new LoginChallengeResult(MfaOutcome.ChallengeInvalid, null, []);
        if (string.IsNullOrEmpty(challengeToken) || challengeToken.Length > 128)
        {
            return invalid;
        }

        var hash = SHA256.HashData(System.Text.Encoding.ASCII.GetBytes(challengeToken));
        if (await store.FindChallengeAsync(organizationId, hash, time.GetUtcNow(), cancellationToken) is not { } userId)
        {
            return invalid;
        }

        var totp = Totp.LooksLikeCode(code);
        var outcome = totp ? await VerifyTotpAsync(organizationId, userId, code, cancellationToken) : await VerifyRecoveryCodeAsync(organizationId, userId, code, cancellationToken);
        if (outcome != MfaOutcome.Success)
        {
            return new LoginChallengeResult(outcome, null, []);
        }

        // One challenge, one sign-in: of two concurrent correct submissions only one gets the session.
        return await store.ConsumeChallengeAsync(organizationId, hash, time.GetUtcNow(), cancellationToken)
            ? new LoginChallengeResult(MfaOutcome.Success, userId, totp ? ["otp", "mfa"] : ["mfa"])
            : invalid;
    }

    public async Task<MfaOutcome> RemoveTotpAsync(Guid organizationId, Guid userId, string? code, CancellationToken cancellationToken)
    {
        if (await store.FindAsync(organizationId, userId, cancellationToken) is not { Active: true })
        {
            return MfaOutcome.NotEnrolled;
        }

        var outcome = Totp.LooksLikeCode(code)
            ? await VerifyTotpAsync(organizationId, userId, code, cancellationToken)
            : await VerifyRecoveryCodeAsync(organizationId, userId, code, cancellationToken);
        if (outcome != MfaOutcome.Success)
        {
            return outcome;
        }

        await store.RemoveFactorAsync(organizationId, userId, ownRemoval: true, cancellationToken);
        events.TotpRemoved(organizationId, userId);
        return MfaOutcome.Success;
    }

    public const int RecoveryCodeCount = 10;

    public async Task<IReadOnlyList<string>?> RegenerateRecoveryCodesAsync(Guid organizationId, Guid userId, CancellationToken cancellationToken)
    {
        if (await store.FindAsync(organizationId, userId, cancellationToken) is not { Active: true })
        {
            return null;
        }

        var codes = Enumerable.Range(0, RecoveryCodeCount).Select(_ => RecoveryCodes.Generate()).ToList();
        await store.ReplaceRecoveryCodesAsync(organizationId, userId, [.. codes.Select(RecoveryCodes.Hash)], cancellationToken);
        events.RecoveryCodesRegenerated(organizationId, userId);
        return codes;
    }

    public async Task<MfaOutcome> VerifyRecoveryCodeAsync(Guid organizationId, Guid userId, string? code, CancellationToken cancellationToken)
    {
        if (await store.FindAsync(organizationId, userId, cancellationToken) is not { Active: true } factor)
        {
            return MfaOutcome.NotEnrolled;
        }

        var now = time.GetUtcNow();
        if (factor.LockedUntil > now)
        {
            await store.RecordRejectedAsync(organizationId, userId, cancellationToken);
            return MfaOutcome.Locked;
        }

        if (RecoveryCodes.Normalize(code) is { } normalized && await store.ConsumeRecoveryCodeAsync(organizationId, userId, RecoveryCodes.Hash(normalized), cancellationToken))
        {
            await store.ResetFailuresAsync(organizationId, factor.Id, cancellationToken);
            events.RecoveryCodeUsed(organizationId, userId, await store.CountRecoveryCodesAsync(organizationId, userId, cancellationToken));
            return MfaOutcome.Success;
        }

        return await FailAsync(organizationId, userId, factor.Id, now, MfaOutcome.Invalid, cancellationToken);
    }

    public Task<int> RemainingRecoveryCodesAsync(Guid organizationId, Guid userId, CancellationToken cancellationToken) =>
        store.CountRecoveryCodesAsync(organizationId, userId, cancellationToken);

    private async Task<MfaOutcome> CheckAsync(Guid organizationId, Guid userId, string? code, bool confirming, CancellationToken cancellationToken)
    {
        var factor = await store.FindAsync(organizationId, userId, cancellationToken);
        if (factor is null || factor.Active == confirming)
        {
            return MfaOutcome.NotEnrolled;
        }

        var now = time.GetUtcNow();
        if (factor.LockedUntil > now)
        {
            await store.RecordRejectedAsync(organizationId, userId, cancellationToken);
            return MfaOutcome.Locked;
        }

        long? step = null;
        if (Totp.LooksLikeCode(code))
        {
            var secret = protector.Unprotect(factor.SecretCipher, Context(organizationId, userId));
            try
            {
                step = Totp.MatchingStep(secret, code!, now);
            }
            finally
            {
                CryptographicOperations.ZeroMemory(secret);
            }
        }

        if (step is { } matched && matched > (factor.LastStep ?? long.MinValue) && await store.AcceptStepAsync(organizationId, factor.Id, matched, activate: confirming, cancellationToken))
        {
            return MfaOutcome.Success;
        }

        return await FailAsync(organizationId, userId, factor.Id, now, step is not null ? MfaOutcome.Replay : MfaOutcome.Invalid, cancellationToken);
    }

    /// <summary>Counts the failure; at the threshold the factor is locked and the security event of AS-MFA-03 is raised (ids only, never the code).</summary>
    private async Task<MfaOutcome> FailAsync(Guid organizationId, Guid userId, Guid factorId, DateTimeOffset now, MfaOutcome outcome, CancellationToken cancellationToken)
    {
        var failures = await store.RecordFailureAsync(organizationId, factorId, cancellationToken);
        if (policy.LockedUntil(failures, now) is not { } until)
        {
            return outcome;
        }

        await store.LockAsync(organizationId, factorId, until, cancellationToken);
        events.TotpLocked(organizationId, userId, until);
        return MfaOutcome.Locked;
    }

    private static byte[] Context(Guid organizationId, Guid userId)
    {
        var bytes = new byte[32];
        organizationId.TryWriteBytes(bytes.AsSpan(0, 16));
        userId.TryWriteBytes(bytes.AsSpan(16, 16));
        return bytes;
    }
}

/// <summary>80-bit recovery codes: 16 Base32 characters, shown as four groups. Stored as SHA-256 of the normalised code; with 80 random bits a plain hash cannot be brute-forced.</summary>
public static class RecoveryCodes
{
    public const int Length = 16;

    public static string Generate()
    {
        var text = Base32.Encode(RandomNumberGenerator.GetBytes(10));
        return $"{text[..4]}-{text[4..8]}-{text[8..12]}-{text[12..16]}";
    }

    /// <summary>Upper-case without dashes or spaces; null when it cannot be a code (wrong length or characters).</summary>
    public static string? Normalize(string? code)
    {
        if (string.IsNullOrEmpty(code) || code.Length > 32)
        {
            return null;
        }

        var text = new string(code.Where(c => c is not ('-' or ' ')).Select(char.ToUpperInvariant).ToArray());
        return text.Length == Length && text.All(c => c is >= 'A' and <= 'Z' or >= '2' and <= '7') ? text : null;
    }

    public static byte[] Hash(string code) => SHA256.HashData(System.Text.Encoding.ASCII.GetBytes(Normalize(code) ?? code));
}
