using Synvro.BuildingBlocks.Organizations;
using Synvro.Modules.OrganizationTenancy.Application.Settings;
using Synvro.Modules.OrganizationTenancy.Application.Ownership;
using Synvro.Modules.OrganizationTenancy.Contracts;
using Synvro.Modules.OrganizationTenancy.Domain;

namespace Synvro.Modules.OrganizationTenancy.Application;

/// <summary>An organization that is past its grace period or being erased (FR-RLM-010). <c>Held</c>: it may not start now, under a legal hold or released from one in the last 7 days (FR-RLM-013).</summary>
public sealed record ErasureCandidate(Guid Id, DateTimeOffset? StartedAt, bool Held);

/// <summary>Persistence port of module 001. The implementation enters PlatformScope itself, because the tenant-root tables are platform-scope (ADR-002).</summary>
public interface IOrganizationRepository
{
    /// <summary>Slugs that cannot be used: the reserved list (FR-RLM-008) plus tombstoned slugs still inside their reservation period.</summary>
    Task<IReadOnlySet<string>> ReservedSlugsAsync(CancellationToken cancellationToken);

    Task<bool> SlugExistsAsync(string slug, CancellationToken cancellationToken);

    Task<bool> HostnameExistsAsync(string hostname, CancellationToken cancellationToken);

    /// <summary>Inserts the organization, its primary domain and the pending provisioning steps.</summary>
    Task AddAsync(Organization organization, CancellationToken cancellationToken);

    Task<Organization?> FindAsync(OrganizationId id, CancellationToken cancellationToken);

    /// <summary>
    /// Like <see cref="FindAsync"/>, and holds the row until the transaction ends. Every decision that depends on the status, the legal hold or the start of erasure reads this way,
    /// so that a restore, a hold and the start of erasure cannot overtake each other (FR-RLM-010, FR-RLM-011).
    /// </summary>
    Task<Organization?> LockAsync(OrganizationId id, CancellationToken cancellationToken);

    /// <summary>Persists the legal hold and the start of erasure.</summary>
    Task UpdateLegalHoldAsync(Organization organization, CancellationToken cancellationToken);

    /// <summary>Persists the status, reason and deletion schedule after a lifecycle transition.</summary>
    Task UpdateStatusAsync(Organization organization, CancellationToken cancellationToken);

    /// <summary>
    /// Organizations in <c>PendingDeletion</c> whose grace period has elapsed, held ones included, and every one whose erasure has started, oldest due first. The Platform Organization
    /// is never among them (FR-RLM-010).
    /// </summary>
    Task<IReadOnlyList<ErasureCandidate>> ErasureCandidatesAsync(DateTimeOffset now, CancellationToken cancellationToken);

    /// <summary>How many organizations had a legal hold released in the last 7 days, by the database's clock (FR-RLM-013).</summary>
    Task<int> RecentHoldReleasesAsync(CancellationToken cancellationToken);

    /// <summary>Hard delete: removes the organization row, its domains and provisioning runs and writes the tombstone (id, slug, hostnames; slug reserved until the given time).</summary>
    Task DeleteWithTombstoneAsync(Organization organization, DateTimeOffset slugReservedUntil, CancellationToken cancellationToken);

    Task<IReadOnlyList<ProvisioningStep>> GetProvisioningStepsAsync(OrganizationId id, CancellationToken cancellationToken);

    /// <summary>Sets the state of one provisioning step. <c>Failed</c> increments the attempt counter and stores a short, secret-free error.</summary>
    Task SetProvisioningStepAsync(OrganizationId id, string step, ProvisioningStepState state, string? error, DateTimeOffset now, CancellationToken cancellationToken);

    /// <summary>Compensation of a failed provisioning: removes the organization, its domains and its provisioning runs. No tombstone (it never became Active).</summary>
    Task DiscardAsync(Organization organization, CancellationToken cancellationToken);

    Task<StoredSettings?> GetSettingsAsync(OrganizationId id, CancellationToken cancellationToken);

    /// <summary>Writes the settings if the row version still equals <paramref name="expectedRowVersion"/>; returns false when it does not (optimistic concurrency).</summary>
    Task<bool> UpdateSettingsAsync(OrganizationId id, string json, int expectedRowVersion, DateTimeOffset now, CancellationToken cancellationToken);

    Task<IReadOnlyList<ReservedSlugDto>> ListReservedSlugsAsync(CancellationToken cancellationToken);

    /// <summary>Holds other replacements of the reserved list until the current unit of work ends.</summary>
    Task LockReservedSlugsAsync(CancellationToken cancellationToken);

    /// <summary>Makes the reserved list equal to the given one (adds, updates, removes) inside the current unit of work.</summary>
    Task ReplaceReservedSlugsAsync(IReadOnlyList<ReservedSlugDto> slugs, CancellationToken cancellationToken);

    /// <summary>Keyset page of organizations ordered by id (UUIDv7, so by creation time). Platform callers only.</summary>
    Task<IReadOnlyList<Organization>> ListAsync(int limit, Guid? afterId, CancellationToken cancellationToken);

    /// <summary>Renames if the row version still equals the expected one; false when stale.</summary>
    Task<bool> UpdateNameAsync(OrganizationId id, string name, int expectedRowVersion, DateTimeOffset now, CancellationToken cancellationToken);

    /// <summary>Records the address of the future owner (FR-RLM-001), in the transaction that creates the organization.</summary>
    Task AddOwnerInvitationAsync(OrganizationId id, string email, Guid requestId, DateTimeOffset now, CancellationToken cancellationToken);

    /// <summary>The owner invitation, locked until the transaction ends, so that resend, replace and acceptance cannot overtake each other. Null when the organization has none.</summary>
    Task<OwnerInvitationState?> LockOwnerInvitationAsync(OrganizationId id, CancellationToken cancellationToken);

    /// <summary>Gives the not-yet-accepted invitation a new request id (and, when given, a new address). Earlier links stop working when this commits.</summary>
    Task RenewOwnerInvitationAsync(OrganizationId id, string? newEmail, Guid requestId, DateTimeOffset now, CancellationToken cancellationToken);
}
