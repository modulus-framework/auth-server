using Synvro.BuildingBlocks.Organizations;
using Synvro.Modules.OrganizationTenancy.Domain;

namespace Synvro.Modules.OrganizationTenancy.Application.Ownership;

/// <summary>A recovery as stored. <c>RowVersion</c> is the version that was read; <c>RequestedOwners</c> are the owners at the time of the request.</summary>
public sealed record StoredOwnerRecovery(Guid Id, OrganizationId Organization, OwnerRecovery Recovery, int RowVersion, IReadOnlyList<Guid> RequestedOwners);

/// <summary>What the system has to do with an open recovery.</summary>
public enum OwnerRecoveryDueStep
{
    /// <summary>It ran out of time.</summary>
    Expire,

    /// <summary>Its organization is not <c>Active</c>.</summary>
    CloseInactive,

    /// <summary>The waiting period has passed.</summary>
    Invite,
}

public sealed record DueOwnerRecovery(OrganizationId Organization, Guid Id, OwnerRecoveryDueStep Step);

/// <summary>
/// Storage of owner recoveries (FR-RLM-009). Platform administrators and the organization's owners both reach it through <c>PlatformScope</c>, which sees every organization,
/// so every method takes the organization and returns or changes nothing of another one; only the
/// system's <c>DueAsync</c> looks across them, and gives ids only.
/// </summary>
public interface IOwnerRecoveryRepository
{
    /// <summary>Stores a new recovery; false, and nothing stored, when the organization already has an open one (AS-RLM-22).</summary>
    Task<bool> AddAsync(Guid id, OrganizationId organization, OwnerRecovery recovery, IReadOnlyList<Guid> requestedOwners, CancellationToken cancellationToken);

    /// <summary>The recovery, locked until the transaction ends, so that approvals and cancellation cannot overtake each other.</summary>
    Task<StoredOwnerRecovery?> LockAsync(OrganizationId organization, Guid id, CancellationToken cancellationToken);

    /// <summary>Every recovery of the organization, newest first. Locks nothing.</summary>
    Task<IReadOnlyList<StoredOwnerRecovery>> ListAsync(OrganizationId organization, CancellationToken cancellationToken);

    /// <summary>What the Worker's job has to do at <paramref name="now"/>, in every organization. Locks nothing.</summary>
    Task<IReadOnlyList<DueOwnerRecovery>> DueAsync(DateTimeOffset now, CancellationToken cancellationToken);

    /// <summary>Writes the progress of a recovery read before; false when it was changed since. <paramref name="now"/> becomes the closing time when it is final.</summary>
    Task<bool> UpdateAsync(StoredOwnerRecovery stored, DateTimeOffset now, CancellationToken cancellationToken);
}
