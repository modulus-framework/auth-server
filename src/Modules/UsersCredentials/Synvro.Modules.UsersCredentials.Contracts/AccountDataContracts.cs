using Synvro.BuildingBlocks.Domain;

namespace Synvro.Modules.UsersCredentials.Contracts;

/// <summary>A deletion that was asked for and not cancelled.</summary>
public sealed record PendingDeletion(DateTimeOffset RequestedAt, DateTimeOffset ScheduledFor);

/// <summary>Payload of <c>user.deletion_requested</c>.</summary>
public sealed record UserDeletionRequested(Guid UserId, DateTimeOffset ScheduledFor);

/// <summary>Payload of <c>user.deleted</c>.</summary>
public sealed record UserDeleted(Guid UserId);

/// <summary>A person's request to delete their own account (FR-USR-009). The caller is the authenticated user; nothing of the request names another.</summary>
public interface IAccountDeletionPort
{
    /// <summary><paramref name="secondStep"/> checks and consumes the second-step code; it is asked only after the password was accepted.</summary>
    Task<Result<PendingDeletion>> RequestAsync(Guid organizationId, Guid userId, Guid keepSessionId, bool confirm, string? currentPassword, Func<CancellationToken, Task<Result>> secondStep, CancellationToken cancellationToken);

    Task<PendingDeletion?> FindAsync(Guid organizationId, Guid userId, CancellationToken cancellationToken);

    Task CancelAsync(Guid organizationId, Guid userId, CancellationToken cancellationToken);
}

/// <summary>A person's export of their own data (FR-USR-009). Nothing is stored but the fact that it was asked for.</summary>
public interface IDataExportPort
{
    Task<Result<Guid>> RequestAsync(Guid organizationId, Guid userId, CancellationToken cancellationToken);

    /// <summary>The document, built now; 404 <c>user.export_not_found</c> for another person's, an unknown or an expired one.</summary>
    Task<Result<string>> BuildAsync(Guid organizationId, Guid userId, Guid exportId, CancellationToken cancellationToken);
}
