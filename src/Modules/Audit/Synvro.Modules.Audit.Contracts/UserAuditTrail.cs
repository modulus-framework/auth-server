namespace Synvro.Modules.Audit.Contracts;

/// <summary>
/// The audit records of one user as their target, whose action starts with a prefix (such as <c>user.mfa.</c>), newest first: what another module's history endpoint is made of (FR-MFA-007). The
/// organization comes from the request's context. The caller checks its own permission first; this reads with the caller's rights and nothing else.
/// </summary>
public interface IUserAuditTrail
{
    /// <returns>The page, or <c>null</c> when <paramref name="cursor"/> is not one this trail gave out.</returns>
    Task<AuditEventPage?> ListAsync(Guid userId, string actionPrefix, int limit, string? cursor, CancellationToken cancellationToken);
}
