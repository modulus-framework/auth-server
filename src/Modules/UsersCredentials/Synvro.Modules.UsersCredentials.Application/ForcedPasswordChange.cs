using Synvro.BuildingBlocks.Application;
using Synvro.BuildingBlocks.Domain;
using Synvro.Modules.OrganizationTenancy.Contracts;
using Synvro.Modules.UsersCredentials.Contracts;
using Synvro.Modules.UsersCredentials.Domain;

namespace Synvro.Modules.UsersCredentials.Application;

/// <summary>An open change step. <c>Identifier</c> is what the new password may not contain.</summary>
public sealed record OpenForcedChange(Guid UserId, IReadOnlyList<string> Amr, string PasswordHash, string Identifier);

/// <summary>Persistence of the change a sign-in is held back for (FR-USR-003). Each call is its own transaction in one organization.</summary>
public interface IForcedPasswordChangeStore
{
    /// <summary>
    /// When the user's password is marked, or was set before <paramref name="setBefore"/> (expiry), stores a step in place of any the user had, bound to the password and the account as
    /// they are now, and answers true.
    /// </summary>
    Task<bool> OpenIfRequiredAsync(Guid organizationId, Guid userId, byte[] tokenHash, IReadOnlyList<string> amr, DateTimeOffset? setBefore, DateTimeOffset now, DateTimeOffset expiresAt, CancellationToken cancellationToken);

    /// <summary>The step, while it has not expired, the user is Active, and neither the password nor the account's status has changed since it began.</summary>
    Task<OpenForcedChange?> FindAsync(Guid organizationId, byte[] tokenHash, DateTimeOffset now, CancellationToken cancellationToken);

    /// <summary>
    /// In one transaction, only while <see cref="FindAsync"/> would still answer: ends the step, replaces the password and removes its mark, keeps the replaced hash, ends reset links,
    /// forgets known browsers, writes the audit record and publishes <c>user.password_changed</c>. False otherwise.
    /// </summary>
    Task<bool> CompleteAsync(Guid organizationId, byte[] tokenHash, string newPasswordHash, string algorithm, int historyCount, DateTimeOffset now, string correlationId, CancellationToken cancellationToken);
}

/// <summary>FR-USR-003, forced change and expiry (owner decisions 2026-12-01). It ends no session: after an administrator's request they have ended already.</summary>
public sealed class ForcedPasswordChangeService(
    IForcedPasswordChangeStore store,
    IPasswordResetStore history,
    IPasswordHasher hasher,
    IOrganizationPasswordPolicy passwords,
    NewPasswordPolicy newPasswords,
    TimeProvider time,
    ICorrelationContext correlation) : IForcedPasswordChange
{
    private static readonly Error Over = Error.Validation(ForcedPasswordChangeErrors.Over, "This step can no longer be used. Sign in again.");

    public async Task<string?> BeginAsync(Guid organizationId, Guid userId, IReadOnlyList<string> amr, CancellationToken cancellationToken)
    {
        var value = KnownBrowserCookie.NewValue(); // 32 random bytes
        var now = time.GetUtcNow();
        // An expiry that cannot be read throws: the sign-in is refused rather than let past the rule (AS-USR-44).
        var expiry = await passwords.ExpiryDaysAsync(organizationId, cancellationToken);
        DateTimeOffset? setBefore = expiry is { } days ? now.AddDays(-days) : null;
        return await store.OpenIfRequiredAsync(organizationId, userId, KnownBrowserCookie.Hash(value), amr, setBefore, now, now + IForcedPasswordChange.Lifetime, cancellationToken) ? value : null;
    }

    public async Task<bool> IsOpenAsync(Guid organizationId, string? challenge, CancellationToken cancellationToken) =>
        await FindAsync(organizationId, challenge, cancellationToken) is not null;

    public async Task<Result<ForcedPasswordChanged>> CompleteAsync(Guid organizationId, string? challenge, string? newPassword, CancellationToken cancellationToken)
    {
        if (await FindAsync(organizationId, challenge, cancellationToken) is not { } step)
        {
            return Result.Failure<ForcedPasswordChanged>(Over);
        }

        var rules = await passwords.RulesAsync(organizationId, cancellationToken);
        var policy = await newPasswords.CheckAsync(newPassword, step.Identifier, rules, cancellationToken);
        if (policy.IsFailure)
        {
            return Result.Failure<ForcedPasswordChanged>(policy.Error);
        }

        // The history includes the current password, so the one that must be replaced cannot be chosen again.
        foreach (var earlier in await history.RecentPasswordHashesAsync(organizationId, step.UserId, rules.HistoryCount, cancellationToken))
        {
            if (await hasher.VerifyAsync(earlier, newPassword!, cancellationToken))
            {
                return Result.Failure<ForcedPasswordChanged>(Error.Validation("user.password_reused", $"You have used this password recently. Choose one that is not among your last {rules.HistoryCount} passwords."));
            }
        }

        var hash = await hasher.HashAsync(newPassword!, cancellationToken);
        return await store.CompleteAsync(organizationId, KnownBrowserCookie.Hash(challenge!), hash, hasher.Algorithm, rules.HistoryCount, time.GetUtcNow(), correlation.Id, cancellationToken)
            ? Result.Success(new ForcedPasswordChanged(step.UserId, step.Amr))
            : Result.Failure<ForcedPasswordChanged>(Over);
    }

    private async Task<OpenForcedChange?> FindAsync(Guid organizationId, string? challenge, CancellationToken cancellationToken) =>
        string.IsNullOrEmpty(challenge) || challenge.Length > 64
            ? null
            : await store.FindAsync(organizationId, KnownBrowserCookie.Hash(challenge), time.GetUtcNow(), cancellationToken);
}
