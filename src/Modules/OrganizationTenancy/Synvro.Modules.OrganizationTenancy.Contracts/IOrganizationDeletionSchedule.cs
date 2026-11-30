namespace Synvro.Modules.OrganizationTenancy.Contracts;

/// <summary>An organization waiting for its erasure. Nothing is erased before <c>EraseNotBefore</c>, the end of its grace period.</summary>
public sealed record ScheduledOrganizationDeletion(string Name, DateTimeOffset EraseNotBefore);

/// <summary>For the module that tells the owners (004, FR-RLM-012). Read-only.</summary>
public interface IOrganizationDeletionSchedule
{
    /// <summary>The organization while it is <c>PendingDeletion</c> and its erasure has not started. Null otherwise.</summary>
    Task<ScheduledOrganizationDeletion?> FindAsync(Guid organizationId, CancellationToken cancellationToken);
}
