using System.Data.Common;

namespace Synvro.Modules.OrganizationTenancy.Contracts;

/// <summary>An owner invitation that is waiting to be accepted. <c>RequestId</c> identifies the current one: resending or replacing the address gives a new id, and links issued for an earlier id no longer work.</summary>
public sealed record OpenOwnerInvitation(Guid RequestId, string Email, Uri Issuer);

/// <summary>
/// The owner invitation of an organization (FR-RLM-001, AS-RLM-15/16), for the module that creates the invited user and redeems the link (004). The record is the single point that decides
/// who becomes the first owner: accepting, resending and replacing all change the same row, so only one of them can win.
/// </summary>
public interface IOrganizationOwnerInvitations
{
    /// <summary>The invitation to send now: only for an <c>Active</c> organization whose owner has not accepted. Null otherwise.</summary>
    Task<OpenOwnerInvitation?> FindOpenAsync(Guid organizationId, CancellationToken cancellationToken);

    /// <summary>
    /// Records the acceptance inside the caller's transaction, which runs as the application role with <c>app.organization_id</c> set. False when the request id is no longer the current one or an
    /// owner already accepted: the caller must then roll back. The stored address is erased on acceptance.
    /// </summary>
    Task<bool> TryAcceptAsync(DbTransaction transaction, Guid organizationId, Guid requestId, Guid userId, DateTimeOffset now, CancellationToken cancellationToken);
}
