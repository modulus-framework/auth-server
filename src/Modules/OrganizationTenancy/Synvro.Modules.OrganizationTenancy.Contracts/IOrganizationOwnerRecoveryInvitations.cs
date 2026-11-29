using System.Data.Common;

namespace Synvro.Modules.OrganizationTenancy.Contracts;

/// <summary>A recovery whose invitation may be sent or accepted now. <c>Email</c> is the claimant's address, fixed at the request.</summary>
public sealed record InvitedOwnerRecovery(Guid RecoveryId, string Email, Uri Issuer, DateTimeOffset ExpiresAt);

/// <summary>
/// The invitation of an owner recovery (FR-RLM-009), for the module that mails and redeems the link (004). The recovery decides whether a link still works: cancellation, expiry
/// and acceptance all change the same row, so only one of them can win.
/// </summary>
public interface IOrganizationOwnerRecoveryInvitations
{
    /// <summary>The recovery, while it is <c>Invited</c>, within its time, and its organization is <c>Active</c>. Null otherwise.</summary>
    Task<InvitedOwnerRecovery?> FindInvitedAsync(Guid organizationId, Guid recoveryId, DateTimeOffset now, CancellationToken cancellationToken);

    /// <summary>
    /// Records the acceptance inside the caller's transaction, which runs as the application role with <c>app.organization_id</c> set: the recovery becomes <c>Accepted</c> and
    /// one record is written in the organization's trail and one in the platform's. False when the recovery can no longer be accepted: the caller must then roll back.
    /// </summary>
    Task<bool> TryAcceptAsync(DbTransaction transaction, Guid organizationId, Guid recoveryId, Guid userId, string correlationId, DateTimeOffset now, CancellationToken cancellationToken);
}
