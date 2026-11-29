using Synvro.Modules.PlatformBootstrap.Domain;

namespace Synvro.Modules.PlatformBootstrap.Application;

/// <summary>Persistence port of module 002. All tables are platform-scope (ADR-002): the implementation enters PlatformScope itself.</summary>
public interface IPlatformRepository
{
    /// <summary>Reads the singleton setup state and locks it (<c>FOR UPDATE</c>) so exactly one setup request can complete.</summary>
    Task<SetupState> LockSetupStateAsync(CancellationToken cancellationToken);

    Task SaveSetupStateAsync(SetupState state, Guid? platformOrganizationId, CancellationToken cancellationToken);

    Task<Guid?> PlatformOrganizationIdAsync(CancellationToken cancellationToken);

    Task AddAdminAsync(PlatformAdmin admin, CancellationToken cancellationToken);

    Task<PlatformAdmin?> FindAdminAsync(Guid id, CancellationToken cancellationToken);

    /// <summary>
    /// Names the one invitation link that works from now on, for an <c>Invited</c> administrator. <paramref name="email"/> is stored when given; without it the stored address is
    /// kept. False, and nothing changed, when the administrator is not <c>Invited</c> or would have no address.
    /// </summary>
    Task<bool> SetInvitationAsync(Guid adminId, string? email, Guid requestId, CancellationToken cancellationToken);

    Task<IReadOnlyList<PlatformAdmin>> ListAdminsAsync(int limit, Guid? afterId, CancellationToken cancellationToken);

    /// <summary>Number of active owners, with the owner rows locked until the end of the transaction (concurrent demotions serialise).</summary>
    Task<IReadOnlyList<Guid>> ActiveOwnerUserRefsLockedAsync(CancellationToken cancellationToken);

    Task<bool> UpdateAdminAsync(PlatformAdmin admin, int expectedRowVersion, CancellationToken cancellationToken);
}

/// <summary>Read-only lookups that run <b>before</b> a unit of work exists (the platform-caller check): their own short read-only transaction.</summary>
public interface IPlatformDirectory
{
    Task<Guid?> PlatformOrganizationIdAsync(CancellationToken cancellationToken);

    Task<bool> IsActiveAdminAsync(Guid userRef, CancellationToken cancellationToken);
}
