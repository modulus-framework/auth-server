using Synvro.BuildingBlocks.Domain;

namespace Synvro.Modules.PlatformBootstrap.Contracts;

public static class PlatformEventTypes
{
    public const string SetupCompleted = "platform.setup_completed";
    public const string AdminChanged = "platform.admin_changed";
}

public sealed record PlatformSetupCompleted(Guid PlatformOrganizationId, Guid OwnerUserRef);

public sealed record PlatformAdminChanged(Guid AdminId, Guid UserRef, string Role, string Status);

/// <summary>Body of <c>POST /setup/owner</c>. The password is passed to the identity module and is never stored, logged or audited here.</summary>
public sealed record SetupOwnerRequest(string SetupToken, string Email, string DisplayName, string Password);

public sealed record SetupResult(Guid PlatformOrganizationId);

public sealed record PlatformAdminDto(Guid Id, Guid UserRef, string Role, string Status);

public sealed record PlatformAdminCreate(string Email, string Role);

public sealed record PlatformAdminPatch(string? Role, string? Status);

/// <summary>
/// What module 002 needs from the identity module (004): create the user of a platform administrator inside the Platform Organization. Implemented by module 004; until it
/// exists nothing is registered and setup and invitations fail closed with 503.
/// </summary>
public interface IPlatformIdentityPort
{
    /// <summary>Creates the first owner with a password credential. Returns the user id.</summary>
    Task<Result<Guid>> CreateOwnerAsync(Guid platformOrganizationId, string email, string displayName, string password, IReadOnlyList<string> organizationNames, CancellationToken cancellationToken);

    /// <summary>Creates an invited (not yet active) user and sends the invitation. Returns the user id.</summary>
    Task<Result<Guid>> InviteAsync(Guid platformOrganizationId, string email, CancellationToken cancellationToken);
}

/// <summary>
/// What module 002 needs from module 013 during first-run setup: make the first human owner <c>organization-owner</c> of the Platform Organization, in the setup transaction. Not an API and
/// not usable to add a second owner. While nothing implements it, setup fails closed with 503.
/// </summary>
public interface IPlatformOwnerRolePort
{
    Task GrantAsync(Guid platformOrganizationId, Guid userRef, CancellationToken cancellationToken);
}

/// <summary>
/// What module 013 needs from module 002 to authorize platform administrators: the platform role of an <b>Active</b> administrator, but only when
/// <paramref name="organizationId"/> is the Platform Organization. Null for anyone else (unknown, disabled, or another organization).
/// </summary>
public interface IPlatformAdminRoleSource
{
    Task<string?> RoleOfAsync(Guid organizationId, Guid userRef, CancellationToken cancellationToken);
}

/// <summary>The user ids of the active <c>platform-owner</c> administrators when the organization is the Platform Organization; otherwise none. Committed data.</summary>
public interface IPlatformOwnerDirectory
{
    Task<IReadOnlyList<Guid>> OwnersAsync(Guid organizationId, CancellationToken cancellationToken);
}
