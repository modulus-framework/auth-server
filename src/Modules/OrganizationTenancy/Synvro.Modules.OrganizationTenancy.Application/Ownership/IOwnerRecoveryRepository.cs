using Synvro.BuildingBlocks.Organizations;
using Synvro.Modules.OrganizationTenancy.Domain;

namespace Synvro.Modules.OrganizationTenancy.Application.Ownership;

/// <summary>A recovery as stored. <c>RowVersion</c> is the version that was read.</summary>
public sealed record StoredOwnerRecovery(Guid Id, OrganizationId Organization, OwnerRecovery Recovery, int RowVersion);

/// <summary>
/// Storage of owner recoveries (FR-RLM-009). Platform administrators and the organization's owners both reach it through <c>PlatformScope</c>, which sees every organization,
/// so every method takes the organization and returns or changes nothing of another one.
/// </summary>
public interface IOwnerRecoveryRepository
{
    /// <summary>Stores a new recovery; false, and nothing stored, when the organization already has an open one (AS-RLM-22).</summary>
    Task<bool> AddAsync(Guid id, OrganizationId organization, OwnerRecovery recovery, CancellationToken cancellationToken);

    /// <summary>The recovery, locked until the transaction ends, so that approvals and cancellation cannot overtake each other.</summary>
    Task<StoredOwnerRecovery?> LockAsync(OrganizationId organization, Guid id, CancellationToken cancellationToken);

    /// <summary>Every recovery of the organization, newest first. Locks nothing.</summary>
    Task<IReadOnlyList<StoredOwnerRecovery>> ListAsync(OrganizationId organization, CancellationToken cancellationToken);

    /// <summary>Writes the progress of a recovery read before; false when it was changed since. <paramref name="now"/> becomes the closing time when it is final.</summary>
    Task<bool> UpdateAsync(StoredOwnerRecovery stored, DateTimeOffset now, CancellationToken cancellationToken);
}
